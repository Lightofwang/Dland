using System.Runtime.InteropServices;
using IslandX.Interop;

namespace IslandX.Core;

/// <summary>
/// 从系统音频输出（WASAPI 环回）持续读取能量，供频谱条随音乐律动。
///
/// 采集在后台 MTA 线程上跑，结果写进 volatile 字段，UI 线程每帧直接读。
/// 单写单读的 float，不需要锁。
///
/// 注：接口 GUID 全部照 Windows SDK 头文件抄写（Audioclient.h / mmdeviceapi.h）。
/// 凭记忆写会得到 E_NOINTERFACE 这种只在运行期暴露、且看不出所以然的错误。
/// </summary>
public sealed class AudioPulse : IDisposable
{
    /// <summary>整体电平峰值跟踪的衰减系数（约每 10ms 数据包步进一次，半衰期 ~4.6 秒）。</summary>
    private const double PeakDecay = 0.9985;

    /// <summary>
    /// 分频段峰值跟踪的衰减系数（每 1024 采样 FFT ≈ 21.3ms 步进一次）。
    /// 0.9955 对应 ~3.3 秒半衰期，鼓点瞬态拉高峰值后能及时恢复，避免低频柱子长时间趴底。
    /// </summary>
    private const double BandPeakDecay = 0.9955;

    /// <summary>峰值下限，避免除以一个极小值把底噪放大成满幅。</summary>
    private const double PeakFloor = 0.008;

    // 上升快、下降利落 —— 搭配 UI 侧 120fps 指数平滑，跟得上鼓点又不抽搐
    private const double RiseRate = 0.68;
    private const double FallRate = 0.24;

    /// <summary>
    /// 频段归一化之后的增益。常态能量通常在峰值的 0.25–0.55，1.50 倍把中强段落舒展到
    /// 0.5–0.85、重音鼓点利落触顶 1.0，同时避免常年顶死天花板。
    /// </summary>
    private const double BandGain = 1.50;

    /// <summary>增益之后的 gamma（略大于 1 轻度拉开强弱拍落差，让高低起伏更有呼吸感）。</summary>
    private const double BandGamma = 1.08;

    /// <summary>
    /// 空包衰减宽限期（ms）。WASAPI 共享环回通常每 10–20ms 吐一个包，5ms 轮询及读完包回循环头
    /// 都会瞬时看到 frames==0；仅持续超过该宽限期仍无有效音频包时才判定停流并衰减。
    /// </summary>
    internal const long EmptyPacketDecayGraceMs = 45;

    /// <summary>停流空包期间的衰减步进间隔（ms），匹配 ~21ms FFT 帧率，避免 5ms 轮询下瞬间塌陷。</summary>
    internal const long EmptyPacketDecayIntervalMs = 20;

    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    /// <summary>频谱条数量。与参考实现一致 —— 再多在这个尺寸下也分辨不出来。</summary>
    public const int BandCount = 6;

    /// <summary>FFT 长度。48kHz 下约 21ms 一帧，bin 宽约 47Hz，够分出 6 个对数频段。</summary>
    private const int FftSize = 1024;

    /// <summary>各频段的上边界（Hz），按对数分布 —— 线性分布会让 5 根条全挤在高频。</summary>
    private static readonly double[] BandEdges = [120, 300, 700, 1600, 4000, 10000];

    private volatile float _level;
    private long _lastSignalTicks;

    /// <summary>有声时的轮询间隔（ms），5ms 降低采集抖动以匹配 120fps 频谱插值。</summary>
    private const int ActivePollMs = 5;

    /// <summary>持续静音超过该时长（ms）后进入低频轮询。</summary>
    private const long SilentBackoffAfterMs = 2000;

    /// <summary>静音时的轮询间隔（ms），需短于 100ms 的环回缓冲以免溢出。</summary>
    private const int SilentPollMs = 80;

    /// <summary>整数组原子替换（三槽环形缓冲轮转），读侧拿到的永远是一致的一帧且稳态零堆分配。</summary>
    private readonly float[][] _spectrumRing =
    [
        new float[BandCount],
        new float[BandCount],
        new float[BandCount],
    ];
    private int _spectrumRingIndex;
    private bool _spectrumZeroed = true;
    private volatile float[] _spectrum;

    public AudioPulse()
    {
        _spectrum = _spectrumRing[0];
    }

