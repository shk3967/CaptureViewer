using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Audio;

/// <summary>
/// Windows 녹음 장치에서 소리를 받는다 (WASAPI 공유 모드 · 이벤트 방식) — 캡처 필터에 소리 핀이 없는 캡처보드용.
/// GC570(Live Gamer HD 2)은 소리를 영상 장치의 핀이 아니라 "디지털 오디오 인터페이스" 녹음 장치로 따로 낸다(11-29 · 친구 PC).
///
/// 늘 48kHz · 2ch · 16bit 로 받는다(장치 포맷에서의 변환은 AUTOCONVERTPCM). 받은 묶음은 <see cref="WasapiOutput.Push"/> 와 같은 모양으로 넘긴다.
/// 장치가 무음 표시(SILENT)를 붙이면 0 으로 채워 넘긴다 — 건너뛰면 출력 쪽 링이 비어 끊김으로 센다.
/// 장치가 빠지거나 실패하면 1초 뒤 다시 연다. COM 객체는 이 스레드(MTA) 안에서만 만들고 쓴다.
/// </summary>
public sealed class WasapiCapture : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BytesPerFrame = Channels * 2;
    private const long BufferDuration100ns = 200_000;   // 장치 버퍼 20ms

    private readonly string _deviceId;
    private readonly Action<IntPtr, int> _onData;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _stop;
    private volatile string? _error;
    private long _frames;
    private byte[] _silence = new byte[BytesPerFrame * 960];

    /// <summary>녹음 장치 이름 (만들 때 읽어 둔다).</summary>
    public string Name { get; }

    /// <summary>장치를 못 연 이유 (열리면 null).</summary>
    public string? Error => _error;

    /// <summary>지금까지 받은 프레임 수 (시험 · 상태 확인용).</summary>
    public long Frames => Interlocked.Read(ref _frames);

    public WasapiCapture(string deviceId, string name, Action<IntPtr, int> onData)
    {
        _deviceId = deviceId;
        _onData = onData;
        Name = name;
        _thread = new Thread(Loop) { IsBackground = true, Name = "WASAPI 녹음" };
    }

    public void Start()
    {
        if (!_thread.IsAlive && !_stop) _thread.Start();
    }

    private void Loop()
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
                }
                catch (Exception ex)
                {
                    _error = ex.Message;
                    _wake.WaitOne(1000);
                }
            }
        }
        finally
        {
            if (mmcss != IntPtr.Zero) CoreAudio.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    private unsafe void RunDevice()
    {
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudioGuids.MMDeviceEnumerator, throwOnError: true)!)!;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        using var deviceEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        try
        {
            Com.Check(enumerator.GetDevice(_deviceId, out device), "녹음 장치");
            Com.Check(device.GetState(out var state), "녹음 장치 상태");
            if (state != CoreAudio.DeviceStateActive) throw new InvalidOperationException("녹음 장치가 꺼져 있거나 빠져 있어요");
            var iid = CoreAudioGuids.IidAudioClient;
            Com.Check(device.Activate(ref iid, CoreAudio.ClsCtxAll, IntPtr.Zero, out var clientObj), "IAudioClient");
            client = (IAudioClient)clientObj;

            var format = WaveFormatEx.Pcm(SampleRate, Channels, 16);
            var flags = CoreAudio.StreamFlagsEventCallback | CoreAudio.StreamFlagsAutoConvertPcm | CoreAudio.StreamFlagsSrcDefaultQuality;
            Com.Check(client.Initialize(CoreAudio.ShareModeShared, flags, BufferDuration100ns, 0, ref format, IntPtr.Zero), "IAudioClient.Initialize");
            Com.Check(client.SetEventHandle(deviceEvent.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            var cid = CoreAudioGuids.IidAudioCaptureClient;
            Com.Check(client.GetService(ref cid, out var captureObj), "IAudioCaptureClient");
            capture = (IAudioCaptureClient)captureObj;
            Com.Check(client.Start(), "IAudioClient.Start");
            _error = null;

            var waits = new WaitHandle[] { deviceEvent, _wake };
            while (!_stop)
            {
                WaitHandle.WaitAny(waits, 100);
                while (!_stop)
                {
                    var hr = capture.GetNextPacketSize(out var packet);
                    if (hr == CoreAudio.DeviceInvalidated) throw new InvalidOperationException("녹음 장치가 빠졌어요");
                    Com.Check(hr, "GetNextPacketSize");
                    if (packet == 0) break;

                    hr = capture.GetBuffer(out var data, out var frames, out var bufferFlags, out _, out _);
                    if (hr == CoreAudio.DeviceInvalidated) throw new InvalidOperationException("녹음 장치가 빠졌어요");
                    Com.Check(hr, "GetBuffer");
                    var bytes = (int)frames * BytesPerFrame;
                    if ((bufferFlags & CoreAudio.BufferFlagsSilent) != 0)
                    {
                        if (_silence.Length < bytes) _silence = new byte[bytes];
                        fixed (byte* zero = _silence) _onData((IntPtr)zero, bytes);
                    }
                    else if (bytes > 0) _onData(data, bytes);
                    Interlocked.Add(ref _frames, frames);
                    Com.Check(capture.ReleaseBuffer(frames), "ReleaseBuffer");
                }
            }
            client.Stop();
        }
        finally
        {
            Com.Release(capture);
            Com.Release(client);
            Com.ReleaseShared(device);
            Com.ReleaseShared(enumerator);
        }
    }

    public void Dispose()
    {
        if (_stop) return;
        _stop = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(2000);
        _wake.Dispose();
    }
}
