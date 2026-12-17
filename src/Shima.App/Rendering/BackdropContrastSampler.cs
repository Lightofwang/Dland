using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Shima.Rendering;

/// <summary>
/// 岛体周边屏幕亮度采样器：仅在岛体物理边界外侧紧邻的左 / 右 / 下三条细窄区域采样桌面像素
/// （绝不读取岛体自身矩形内部像素，从物理上杜绝"黑变白→白采成亮→白变黑"自反馈闪烁）。
/// 复用固定小型 GDI 兼容位图与托管像素缓冲区，单次采样无托管数组分配且 &lt;0.5ms；
/// 若处于 UAC 安全桌面或无头会话，静默返回 <c>false</c> 绝不抛异常。
/// </summary>
internal sealed partial class BackdropContrastSampler : IDisposable
{
    private const int StripGapPx = 3;
    private const int StripThicknessPx = 4;
    private const int MaxHorizontalStripWidth = 1600;
    private const int MaxVerticalStripHeight = 1024;
    private const int SampleStepPx = 2;

    private const uint SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    /// <summary>
    /// 暗背景触发浅色岛体状态的滞回与防抖状态机（纯逻辑、零 Win32/UI 依赖）：
    /// - 亮度 &lt;= 0.22 触发浅色白岛（首采直接生效，后续需连续命中防抖次数）；
    /// - 亮度 &gt;= 0.34 恢复默认深色黑岛（需连续命中防抖次数）；
    /// - 死区 (0.22, 0.34) 严格保持当前状态，杜绝临界亮度附近来回抖动。
    /// </summary>
    internal sealed class ContrastHysteresisState
    {
        internal const double DarkThreshold = 0.22;
        internal const double LightThreshold = 0.34;
        internal const int DefaultDebounceCount = 2;

        private readonly int _debounceCount;
        private bool _hasSampled;
        private int _consecutiveDark;
        private int _consecutiveLight;

        public ContrastHysteresisState(int debounceSamples = DefaultDebounceCount, bool initialLightSurface = false)
        {
            _debounceCount = Math.Max(1, debounceSamples);
            IsLightSurface = initialLightSurface;
        }

        public bool IsLightSurface { get; private set; }

        /// <summary>首采已检测到亮度跨过反向阈值、正在等待二次确认（供调度层切到短间隔快速确认）。</summary>
        public bool HasPendingFlip => _consecutiveDark > 0 || _consecutiveLight > 0;

        public bool Update(double luminance)
        {
            if (!double.IsFinite(luminance)) return IsLightSurface;

            var luma = Math.Clamp(luminance, 0.0, 1.0);

            if (!_hasSampled)
            {
                _hasSampled = true;
                if (luma <= DarkThreshold)
                {
                    IsLightSurface = true;
                }
                else if (luma >= LightThreshold)
                {
                    IsLightSurface = false;
                }
                _consecutiveDark = 0;
                _consecutiveLight = 0;
                return IsLightSurface;
            }

            if (!IsLightSurface)
            {
                if (luma <= DarkThreshold)
                {
                    _consecutiveLight = 0;
                    if (++_consecutiveDark >= _debounceCount)
                    {
                        IsLightSurface = true;
                        _consecutiveDark = 0;
                    }
                }
                else
                {
                    _consecutiveDark = 0;
                }
            }
            else
            {
                if (luma >= LightThreshold)
                {
                    _consecutiveDark = 0;
                    if (++_consecutiveLight >= _debounceCount)
                    {
                        IsLightSurface = false;
                        _consecutiveLight = 0;
                    }
                }
                else
                {
                    _consecutiveLight = 0;
                }
            }

            return IsLightSurface;
        }

        public void Reset(bool initialLightSurface = false)
        {
            _hasSampled = false;
            _consecutiveDark = 0;
            _consecutiveLight = 0;
            IsLightSurface = initialLightSurface;
        }
    }

    private readonly Lock _gate = new();
    private readonly byte[] _pixelBuf = new byte[Math.Max(
        MaxHorizontalStripWidth * StripThicknessPx * 4,
        StripThicknessPx * MaxVerticalStripHeight * 4)];