    // FFT 的累积缓冲与工作区（只在采集线程访问）
    private readonly double[] _fftBuffer = new double[FftSize];
    private readonly double[] _fftRe = new double[FftSize];
    private readonly double[] _fftIm = new double[FftSize];
    private readonly double[] _window = BuildHannWindow(FftSize);
    private readonly double[] _bandSmooth = new double[BandCount];
    private readonly double[] _bandPeak = new double[BandCount];
    private int _fftFill;
    private int _sampleRate = 48000;

    private readonly object _lifecycleLock = new();
    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;
    private long _deviceEpoch;
    private readonly AutoResetEvent _wakeEvent = new(false);
    private string? _currentDeviceId;
    private AudioNotificationClient? _notificationClient;

    // 峰值跟踪的状态（只在采集线程访问）
    private double _peakLevel = PeakFloor;
    private double _smoothLevel;
    private long _lastAudioPacketTicks;
    private long _lastDecayTicks;

    /// <summary>整体能量，0–1。频谱条不用它，留作诊断"到底有没有采到声音"。</summary>
    public float Level => _level;

    /// <summary>
    /// 六段频谱能量，0–1，已各自归一化并平滑。
    /// 返回的数组是只读快照，调用方不要改写。
    /// </summary>
    public float[] Spectrum => _spectrum;

    /// <summary>最近 1.5 秒内是否有过有效信号 —— 用来决定要不要持续渲染。</summary>
    public bool IsActive =>
        Environment.TickCount64 - Interlocked.Read(ref _lastSignalTicks) < 1500;

    /// <summary>最近一次检测到有效出声的单调时钟（ms）。</summary>
    public long LastSignalTickMs => Interlocked.Read(ref _lastSignalTicks);

    /// <summary>声音从静音恢复时触发（在采集线程上）。岛体据此把渲染循环叫醒。</summary>
    public event Action? SignalResumed;

    /// <summary>静音 ≥ 450ms 后检测到首帧有效出声时触发（在采集线程上，传入单调时钟 ms），供播放器管道延迟自校准。</summary>
    public event Action<long>? AudioOnsetDetected;

    /// <summary>采集是否可用。WASAPI 初始化失败时为 false，岛体照常工作、只是没有律动。</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>最近一次失败的步骤与 HRESULT，用于诊断为什么没有律动。</summary>
    public string LastError { get; private set; } = "";

    private string _step = "init";
    private int _sessionStartCount;

    internal long DeviceEpoch => Interlocked.Read(ref _deviceEpoch);
    internal int SessionStartCount => Volatile.Read(ref _sessionStartCount);

    internal unsafe void ProcessFloatSamplesForTest(ReadOnlySpan<float> samples, int channels = 1)
    {
        if (samples.IsEmpty || channels <= 0) return;
        var frames = (uint)(samples.Length / channels);
        if (frames == 0) return;

        fixed (float* ptr = samples)
        {
            Analyze((IntPtr)ptr, frames, channels, isFloat: true, bitsPerSample: 32);
        }
    }

    internal bool HandleEmptyPacketForTest(long nowMs) => HandleEmptyPacket(nowMs);

    internal void MarkAudioPacketReceivedForTest(long nowMs)
    {
        _lastAudioPacketTicks = nowMs;
        _lastDecayTicks = nowMs;
    }

    internal bool TriggerDefaultDeviceChangedForTest(int flow, int role, string? defaultDeviceId, string? currentDeviceId = null)
    {
        Volatile.Write(ref _currentDeviceId, currentDeviceId);
        return ShouldReconnectForDeviceChange(flow, role, defaultDeviceId);
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || (_thread is { IsAlive: true })) return;

