using System.Diagnostics;
using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Audio;

/// <summary>스테레오 16bit 48kHz 한 덩어리.</summary>
public delegate void StereoTap(ReadOnlySpan<short> samples);

/// <summary>
/// 캡처한 소리를 기본 출력 장치로 바로 내보낸다 (WASAPI 공유 모드 · 이벤트 방식).
///
/// 흐름: 캡처 스레드가 <see cref="Push"/> 로 링 버퍼에 넣고(스테레오 16비트로 바꿔서) → 렌더 스레드가 장치가 비운 만큼 꺼내 채운다.
/// 장치에는 늘 48kHz · 2ch · 16bit 로 넘기고 장치 포맷(보통 float)으로의 변환은 Windows 에 맡긴다(AUTOCONVERTPCM).
///
/// <b>지연 관리</b> — 캡처보드(HDMI)와 헤드셋은 시계가 달라 시간이 지나면 링 버퍼가 조금씩 늘거나 준다:
/// 늘어서 <see cref="MaxMs"/> 를 넘으면 <see cref="TargetMs"/> 까지 버린다(지연이 쌓이지 않게 · 이음매는 겹쳐 섞는다).
/// 줄어서 한 주기(10ms)쯤만 남으면 비기 전에 2 ~ 5ms 씩 비슷한 파형끼리 이어 붙여 늘린다(<see cref="Stretch"/> · 들리지 않게).
/// 그래도 장치 버퍼가 비면 <see cref="TargetMs"/> 만큼 다시 모일 때까지 기다린다. 버림 · 끊김은 횟수를 센다.
/// 비는 순간은 마지막 값에서 0 으로 줄이고 다시 시작할 때는 키운다 — 뚝 끊으면 고음이 째지듯 튄다.
///
/// <b>여유</b> (12-19): 전에는 20ms 만 모아 렌더 스레드가 한 주기(10ms)만 늦어도 10ms 가 통째로 비었고, 그 사이 새 소리가 들어와 있으면
/// 끊김으로 세지도 않았다(루프백으로 480 샘플 빈틈을 잡음 · 앱의 횟수는 그대로). 지금은 30ms 를 모으고, 링이 아니라 장치 버퍼에 미리 넣어 두며,
/// 마지막으로 넣은 양과 지난 시간으로 장치가 비었던 것을 알아내 센다.
/// 링이 빈 동안 무음을 써 넣지 않는다 — 써 넣으면 그만큼 장치 버퍼에 쌓여 지연이 된다.
///
/// 내보낼 장치는 <see cref="DeviceId"/>(설정 창에서 고름 · 없으면 Windows 기본 장치). 장치를 뺐다 꽂거나(무효화) 장치를 바꾸면
/// 렌더 스레드가 다시 연다 — 고른 장치가 없으면 기본 장치로.
/// COM 객체는 전부 렌더 스레드(MTA) 안에서만 만들고 쓴다 — UI 스레드는 STA 라 넘나들면 마샬링이 낀다.
/// </summary>
public sealed class WasapiOutput : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const long BufferDuration100ns = 400_000;   // 장치 버퍼 40ms (모은 것을 여기 미리 넣어 둔다 — 지연은 크기가 아니라 모은 양이 정한다)
    private const int FadeFrames = SampleRate * 5 / 1000;   // 5ms
    private const int PeriodFrames = SampleRate / 100;       // 10ms — Windows 가 한 번에 가져가는 양 (캡처보드가 주는 덩어리도 같다)

    private readonly object _gate = new();
    private readonly short[] _ring = new short[SampleRate * Channels];   // 1초
    private int _readPos, _count;   // 샘플 단위 (프레임 × 2)
    private short[] _convert = new short[4096];

    // 렌더 스레드만 쓴다
    private int _fadeIn;             // 남은 키우기 프레임
    private short _lastL, _lastR;    // 장치에 마지막으로 넣은 값

    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly AutoResetEvent _pushed = new(false);   // 새 소리 — 늦게 온 것도 장치가 비기 전에 바로 넣는다
    private volatile bool _stop;
    private int _inChannels = 2;
    private int _inBits = 16;

    private long _underruns, _drops;
    private volatile int _latencyMs;
    private volatile string? _error;
    private volatile bool _defaultChanged;

    /// <summary>모아 두는 목표 (밀리초). 작을수록 지연이 짧고 끊김에 약하다. 캡처보드가 10ms 씩 줘서 25 면 실제로는 30 이 모인다.</summary>
    public int TargetMs { get; init; } = 25;

    /// <summary>이보다 쌓이면 목표까지 버린다.</summary>
    public int MaxMs { get; init; } = 60;

    /// <summary>0 ~ 1 (소프트웨어 볼륨 — 시스템 볼륨과 따로).</summary>
    public float Volume { get; set; } = 1f;

    public bool Muted { get; set; }

    private volatile string? _deviceId;
    private volatile string? _deviceName;

    /// <summary>내보낼 장치 ID (null = Windows 기본 장치). 바꾸면 렌더 스레드가 다시 연다. 그 장치가 없으면 기본 장치로.</summary>
    public string? DeviceId
    {
        get => _deviceId;
        set
        {
            if (value == _deviceId) return;
            _deviceId = value;
            ReopenDefaultDevice();
        }
    }

    /// <summary>지금 열린 장치 이름 (못 열었으면 null).</summary>
    public string? DeviceName => _deviceName;

    /// <summary>링 버퍼 + 장치 버퍼에 쌓인 소리 (대략의 출력 지연).</summary>
    public int LatencyMs => _latencyMs;
    public long Underruns => Interlocked.Read(ref _underruns);
    public long Drops => Interlocked.Read(ref _drops);

    /// <summary>장치를 못 연 이유 (열리면 null).</summary>
    public string? Error => _error;

    public WasapiOutput()
    {
        _thread = new Thread(RenderLoop) { IsBackground = true, Name = "WASAPI 출력" };
    }

    /// <summary>스테레오 16bit 로 바꾼 소리를 함께 받는다 (녹화 · 넣는 스레드에서 불린다 — 오래 붙잡지 않는다).</summary>
    public StereoTap? Tap { get; set; }

    /// <summary>캡처 쪽 포맷 (16비트만). 2ch 가 아니면 스테레오로 섞는다.</summary>
    public void SetInputFormat(int channels, int bitsPerSample)
    {
        if (bitsPerSample != 16) throw new NotSupportedException($"16비트 소리만 받을 수 있어요 ({bitsPerSample}비트)");
        _inChannels = Math.Max(1, channels);
        _inBits = bitsPerSample;
    }

    public void Start()
    {
        _thread.Start();
        WatchDefaultDevice();
    }

    // Windows 기본 출력 장치가 바뀌면(헤드셋 ↔ 스피커) 따라간다 — 장치를 고른 경우(DeviceId)는 그대로 둔다.
    // 전에는 장치가 무효화될 때만 다시 열어서, 기본 장치를 바꿔도 소리가 원래 장치로 계속 나갔다(11-29).
    private IMMDeviceEnumerator? _watchEnumerator;
    private DefaultDeviceWatcher? _watcher;

    private void WatchDefaultDevice()
    {
        try
        {
            _watchEnumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudioGuids.MMDeviceEnumerator, throwOnError: true)!)!;
            _watcher = new DefaultDeviceWatcher(this);
            if (_watchEnumerator.RegisterEndpointNotificationCallback(_watcher) != 0) _watcher = null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            _watcher = null;   // 알림을 못 받으면 예전처럼 장치가 무효화될 때만 다시 연다
        }
    }

    [System.Runtime.InteropServices.ComVisible(true)]
    private sealed class DefaultDeviceWatcher(WasapiOutput owner) : IMMNotificationClient
    {
        public int OnDefaultDeviceChanged(int dataFlow, int role, string? defaultDeviceId)
        {
            if (dataFlow == CoreAudio.EDataFlowRender && role == CoreAudio.ERoleConsole && owner._deviceId is null)
                owner.ReopenDefaultDevice();
            return 0;
        }

        public int OnDeviceStateChanged(string deviceId, int newState) => 0;
        public int OnDeviceAdded(string deviceId) => 0;
        public int OnDeviceRemoved(string deviceId) => 0;
        public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0;
    }

    /// <summary>기본 출력 장치가 바뀌었다 — 다음 기회에 다시 연다.</summary>
    public void ReopenDefaultDevice()
    {
        _defaultChanged = true;
        _wake.Set();
    }

    /// <summary>캡처 스레드에서 부른다. data 는 이 호출 안에서만 읽는다.</summary>
    public unsafe void Push(IntPtr data, int bytes)
    {
        var ch = _inChannels;
        var frames = bytes / (ch * (_inBits / 8));
        if (frames <= 0) return;
        if (_convert.Length < frames * Channels) _convert = new short[frames * Channels * 2];

        var src = (short*)data;
        var dst = _convert;
        if (ch == 2)
        {
            new ReadOnlySpan<short>(src, frames * 2).CopyTo(dst);
        }
        else if (ch == 1)
        {
            for (var i = 0; i < frames; i++) dst[2 * i] = dst[2 * i + 1] = src[i];
        }
        else
        {
            // 다채널 → 스테레오: 앞 왼쪽 · 오른쪽 + 가운데(3번째)를 -3dB 로 양쪽에
            for (var i = 0; i < frames; i++)
            {
                var f = src + i * ch;
                var c = 0.7071f * f[2];
                dst[2 * i] = Clamp(f[0] + c);
                dst[2 * i + 1] = Clamp(f[1] + c);
            }
        }

        Tap?.Invoke(new ReadOnlySpan<short>(dst, 0, frames * Channels));   // 녹화 (12-14)

        var n = frames * Channels;
        lock (_gate)
        {
            // 넘치면 가장 오래된 것부터 버린다 (렌더가 멈춘 경우 — 장치를 못 연 동안 등)
            var overflow = _count + n - _ring.Length;
            if (overflow > 0)
            {
                _readPos = (_readPos + overflow) % _ring.Length;
                _count -= overflow;
            }
            var write = (_readPos + _count) % _ring.Length;
            var first = Math.Min(n, _ring.Length - write);
            Array.Copy(dst, 0, _ring, write, first);
            if (first < n) Array.Copy(dst, first, _ring, 0, n - first);
            _count += n;
        }
        _pushed.Set();
    }

    private static short Clamp(float v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    private void RenderLoop()
    {
        var taskIndex = 0;
        var mmcss = CoreAudio.AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex);
        try
        {
            while (!_stop)
            {
                try
                {
                    RunDevice();
                    _error = null;
                }
                catch (Exception ex)
                {
                    _error = ex.Message;
                    _wake.WaitOne(1000);   // 장치가 없거나 막혔다 — 잠깐 뒤 다시
                }
            }
        }
        finally
        {
            if (mmcss != IntPtr.Zero) CoreAudio.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    /// <summary>기본 장치를 열어 멈추라고 하거나 장치가 무효화될 때까지 채운다.</summary>
    private void RunDevice()
    {
        _defaultChanged = false;
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudioGuids.MMDeviceEnumerator, throwOnError: true)!)!;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioRenderClient? render = null;
        using var deviceEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        try
        {
            // 고른 장치가 있으면 그것, 없거나 빠져 있으면 기본 장치
            var wanted = _deviceId;
            if (wanted is null || enumerator.GetDevice(wanted, out device) != 0 || device.GetState(out var state) != 0 || state != CoreAudio.DeviceStateActive)
                Com.Check(enumerator.GetDefaultAudioEndpoint(CoreAudio.EDataFlowRender, CoreAudio.ERoleConsole, out device), "기본 출력 장치");
            _deviceName = AudioDevices.FriendlyName(device);
            var iid = CoreAudioGuids.IidAudioClient;
            Com.Check(device.Activate(ref iid, CoreAudio.ClsCtxAll, IntPtr.Zero, out var clientObj), "IAudioClient");
            client = (IAudioClient)clientObj;

            var format = WaveFormatEx.Pcm(SampleRate, Channels, 16);
            var flags = CoreAudio.StreamFlagsEventCallback | CoreAudio.StreamFlagsAutoConvertPcm | CoreAudio.StreamFlagsSrcDefaultQuality;
            Com.Check(client.Initialize(CoreAudio.ShareModeShared, flags, BufferDuration100ns, 0, ref format, IntPtr.Zero), "IAudioClient.Initialize");
            Com.Check(client.SetEventHandle(deviceEvent.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            Com.Check(client.GetBufferSize(out var bufferFrames), "GetBufferSize");
            var rid = CoreAudioGuids.IidAudioRenderClient;
            Com.Check(client.GetService(ref rid, out var renderObj), "IAudioRenderClient");
            render = (IAudioRenderClient)renderObj;
            Com.Check(client.Start(), "IAudioClient.Start");

            var targetFrames = SampleRate * TargetMs / 1000;
            var maxFrames = SampleRate * MaxMs / 1000;
            var prebuffering = true;
            var waits = new WaitHandle[] { deviceEvent, _wake, _pushed };
            (_fadeIn, _lastL, _lastR) = (FadeFrames, 0, 0);
            long filledAt = 0, levelSum = 0;   // 마지막으로 넣은 때 · 여유(링 + 장치)의 1초 평균
            int filled = 0, levelCount = 0;
            var stretch = false;

            while (!_stop && !_defaultChanged)
            {
                var signal = WaitHandle.WaitAny(waits, 100);
                var hr = client.GetCurrentPadding(out var padding);
                if (hr == CoreAudio.DeviceInvalidated) return;   // 장치가 빠졌다 — 바깥 루프가 기본 장치로 다시 연다
                Com.Check(hr, "GetCurrentPadding");

                var avail = (int)(bufferFrames - padding);
                int ringFrames;
                lock (_gate) ringFrames = _count / Channels;

                if (prebuffering)
                {
                    if (ringFrames < targetFrames) { _latencyMs = (int)((ringFrames + padding) * 1000L / SampleRate); continue; }
                    prebuffering = false;
                }
                else if (padding == 0)
                {
                    // 장치가 다 썼다. 다음에 가져가기까지(10ms) 새 소리가 오면 안 빈다 — 조금 기다려 본다
                    for (var until = Environment.TickCount64 + 6; ringFrames < PeriodFrames && Environment.TickCount64 < until;)
                    {
                        _pushed.WaitOne(2);
                        lock (_gate) ringFrames = _count / Channels;
                    }
                    var starvedMs = Stopwatch.GetElapsedTime(filledAt).TotalMilliseconds - filled * 1000.0 / SampleRate;
                    var empty = ringFrames < PeriodFrames;
                    if (empty || starvedMs > 5)   // 곧 빈다 · 이미 비었다(이 스레드가 늦었다 — 링에 소리가 있어도)
                    {
                        Interlocked.Increment(ref _underruns);
                        _fadeIn = FadeFrames;
                    }
                    if (empty)
                    {
                        WriteTail(render);
                        prebuffering = true;
                        continue;
                    }
                }
                if (signal == 0)
                {
                    levelSum += ringFrames + padding;
                    if (++levelCount == 100)
                    {
                        stretch = levelSum / levelCount < PeriodFrames * 3 / 2;   // 평균 15ms 아래 = 한 주기만 늦어도 빈다
                        levelSum = levelCount = 0;
                    }
                }
                if (stretch && ringFrames >= PeriodFrames)
                {
                    ringFrames += Stretch();
                    stretch = false;   // 1초 뒤에 다시 본다
                }
                if (ringFrames + (int)padding > maxFrames)
                {
                    var drop = Math.Min(ringFrames, ringFrames + (int)padding - targetFrames);
                    Discard(drop);
                    ringFrames -= drop;
                    Interlocked.Increment(ref _drops);
                }

                var n = Math.Min(avail, ringFrames);
                if (n <= 0) continue;
                hr = render.GetBuffer((uint)n, out var buffer);
                if (hr == CoreAudio.DeviceInvalidated) return;
                Com.Check(hr, "GetBuffer");
                var silent = Read(buffer, n);
                hr = render.ReleaseBuffer((uint)n, silent ? CoreAudio.BufferFlagsSilent : 0);
                if (hr == CoreAudio.DeviceInvalidated) return;
                Com.Check(hr, "ReleaseBuffer");
                (filledAt, filled) = (Stopwatch.GetTimestamp(), (int)padding + n);

                _latencyMs = (int)((ringFrames + padding) * 1000L / SampleRate);   // 방금 넘긴 n 은 링에서 장치로 옮겨 갔을 뿐
            }
            client.Stop();
        }
        finally
        {
            Com.Release(render);
            Com.Release(client);
            Com.ReleaseShared(device);
            Com.ReleaseShared(enumerator);
        }
    }

    /// <summary>가장 오래된 frames 를 버린다. 버린 앞과 남은 앞을 5ms 겹쳐 섞어 이음매가 튀지 않게 한다.</summary>
    private void Discard(int frames)
    {
        lock (_gate)
        {
            var n = Math.Min(frames * Channels, _count);
            var fade = FadeFrames * Channels;
            if (n >= fade && _count - n >= fade)
            {
                for (var i = 0; i < fade; i++)
                {
                    var t = (i / Channels + 1f) / (FadeFrames + 1);
                    var to = (_readPos + n + i) % _ring.Length;
                    _ring[to] = (short)(_ring[(_readPos + i) % _ring.Length] * (1 - t) + _ring[to] * t);
                }
            }
            _readPos = (_readPos + n) % _ring.Length;
            _count -= n;
        }
    }

    /// <summary>
    /// 앞쪽 소리를 2 ~ 5ms 되풀이해 여유를 늘린다 — 캡처보드 시계가 헤드셋보다 느리면 여유가 천천히 줄어 결국 빈다.
    /// 가장 비슷한 파형이 다시 나오는 자리를 찾아 5ms 겹쳐 섞으므로 이음매가 들리지 않는다. 늘린 프레임 수를 돌려준다.
    /// </summary>
    private int Stretch()
    {
        const int minLag = SampleRate * 2 / 1000, maxLag = PeriodFrames - FadeFrames;
        lock (_gate)
        {
            if (_count < PeriodFrames * Channels || _count + maxLag * Channels > _ring.Length) return 0;
            int At(int frame, int ch) => _ring[(_readPos + frame * Channels + ch) % _ring.Length];
            int best = maxLag;
            var bestScore = double.MinValue;
            for (var lag = minLag; lag <= maxLag; lag++)
            {
                double xy = 0, yy = 1;
                for (var i = 0; i < FadeFrames; i += 2)
                {
                    double x = At(i, 0) + At(i, 1), y = At(i + lag, 0) + At(i + lag, 1);
                    xy += x * y;
                    yy += y * y;
                }
                var score = xy / Math.Sqrt(yy);
                if (score > bestScore) (bestScore, best) = (score, lag);
            }

            // [0, lag) 그대로 → [lag, lag + 5ms) 에서 처음으로 되돌아가며 섞기 → 이어서 5ms 뒤부터 원래대로
            var front = new short[(best + FadeFrames) * Channels];
            for (var i = 0; i < best + FadeFrames; i++)
            {
                var t = i < best ? 0f : (i - best + 1f) / (FadeFrames + 1);
                for (var ch = 0; ch < Channels; ch++)
                    front[i * Channels + ch] = (short)(t == 0 ? At(i, ch) : At(i, ch) * (1 - t) + At(i - best, ch) * t);
            }
            _readPos = (_readPos - best * Channels + _ring.Length) % _ring.Length;
            _count += best * Channels;
            for (var i = 0; i < front.Length; i++) _ring[(_readPos + i) % _ring.Length] = front[i];
            return best;
        }
    }

    /// <summary>소리가 끊길 때 마지막 값에서 0 으로 5ms 에 걸쳐 줄인다 (뚝 떨어지면 튀는 소리가 난다).</summary>
    private unsafe void WriteTail(IAudioRenderClient render)
    {
        if (_lastL == 0 && _lastR == 0) return;
        if (render.GetBuffer(FadeFrames, out var buffer) != 0) return;   // 못 쓰면 그냥 끊긴다 — 장치 오류는 다음 바퀴가 처리한다
        var dst = (short*)buffer;
        for (var i = 0; i < FadeFrames; i++)
        {
            var t = 1 - (i + 1f) / FadeFrames;
            dst[2 * i] = (short)(_lastL * t);
            dst[2 * i + 1] = (short)(_lastR * t);
        }
        render.ReleaseBuffer(FadeFrames, 0);
        (_lastL, _lastR) = (0, 0);
    }

    /// <summary>링에서 frames 만큼 꺼내 장치 버퍼에 쓴다 (볼륨 적용). 무음이면 true.</summary>
    private unsafe bool Read(IntPtr buffer, int frames)
    {
        var muted = Muted;
        var volume = Math.Clamp(Volume, 0f, 1f);
        var dst = (short*)buffer;
        var n = frames * Channels;
        lock (_gate)
        {
            if (muted || volume <= 0f)
            {
                _readPos = (_readPos + n) % _ring.Length;
                _count -= n;
                (_lastL, _lastR) = (0, 0);
                return true;
            }
            for (var i = 0; i < n; i++)
            {
                var s = _ring[(_readPos + i) % _ring.Length];
                dst[i] = volume >= 0.999f ? s : (short)(s * volume);
            }
            _readPos = (_readPos + n) % _ring.Length;
            _count -= n;
        }
        for (var i = 0; i < frames && _fadeIn > 0; i++, _fadeIn--)
        {
            var t = 1 - _fadeIn / (float)FadeFrames;
            dst[2 * i] = (short)(dst[2 * i] * t);
            dst[2 * i + 1] = (short)(dst[2 * i + 1] * t);
        }
        (_lastL, _lastR) = (dst[n - 2], dst[n - 1]);
        return false;
    }

    public void Dispose()
    {
        // 닫는 길에서는 죽지 않게 — 알림 해제가 실패해도 프로세스가 끝나면 함께 정리된다
        try { if (_watcher is not null) _watchEnumerator?.UnregisterEndpointNotificationCallback(_watcher); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.InvalidComObjectException) { }
        _stop = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(2000);
        _wake.Dispose();
        _pushed.Dispose();
    }
}