    private IntPtr _memDc;
    private IntPtr _hStripBmp;
    private IntPtr _vStripBmp;
    private bool _disposed;

    internal enum SampleFailure { None, EmptyRegion, ScreenDc, ResourceCreation, Read, Exception, Disposed }

    // 计数仅记录原因与耗时，绝不留存桌面像素或窗口信息。
    private readonly long[] _failureCounts = new long[(int)SampleFailure.Disposed + 1];
    internal long Attempts { get; private set; }
    internal long Failures { get; private set; }
    internal long ResourceCreations { get; private set; }
    internal long Rebuilds => Math.Max(0, ResourceCreations - 1);
    internal TimeSpan SamplingTime { get; private set; }
    internal long FailureCount(SampleFailure reason) => _failureCounts[(int)reason];

    // 离屏测试使用内存 DC，保留真实 GDI 资源创建/释放路径，不读取屏幕。
    internal Func<double?>? ReadForTest { get; set; }
    internal bool HasResourcesForTest => _memDc != IntPtr.Zero || _hStripBmp != IntPtr.Zero || _vStripBmp != IntPtr.Zero;

    private void Record(SampleFailure failure, long started)
    {
        Attempts++;
        SamplingTime += Stopwatch.GetElapsedTime(started);
        if (failure == SampleFailure.None) return;
        Failures++;
        _failureCounts[(int)failure]++;
    }

    internal void RecordCoordinateFailure(long started)
    {
        lock (_gate) Record(SampleFailure.Exception, started);
    }

    public ContrastHysteresisState Hysteresis { get; } = new();

    /// <summary>感知相对亮度（0..1，Rec.709 权重）。</summary>
    internal static double ComputeLuminance(byte r, byte g, byte b) =>
        ((0.2126 * r) + (0.7152 * g) + (0.0722 * b)) / 255.0;

    /// <summary>计算岛体紧邻外围左/右/下三条采样带矩形（物理屏幕像素坐标，裁剪到显示器矩形且严格与岛体本身不相交）。</summary>
    internal static void ComputePerimeterStrips(
        int islandLeftPx,
        int islandTopPx,
        int islandWidthPx,
        int islandHeightPx,
        RECT monitorBounds,
        out RECT leftStrip,
        out RECT rightStrip,
        out RECT bottomStrip)
    {
        var islandRight = islandLeftPx + Math.Max(0, islandWidthPx);
        var islandBottom = islandTopPx + Math.Max(0, islandHeightPx);

        leftStrip = Intersect(
            new RECT
            {
                Left = islandLeftPx - StripGapPx - StripThicknessPx,
                Top = islandTopPx,
                Right = islandLeftPx - StripGapPx,
                Bottom = islandBottom,
            },
            monitorBounds);

        rightStrip = Intersect(
            new RECT
            {
                Left = islandRight + StripGapPx,
                Top = islandTopPx,
                Right = islandRight + StripGapPx + StripThicknessPx,
                Bottom = islandBottom,
            },
            monitorBounds);

        bottomStrip = Intersect(
            new RECT
            {
                Left = islandLeftPx,
                Top = islandBottom + StripGapPx,
                Right = islandRight,
                Bottom = islandBottom + StripGapPx + StripThicknessPx,
            },
            monitorBounds);
    }