            _running = true;
            Volatile.Write(ref _sessionStartCount, 0);
            try { _wakeEvent.Reset(); } catch (ObjectDisposedException) { return; }
            _fftFill = 0;
            _peakLevel = PeakFloor;
            Array.Clear(_bandPeak);
            _smoothLevel = 0;
            _level = 0;
            _lastAudioPacketTicks = 0;
            _lastDecayTicks = 0;
            Array.Clear(_bandSmooth);
            for (var i = 0; i < _spectrumRing.Length; i++) Array.Clear(_spectrumRing[i]);
            _spectrumRingIndex = 0;
            _spectrumZeroed = true;
            _spectrum = _spectrumRing[0];

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "IslandX.AudioPulse",
                Priority = ThreadPriority.BelowNormal,
            };

            // WASAPI 的 COM 对象在 MTA 上使用最省事
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>
    /// 采集状态探针：只有设了 <c>ISLANDX_AUDIO_PROBE=1</c> 才写文件。
    /// 频谱"没反应"时靠它区分是采集没信号、还是渲染循环没跑 —— 否则只能猜。
    /// </summary>
    private void WriteProbe()
    {
        if (!ProbeEnabled) return;

        var now = Environment.TickCount64;
        if (now - _probeTicks < 1000) return;
        _probeTicks = now;

        try
        {
            var bands = string.Join(",", _spectrum.Select(v => v.ToString("F2")));
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "islandx-audio.txt"),
                $"step={_step}\navailable={IsAvailable}\nactive={IsActive}\n" +
                $"silentMs={now - Interlocked.Read(ref _lastSignalTicks)}\n" +
                $"level={_level:F3}\nbands={bands}\nerr={LastError}\n");
        }
        catch { }
    }

    private static readonly bool ProbeEnabled =
        Environment.GetEnvironmentVariable("ISLANDX_AUDIO_PROBE") == "1";

    private long _probeTicks;

    /// <summary>停止采集。可以再次 <see cref="Start"/> 重新开始。</summary>
    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            StopCore();
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            var joined = StopCore();
            _disposed = true;
            if (joined) _wakeEvent.Dispose();
        }
    }

    private bool StopCore()
    {
        _running = false;
        var thread = _thread;

        var joined = true;
        if (thread is not null)
        {
            try { _wakeEvent.Set(); } catch (ObjectDisposedException) { }
            joined = thread.Join(1500);
            if (joined) Interlocked.CompareExchange(ref _thread, null, thread);
        }

        IsAvailable = false;
        Volatile.Write(ref _currentDeviceId, null);

        // 归零，否则关闭律动后频谱条会停在最后一帧的高度上
        _fftFill = 0;
        _peakLevel = PeakFloor;
        Array.Clear(_bandPeak);
        _smoothLevel = 0;
        _level = 0;
        _lastAudioPacketTicks = 0;
        _lastDecayTicks = 0;
        Array.Clear(_bandSmooth);
        for (var i = 0; i < _spectrumRing.Length; i++) Array.Clear(_spectrumRing[i]);
        _spectrumRingIndex = 0;
        _spectrumZeroed = true;
        _spectrum = _spectrumRing[0];
        return joined;
    }

    /// <summary>
    /// 等待唤醒信号或超时。
    /// 返回 <c>true</c> 表示仍处于运行态（正常超时或设备切换唤醒均继续循环，设备切换由 <c>_deviceEpoch</c> 判定）；
    /// 返回 <c>false</c> 表示已请求停止或同步原语已释放，调用方应立即退出循环。
    /// </summary>
    internal bool SleepUnlessStopped(int milliseconds)
    {
        if (!_running || _disposed) return false;

        try
        {
            _wakeEvent.WaitOne(milliseconds);
            return _running && !_disposed;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    internal bool ShouldReconnectForDeviceChange(int flow, int role, string? defaultDeviceId)
    {
        if ((flow != AudioInterop.ERender && flow != AudioInterop.EAll) || role != AudioInterop.EConsole)
            return false;

        var currentId = Volatile.Read(ref _currentDeviceId);
        if (!string.IsNullOrEmpty(currentId) && !string.IsNullOrEmpty(defaultDeviceId)
            && string.Equals(currentId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Interlocked.Increment(ref _deviceEpoch);
        try { _wakeEvent.Set(); } catch (ObjectDisposedException) { }
        return true;
    }

    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class AudioNotificationClient : AudioInterop.IMMNotificationClient
    {
        private readonly AudioPulse _owner;

        internal AudioNotificationClient(AudioPulse owner) => _owner = owner;

        public int OnDefaultDeviceChanged(int flow, int role, string? defaultDeviceId)
        {
            try
            {
                if (_owner.ShouldReconnectForDeviceChange(flow, role, defaultDeviceId))
                {
                    System.Diagnostics.Debug.WriteLine($"[audio] Default audio endpoint changed: flow={flow}, role={role}, id={defaultDeviceId}");
                }
            }
            catch { }
            return 0;
        }

        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) => 0;
        public int OnDeviceAdded(string pwstrDeviceId) => 0;
        public int OnDeviceRemoved(string pwstrDeviceId) => 0;
        public int OnPropertyValueChanged(string pwstrDeviceId, AudioInterop.PropertyKey key) => 0;
    }

    private void Loop()
    {
        AudioInterop.IMMDeviceEnumerator? enumerator = null;

        try
        {
            enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            var client = new AudioNotificationClient(this);
            Check(enumerator.RegisterEndpointNotificationCallback(client));
            _notificationClient = client;
        }
        catch (Exception ex)
        {
            _notificationClient = null;
            System.Diagnostics.Debug.WriteLine($"[audio] 注册端点切换通知失败: {ex.Message}");
        }

        try
        {
            while (_running)
            {
                var epochBefore = Interlocked.Read(ref _deviceEpoch);

                try
                {
                    CaptureSession(enumerator);
                }
                catch (Exception ex)
                {
                    LastError = $"{_step}:0x{ex.HResult:X8}";
                    System.Diagnostics.Debug.WriteLine($"[audio] 采集中断于 {_step}: 0x{ex.HResult:X8} {ex.Message}");
                }

                // 设备被切换、独占占用或拔出都会让上面抛出；若未收到新的设备切换事件，则缓冲等待驱动稳定
                if (_running && Interlocked.Read(ref _deviceEpoch) == epochBefore)
                {
                    if (!SleepUnlessStopped(300)) break;
                }
            }
        }
        finally
        {
            if (enumerator != null && _notificationClient != null)
            {
                try { enumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
                _notificationClient = null;
            }
            if (enumerator != null)
            {
                try { Marshal.ReleaseComObject(enumerator); } catch { }
            }
            Interlocked.CompareExchange(ref _thread, null, Thread.CurrentThread);
        }
    }

    /// <summary>建立一次环回采集会话并读到出错为止（设备变化时靠外层重建）。</summary>
    private void CaptureSession(AudioInterop.IMMDeviceEnumerator? enumerator)
    {
        bool localEnumerator = false;
        if (enumerator == null)
        {
            _step = "create-enumerator";
            enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            localEnumerator = true;
        }

        AudioInterop.IMMDevice? device = null;
        object? clientObj = null;
        object? captureObj = null;

        try
        {
            // 在获取默认端点之前先快照 epoch，杜绝设置期间设备切换导致的唤醒丢失竞态
            var epoch = Interlocked.Read(ref _deviceEpoch);

            _step = "get-endpoint";
            Check(enumerator.GetDefaultAudioEndpoint(
                AudioInterop.ERender, AudioInterop.EConsole, out device));

            string? deviceId = null;
            try
            {
                if (device.GetId(out var id) == 0) deviceId = id;
            }
            catch { }
            Volatile.Write(ref _currentDeviceId, deviceId);

            _step = "activate-client";
            var clientIid = AudioInterop.IID_IAudioClient;
            Check(device.Activate(ref clientIid, AudioInterop.CLSCTX_ALL, IntPtr.Zero, out clientObj));
            var client = (AudioInterop.IAudioClient)clientObj;

            _step = "mix-format";
            Check(client.GetMixFormat(out var formatPtr));

            int channels;
            bool isFloat;
            int bitsPerSample;
            try
            {
                var format = Marshal.PtrToStructure<AudioInterop.WaveFormatEx>(formatPtr);
                channels = Math.Max(1, (int)format.Channels);
                _sampleRate = (int)Math.Max(8000, format.SamplesPerSec);
                bitsPerSample = format.BitsPerSample;

                if (format.FormatTag == AudioInterop.WAVE_FORMAT_IEEE_FLOAT && bitsPerSample == 32)
                {
                    isFloat = true;
                }
                else if (format.FormatTag == AudioInterop.WAVE_FORMAT_PCM && bitsPerSample is 16 or 32)
                {
                    isFloat = false;
                }
                else if (format.FormatTag == AudioInterop.WAVE_FORMAT_EXTENSIBLE && format.CbSize >= 22)
                {
                    var ext = Marshal.PtrToStructure<AudioInterop.WaveFormatExtensible>(formatPtr);
                    if (ext.SubFormat == AudioInterop.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && bitsPerSample == 32)
                    {
                        isFloat = true;
                    }
                    else if (ext.SubFormat == AudioInterop.KSDATAFORMAT_SUBTYPE_PCM && bitsPerSample is 16 or 32)
                    {
                        isFloat = false;
                    }
                    else
                    {
                        throw new NotSupportedException(
                            $"未支持的音频格式 tag=0x{format.FormatTag:X4} bits={bitsPerSample} sub={ext.SubFormat}");
                    }
                }
                else
                {
                    throw new NotSupportedException(
                        $"未支持的音频格式 tag=0x{format.FormatTag:X4} bits={bitsPerSample}");
                }

                _step = $"initialize ch={channels} bits={bitsPerSample} float={(isFloat ? 1 : 0)}";
                // 100ms 缓冲，环回模式不需要低延迟
                Check(client.Initialize(
                    AudioInterop.AUDCLNT_SHAREMODE_SHARED,
                    AudioInterop.AUDCLNT_STREAMFLAGS_LOOPBACK,
                    1_000_000, 0, formatPtr, IntPtr.Zero));
            }
            finally
            {
                AudioInterop.CoTaskMemFree(formatPtr);
            }

            _step = "get-capture-service";
            var captureIid = AudioInterop.IID_IAudioCaptureClient;
            Check(client.GetService(ref captureIid, out captureObj));
            var capture = (AudioInterop.IAudioCaptureClient)captureObj;

            _step = "start";
            Check(client.Start());
            Interlocked.Increment(ref _sessionStartCount);
            IsAvailable = true;

            while (_running)
            {
                if (Interlocked.Read(ref _deviceEpoch) != epoch) break;

                _step = "packet-size";
                Check(capture.GetNextPacketSize(out var frames));

                WriteProbe();

                if (frames == 0)
                {
                    var nowMs = Environment.TickCount64;
                    // 正常播放时 WASAPI 每 10-20ms 吐包，5ms 轮询看到 frames==0 并不代表静音；
                    // 仅超过 EmptyPacketDecayGraceMs 持续无新包时才按固定节拍自然衰减。
                    HandleEmptyPacket(nowMs);

                    // 静音超过 2 秒就退避轮询：没人放歌时不必每秒醒 200 次。
                    // 80ms 仍短于 100ms 的环回缓冲，声音恢复时最多丢几帧频谱、律动立刻跟上；
                    // 一旦重新采到信号（_lastSignalTicks 刷新）就回到 5ms 快轮询
                    var silentMs = nowMs - Interlocked.Read(ref _lastSignalTicks);
                    var waitMs = silentMs > SilentBackoffAfterMs ? SilentPollMs : ActivePollMs;
                    if (!SleepUnlessStopped(waitMs)) break;
                    continue;
                }

                while (frames > 0 && _running)
                {
                    if (Interlocked.Read(ref _deviceEpoch) != epoch) break;

                    var getHr = capture.GetBuffer(out var data, out var count, out var flags, out _, out _);
                    Check(getHr);
                    if (getHr != 0)
                    {
                        Decay();
                        break;
                    }

                    try
                    {
                        if (count > 0 && data != IntPtr.Zero && (flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0)
                            Analyze(data, count, channels, isFloat, bitsPerSample);
                        else
                            DecayWithTimestamp(Environment.TickCount64);
                    }
                    finally
                    {
                        capture.ReleaseBuffer(count);
                    }

                    Check(capture.GetNextPacketSize(out frames));
                }
            }
        }
        finally
        {
            Volatile.Write(ref _currentDeviceId, null);
            if (clientObj is AudioInterop.IAudioClient client)
            {
                try { client.Stop(); } catch { }
            }
            IsAvailable = false;
            if (captureObj != null)
            {
                try { Marshal.ReleaseComObject(captureObj); } catch { }
            }
            if (clientObj != null)
            {
                try { Marshal.ReleaseComObject(clientObj); } catch { }
            }
            if (device != null)
            {
                try { Marshal.ReleaseComObject(device); } catch { }
            }
            if (localEnumerator && enumerator != null)
            {
                try { Marshal.ReleaseComObject(enumerator); } catch { }
            }
        }
    }

    private unsafe void Analyze(IntPtr data, uint frames, int channels, bool isFloat, int bitsPerSample)
    {
        if (data == IntPtr.Zero || frames == 0 || channels <= 0) return;

        var nowMs = Environment.TickCount64;
        _lastAudioPacketTicks = nowMs;
        _lastDecayTicks = nowMs;

        double sumSq = 0;

        if (isFloat)
        {
            var p = (float*)data;
            for (uint i = 0; i < frames; i++)
            {
                double s = 0;
                for (var c = 0; c < channels; c++)
                {
                    var sample = p[(i * channels) + c];
                    if (float.IsFinite(sample)) s += sample;
                }
                s /= channels;
                if (!double.IsFinite(s)) s = 0;

                sumSq += s * s;
                PushSample(s);
            }
        }
        else if (bitsPerSample == 32)
        {
            var p = (int*)data;
            for (uint i = 0; i < frames; i++)
            {
                double s = 0;
                for (var c = 0; c < channels; c++) s += p[(i * channels) + c] / 2147483648.0;
                s /= channels;
                if (!double.IsFinite(s)) s = 0;

                sumSq += s * s;
                PushSample(s);
            }
        }
        else
        {
            var p = (short*)data;
            for (uint i = 0; i < frames; i++)
            {
                double s = 0;
                for (var c = 0; c < channels; c++) s += p[(i * channels) + c] / 32768.0;
                s /= channels;
                if (!double.IsFinite(s)) s = 0;

                sumSq += s * s;
                PushSample(s);
            }
        }

        var rms = Math.Sqrt(sumSq / frames);
        Publish(double.IsFinite(rms) ? rms : 0);
    }

    /// <summary>累积单声道采样，攒满一帧就做一次 FFT。</summary>
    private void PushSample(double sample)
    {
        _fftBuffer[_fftFill++] = sample;
        if (_fftFill < FftSize) return;

        _fftFill = 0;
        ComputeSpectrum();
    }

    private void ComputeSpectrum()
    {
        // 加 Hann 窗：不加窗的话每帧边界的突变会在频谱里糊出一片旁瓣
        for (var i = 0; i < FftSize; i++)
        {
            _fftRe[i] = _fftBuffer[i] * _window[i];
            _fftIm[i] = 0;
        }

        Fft(_fftRe, _fftIm);

        var snapshot = NextSpectrumSlot();
        var binHz = _sampleRate / (double)FftSize;
        var lowBin = Math.Max(1, (int)(40 / binHz));   // 40Hz 以下多是直流与噪声

        for (var band = 0; band < BandCount; band++)
        {
            var hiBin = Math.Min(FftSize / 2 - 1, (int)(BandEdges[band] / binHz));
            if (hiBin < lowBin) hiBin = lowBin;

            double sum = 0;
            for (var bin = lowBin; bin <= hiBin; bin++)
            {
                var re = _fftRe[bin];
                var im = _fftIm[bin];
                sum += Math.Sqrt((re * re) + (im * im));
            }

            var magnitude = sum / (hiBin - lowBin + 1);
            if (!double.IsFinite(magnitude)) magnitude = 0;
            lowBin = hiBin + 1;

            // 每段单独跟踪峰值：高频能量天然比低频低一个数量级，
            // 用同一个增益的话高频那几根永远趴着不动。
            _bandPeak[band] = Math.Max(_bandPeak[band] * BandPeakDecay, magnitude);
            if (!double.IsFinite(_bandPeak[band])) _bandPeak[band] = 0;
            // 先按本段峰值归一化，再乘增益、套 gamma 拉开强弱拍动态反差。
            var ratio = Math.Clamp(magnitude / Math.Max(_bandPeak[band], 1e-4) * BandGain, 0, 1);
            var target = Math.Pow(ratio, BandGamma);
            if (!double.IsFinite(target)) target = 0;

            _bandSmooth[band] += (target - _bandSmooth[band])
                * (target > _bandSmooth[band] ? RiseRate : FallRate);
            if (!double.IsFinite(_bandSmooth[band])) _bandSmooth[band] = 0;

            snapshot[band] = (float)Math.Clamp(_bandSmooth[band], 0, 1);
        }

        _spectrumZeroed = false;
        _spectrum = snapshot;
    }

    private float[] NextSpectrumSlot()
    {
        _spectrumRingIndex = (_spectrumRingIndex + 1) % _spectrumRing.Length;
        return _spectrumRing[_spectrumRingIndex];
    }

    private static double[] BuildHannWindow(int size)
    {
        var w = new double[size];
        for (var i = 0; i < size; i++) w[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (size - 1)));
        return w;
    }

    /// <summary>原地 radix-2 Cooley–Tukey FFT。</summary>
    private static void Fft(double[] re, double[] im)
    {
        var n = re.Length;

        // 位反转置换
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;

            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = -2 * Math.PI / len;
            var wRe = Math.Cos(angle);
            var wIm = Math.Sin(angle);
            var half = len >> 1;

            for (var i = 0; i < n; i += len)
            {
                double curRe = 1, curIm = 0;

                for (var j = 0; j < half; j++)
                {
                    var uRe = re[i + j];
                    var uIm = im[i + j];
                    var vRe = (re[i + j + half] * curRe) - (im[i + j + half] * curIm);
                    var vIm = (re[i + j + half] * curIm) + (im[i + j + half] * curRe);

                    re[i + j] = uRe + vRe;
                    im[i + j] = uIm + vIm;
                    re[i + j + half] = uRe - vRe;
                    im[i + j + half] = uIm - vIm;

                    var nextRe = (curRe * wRe) - (curIm * wIm);
                    curIm = (curRe * wIm) + (curIm * wRe);
                    curRe = nextRe;
                }
            }
        }
    }

    /// <summary>
    /// 归一化 + 平滑。
    /// 归一化用缓慢衰减的峰值跟踪而不是固定增益 —— 否则小音量时频谱条几乎不动、
    /// 大音量时又一直顶满，观感完全取决于系统音量。
    /// </summary>
    private void Publish(double rms)
    {
        if (!double.IsFinite(rms) || rms < 0) rms = 0;

        _peakLevel = Math.Max(_peakLevel * PeakDecay, rms);
        if (!double.IsFinite(_peakLevel) || _peakLevel < PeakFloor) _peakLevel = PeakFloor;

        var targetLevel = Math.Clamp(rms / Math.Max(_peakLevel, PeakFloor), 0, 1);
        _smoothLevel += (targetLevel - _smoothLevel) * (targetLevel > _smoothLevel ? RiseRate : FallRate);
        if (!double.IsFinite(_smoothLevel)) _smoothLevel = 0;
        _level = (float)Math.Clamp(_smoothLevel, 0, 1);

        // 只有真的有声音才算活跃，静音时让渲染循环得以停下
        if (rms > 0.0015)
        {
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastSignalTicks);
            var silenceGapMs = prev > 0 ? now - prev : long.MaxValue;
            var wasStale = silenceGapMs > 1500;
            Interlocked.Exchange(ref _lastSignalTicks, now);

            if (silenceGapMs >= PipelineLatencyCalibrator.MinSilenceBeforeResumeMs)
                AudioOnsetDetected?.Invoke(now);

            // 从"静了很久"回到有声：叫醒岛体的渲染循环。
            // 只靠媒体事件那一次触发不够 —— 那一刻常常还没有声音（前奏、缓冲、切歌间隙），
            // 循环会在形变结束后按 IsPulsing=false 停掉，之后没人再叫醒它，
            // 频谱就永久冻在 0（表现就是"音频条死了"）。
            if (wasStale) SignalResumed?.Invoke();
        }
    }

    private bool HandleEmptyPacket(long nowMs)
    {
        if (_lastAudioPacketTicks > 0 && nowMs - _lastAudioPacketTicks < EmptyPacketDecayGraceMs)
            return false;

        if (_lastDecayTicks > 0 && nowMs - _lastDecayTicks < EmptyPacketDecayIntervalMs)
            return false;

        _lastDecayTicks = nowMs;
        Decay();
        return true;
    }

    private void DecayWithTimestamp(long nowMs)
    {
        _lastDecayTicks = nowMs;
        Decay();
    }

    private void Decay()
    {
        if (_spectrumZeroed && _smoothLevel <= 1e-4)
        {
            _level = 0;
            return;
        }

        if (!double.IsFinite(_smoothLevel)) _smoothLevel = 0;
        _smoothLevel *= 1 - FallRate;
        if (_smoothLevel <= 1e-4) _smoothLevel = 0;
        _level = (float)Math.Clamp(_smoothLevel, 0, 1);

        var snapshot = NextSpectrumSlot();
        var allZero = true;
        for (var i = 0; i < BandCount; i++)
        {
            if (!double.IsFinite(_bandSmooth[i])) _bandSmooth[i] = 0;
            _bandSmooth[i] *= 1 - FallRate;
            if (_bandSmooth[i] <= 1e-4) _bandSmooth[i] = 0;
            var val = (float)Math.Clamp(_bandSmooth[i], 0, 1);
            snapshot[i] = val;
            if (val > 0f) allZero = false;
        }

        _spectrumZeroed = allZero;
        _spectrum = snapshot;
    }

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }
}
