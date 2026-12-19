using System;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shima.Rendering;

/// <summary>
/// 懒加载 Rrhar'il 单曲彩蛋的内嵌贴图、SimHei 黑体字形轮廓与 10 秒 20fps 动态帧包：
/// 普通歌曲与空闲态零加载（0 B 内存、0% CPU），播放结束时可释放帧缓存。
/// </summary>
internal static class RrharilAssets
{
    private static readonly object Sync = new();
    private static BitmapImage? _flickSprite;
    private static BitmapImage? _phiSprite;
    private static GeometryGroup? _phraseGeometry;
    private static LinearGradientBrush? _rightFeatherMask;

    private static byte[]? _framePackBytes;
    private static int[]? _frameOffsets;
    private static int[]? _frameLengths;
    private static int _frameCount;
    private static int _frameFps = 20;
    private static int _cachedFrameIndex = -1;
    private static BitmapImage? _cachedFrameBitmap;
    private static int _preloadScheduled;

    internal static bool IsVideoFramePackLoadedForTest
    {
        get { lock (Sync) return _framePackBytes is not null && _frameCount > 0; }
    }

    /// <summary>
    /// 后台预加载 1.5 MB 动态帧包并预解码第 0 帧，避免第 4 幕 13.895s 重音当拍在 UI 线程同步阻塞。
    /// 幂等且仅在真正播放《Rrhar'il》临近第 4 幕时触发，常规听歌仍保持 0 B 内存常驻。
    /// </summary>
    internal static void PreloadVideoFramesAsync()
    {
        lock (Sync)
        {
            if (_framePackBytes is not null && _cachedFrameBitmap is not null) return;
        }
        if (Interlocked.CompareExchange(ref _preloadScheduled, 1, 0) != 0) return;

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                _ = GetVideoFrameAt(0.0);
            }
            catch
            {
                // 预热失败静默回退到按需加载，绝不抛出后台未捕获异常
            }
            finally
            {
                Interlocked.Exchange(ref _preloadScheduled, 0);
            }
        });
    }

    internal static BitmapImage? GetFlickSprite()
    {
        if (_flickSprite is not null) return _flickSprite;
        lock (Sync)
        {
            _flickSprite ??= LoadEmbeddedBitmap("Shima.Rrharil.Flick");
            return _flickSprite;
        }
    }

    internal static BitmapImage? GetPhiSprite()
    {
        if (_phiSprite is not null) return _phiSprite;
        lock (Sync)
        {
            _phiSprite ??= LoadEmbeddedBitmap("Shima.Rrharil.Phi");
            return _phiSprite;
        }
    }

    internal static LinearGradientBrush GetRightFeatherMask()
    {
        if (_rightFeatherMask is not null) return _rightFeatherMask;
        lock (Sync)
        {
            if (_rightFeatherMask is null)
            {
                var brush = new LinearGradientBrush
                {
                    StartPoint = new System.Windows.Point(0, 0.5),
                    EndPoint = new System.Windows.Point(1, 0.5),
                };
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.0));
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.72));
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 1.0));
                brush.Freeze();
                _rightFeatherMask = brush;
            }
            return _rightFeatherMask;
        }
    }

    internal static GeometryGroup GetPhraseGeometry()
    {
        if (_phraseGeometry is not null) return _phraseGeometry;
        lock (Sync)
        {
            if (_phraseGeometry is null)
            {
                var group = new GeometryGroup { FillRule = FillRule.Nonzero };
                var paths = RrharilChoreography.PhraseGlyphPaths;
                var xs = RrharilChoreography.PhraseGlyphX;
                for (var i = 0; i < paths.Length && i < xs.Length; i++)
                {
                    var raw = Geometry.Parse(paths[i]);
                    var clone = raw.Clone();
                    var tg = new TransformGroup();
                    tg.Children.Add(new ScaleTransform(RrharilChoreography.PhraseGlyphScale, -RrharilChoreography.PhraseGlyphScale));
                    tg.Children.Add(new TranslateTransform(xs[i], RrharilChoreography.PhraseGlyphBaselineY));
                    tg.Freeze();
                    clone.Transform = tg;
                    clone.Freeze();
                    group.Children.Add(clone);
                }
                group.Freeze();
                _phraseGeometry = group;
            }
            return _phraseGeometry;
        }
    }

    internal static BitmapImage? GetVideoFrameAt(double phraseSeconds)
    {
        lock (Sync)
        {
            EnsureFramePackLoadedLocked();
            if (_framePackBytes is null || _frameOffsets is null || _frameLengths is null || _frameCount <= 0)
                return null;

            var clamped = Math.Clamp(phraseSeconds, 0.0, 9.999);
            var idx = Math.Clamp((int)Math.Floor(clamped * _frameFps), 0, _frameCount - 1);
            if (idx == _cachedFrameIndex && _cachedFrameBitmap is not null)
                return _cachedFrameBitmap;

            var offset = _frameOffsets[idx];
            var length = _frameLengths[idx];
            using var ms = new MemoryStream(_framePackBytes, offset, length, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _cachedFrameIndex = idx;
            _cachedFrameBitmap = bmp;
            return bmp;
        }
    }

    internal static void ReleaseVideoFrames()
    {
        lock (Sync)
        {
            _framePackBytes = null;
            _frameOffsets = null;
            _frameLengths = null;
            _frameCount = 0;
            _cachedFrameIndex = -1;
            _cachedFrameBitmap = null;
            Interlocked.Exchange(ref _preloadScheduled, 0);
        }
    }

    private static void EnsureFramePackLoadedLocked()
    {
        if (_framePackBytes is not null) return;
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("Shima.Rrharil.Frames");
        if (stream is null) return;

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        var buf = ms.ToArray();
        if (buf.Length < 16) return;

        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
        var fps = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
        if (count <= 0 || fps <= 0 || buf.Length < 16 + (count * 4)) return;

        var offsets = new int[count];
        var lengths = new int[count];
        var cursor = 16 + (count * 4);
        for (var i = 0; i < count; i++)
        {
            var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16 + (i * 4), 4));
            if (len <= 0 || cursor + len > buf.Length) return;
            offsets[i] = cursor;
            lengths[i] = len;
            cursor += len;
        }

        _framePackBytes = buf;
        _frameOffsets = offsets;
        _frameLengths = lengths;
        _frameCount = count;
        _frameFps = fps;
        _cachedFrameIndex = -1;
        _cachedFrameBitmap = null;
    }

    private static BitmapImage? LoadEmbeddedBitmap(string resourceName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null) return null;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