    /// <summary>
    /// 采样岛体物理矩形紧邻外周屏幕区域的平均相对亮度（0..1）。
    /// 失败（安全桌面、锁屏、无头环境或参数无效）时返回 <c>false</c>，永不抛出异常。
    /// </summary>
    public bool TrySampleDarkBackdrop(
        int islandLeftPx,
        int islandTopPx,
        int islandWidthPx,
        int islandHeightPx,
        out double luminance)
    {
        luminance = 0.0;
        var started = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            var read = ReadForTest;
            var failure = SampleFailure.Disposed;
            IntPtr screenDc = IntPtr.Zero;
            try
            {
                if (_disposed) return false;
                failure = SampleFailure.EmptyRegion;
                if (islandWidthPx <= 0 || islandHeightPx <= 0) return false;

                var islandRect = new RECT
                {
                    Left = islandLeftPx,
                    Top = islandTopPx,
                    Right = islandLeftPx + islandWidthPx,
                    Bottom = islandTopPx + islandHeightPx,
                };

                var monitorBounds = new RECT { Right = 1920, Bottom = 1080 };
                if (read is null && !TryGetMonitorBounds(ref islandRect, out monitorBounds))
                    return false;

                ComputePerimeterStrips(
                    islandLeftPx,
                    islandTopPx,
                    islandWidthPx,
                    islandHeightPx,
                    monitorBounds,
                    out var leftStrip,
                    out var rightStrip,
                    out var bottomStrip);

                if (leftStrip.IsEmpty && rightStrip.IsEmpty && bottomStrip.IsEmpty)
                    return false;

                failure = SampleFailure.ScreenDc;
                screenDc = read is null ? GetDC(IntPtr.Zero) : CreateCompatibleDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return false;

                failure = SampleFailure.ResourceCreation;
                if (!EnsureGdiResourcesLocked(screenDc))
                    return false;

                failure = SampleFailure.Read;
                if (read is not null)
                {
                    var value = read();
                    if (_disposed) { failure = SampleFailure.Disposed; return false; }
                    if (value is not double sample || !double.IsFinite(sample)) return false;
                    luminance = Math.Clamp(sample, 0.0, 1.0);
                    failure = SampleFailure.None;
                    return true;
                }

                var lumaSum = 0.0;
                var sampleCount = 0;

                if (!SampleStripLocked(screenDc, leftStrip, false, ref lumaSum, ref sampleCount)
                    || !SampleStripLocked(screenDc, rightStrip, false, ref lumaSum, ref sampleCount)
                    || !SampleStripLocked(screenDc, bottomStrip, true, ref lumaSum, ref sampleCount)
                    || sampleCount <= 0) return false;

                luminance = Math.Clamp(lumaSum / sampleCount, 0.0, 1.0);
                failure = SampleFailure.None;
                return true;
            }
            catch
            {
                failure = SampleFailure.Exception;
                luminance = 0.0;
                return false;
            }
            finally
            {
                if (failure is SampleFailure.Read or SampleFailure.ResourceCreation or SampleFailure.Exception)
                    ReleaseGdiResourcesLocked();
                if (screenDc != IntPtr.Zero)
                {
                    if (read is null) _ = ReleaseDC(IntPtr.Zero, screenDc);
                    else _ = DeleteDC(screenDc);
                }
                Record(failure, started);
            }
        }
    }

    /// <summary>采样并同步更新内置滞回状态，返回是否应使用浅色（白色）岛体。</summary>
    public bool TrySampleLightSurface(
        int islandLeftPx,
        int islandTopPx,
        int islandWidthPx,
        int islandHeightPx,
        out bool isLightSurface,
        out double luminance)
    {
        if (!TrySampleDarkBackdrop(islandLeftPx, islandTopPx, islandWidthPx, islandHeightPx, out luminance))
        {
            isLightSurface = Hysteresis.IsLightSurface;
            return false;
        }

        isLightSurface = Hysteresis.Update(luminance);
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseGdiResourcesLocked();
        }
    }

    private bool EnsureGdiResourcesLocked(IntPtr screenDc)
    {
        if (_memDc != IntPtr.Zero && _hStripBmp != IntPtr.Zero && _vStripBmp != IntPtr.Zero)
            return true;

        ReleaseGdiResourcesLocked();

        _memDc = CreateCompatibleDC(screenDc);
        if (_memDc == IntPtr.Zero) return false;

        _hStripBmp = CreateCompatibleBitmap(screenDc, MaxHorizontalStripWidth, StripThicknessPx);
        _vStripBmp = CreateCompatibleBitmap(screenDc, StripThicknessPx, MaxVerticalStripHeight);

        if (_hStripBmp == IntPtr.Zero || _vStripBmp == IntPtr.Zero)
            return false;

        ResourceCreations++;
        return true;
    }

    private void ReleaseGdiResourcesLocked()
    {
        // 即使恢复旧选入对象失败，也先销毁 DC 再释放可能仍在选中的位图。
        if (_memDc != IntPtr.Zero)
        {
            _ = DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        if (_hStripBmp != IntPtr.Zero)
        {
            _ = DeleteObject(_hStripBmp);
            _hStripBmp = IntPtr.Zero;
        }
        if (_vStripBmp != IntPtr.Zero)
        {
            _ = DeleteObject(_vStripBmp);
            _vStripBmp = IntPtr.Zero;
        }
    }

    private unsafe bool SampleStripLocked(
        IntPtr screenDc,
        RECT strip,
        bool isHorizontal,
        ref double lumaSum,
        ref int sampleCount)
    {
        var srcX = strip.Left;
        var srcY = strip.Top;
        var w = strip.Width;
        var h = strip.Height;
        if (w <= 0 || h <= 0) return true;

        if (isHorizontal)
        {
            if (w > MaxHorizontalStripWidth)
            {
                srcX += (w - MaxHorizontalStripWidth) / 2;
                w = MaxHorizontalStripWidth;
            }
            if (h > StripThicknessPx) h = StripThicknessPx;
        }
        else
        {
            if (w > StripThicknessPx) w = StripThicknessPx;
            if (h > MaxVerticalStripHeight)
            {
                srcY += (h - MaxVerticalStripHeight) / 2;
                h = MaxVerticalStripHeight;
            }
        }

        var bmp = isHorizontal ? _hStripBmp : _vStripBmp;
        var bmpW = isHorizontal ? MaxHorizontalStripWidth : StripThicknessPx;
        var bmpH = isHorizontal ? StripThicknessPx : MaxVerticalStripHeight;

        var oldObj = SelectObject(_memDc, bmp);
        if (oldObj == IntPtr.Zero) return false;

        bool bltOk;
        IntPtr restored;
        try
        {
            bltOk = BitBlt(_memDc, 0, 0, w, h, screenDc, srcX, srcY, SRCCOPY);
        }
        finally
        {
            restored = SelectObject(_memDc, oldObj);
        }

        if (!bltOk || restored == IntPtr.Zero) return false;

        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = bmpW,
            biHeight = bmpH,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };

        var startScan = (uint)(bmpH - h);
        fixed (byte* pBits = _pixelBuf)
        {
            var got = GetDIBits(_memDc, bmp, startScan, (uint)h, (IntPtr)pBits, &bmi, DIB_RGB_COLORS);
            if (got != h) return false;

            var rowStride = bmpW * 4;
            var maxRows = Math.Min(h, got);
            for (var y = 0; y < maxRows; y += SampleStepPx)
            {
                var rowBase = y * rowStride;
                for (var x = 0; x < w; x += SampleStepPx)
                {
                    var off = rowBase + (x * 4);
                    var b = pBits[off];
                    var g = pBits[off + 1];
                    var r = pBits[off + 2];
                    lumaSum += ComputeLuminance(r, g, b);
                    sampleCount++;
                }
            }
        }

        return true;
    }

    private static bool TryGetMonitorBounds(ref RECT islandRect, out RECT bounds)
    {
        bounds = default;
        var hMonitor = MonitorFromRect(ref islandRect, MONITOR_DEFAULTTONEAREST);
        if (hMonitor == IntPtr.Zero) return false;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonitor, ref mi)) return false;

        bounds = mi.rcMonitor;
        return !bounds.IsEmpty;
    }

    private static RECT Intersect(RECT a, RECT b) => new()
    {
        Left = Math.Max(a.Left, b.Left),
        Top = Math.Max(a.Top, b.Top),
        Right = Math.Min(a.Right, b.Right),
        Bottom = Math.Min(a.Bottom, b.Bottom),
    };

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public bool IsEmpty => Right <= Left || Bottom <= Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateCompatibleDC(IntPtr hdc);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(IntPtr hdc);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr ho);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(
        IntPtr hdc, int x, int y, int cx, int cy,
        IntPtr hdcSrc, int x1, int y1, uint rop);

    [LibraryImport("gdi32.dll")]
    private static unsafe partial int GetDIBits(
        IntPtr hdc, IntPtr hbm, uint start, uint cLines,
        IntPtr lpvBits, BITMAPINFOHEADER* lpbmi, uint usage);
}
