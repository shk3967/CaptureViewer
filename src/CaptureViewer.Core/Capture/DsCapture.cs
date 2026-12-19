using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;
using CaptureViewer.Core.Render;

namespace CaptureViewer.Core.Capture;

/// <summary>
/// DirectShow 그래프 하나로 영상 + 소리를 받는다:
/// 캡처 필터 ─(영상 핀)→ SampleGrabber → NullRenderer, ─(Audio 핀)→ SampleGrabber → NullRenderer.
///
/// 버퍼는 SampleGrabber 의 SampleCB 로 받아 <b>복사 없이</b> 드라이버 버퍼 포인터를 그대로 넘긴다 —
/// 받는 쪽이 그 자리에서 GPU 로 올리거나 링 버퍼로 옮긴다. 콜백은 DirectShow 스트리밍 스레드(핀마다 따로)에서 불린다.
/// 기준 시계는 떼어 낸다(SetSyncSource(null)) — 렌더러가 타임스탬프까지 기다리면 그만큼 늦어진다.
///
/// 소리는 붙이지 못해도 영상은 그대로 연다 (<see cref="AudioError"/> 에 이유).
/// </summary>
public sealed class DsCapture : IDisposable
{
    /// <param name="data">버퍼 (콜백 안에서만 유효)</param>
    /// <param name="length">바이트 수</param>
    public delegate void BufferCallback(IntPtr data, int length);

    /// <summary>GC573 의 HDMI 원본 소리 핀. 없으면 소리 포맷이 있는 첫 핀.</summary>
    public const string PreferredAudioPin = "Audio";

    private readonly List<object> _com;
    private readonly IMediaControl _control;
    private readonly List<Callback> _callbacks;   // 네이티브 쪽이 쥐고 있지만 GC 기준으로도 붙잡아 둔다
    private bool _running;

    public string DeviceName { get; }

    /// <summary>실제로 연결된 영상 포맷 (요청과 다를 수 있다 — 특히 FPS 는 먼저 연 앱을 따른다).</summary>
    public VideoFormat Format { get; }

    /// <summary>연결된 소리 포맷 (소리를 안 붙였거나 실패하면 null).</summary>
    public AudioFormat? Audio { get; }

    public string? AudioPinName { get; }
    public string? AudioError { get; }

    /// <summary>프레임 버퍼의 배치 (<see cref="Format"/> 의 서브타입).</summary>
    public YuvLayout Layout { get; }

    /// <summary>실제로 요청한 FPS (딱 맞는 포맷이 없으면 요청과 다르다).</summary>
    public double RequestedFps { get; }

    /// <summary>연결된 해상도에서 장치가 받을 수 있는 가장 높은 FPS.</summary>
    public double MaxFps { get; }

    /// <summary>요청한 해상도 · FPS 가 없어 가장 가까운 포맷으로 열었다.</summary>
    public bool FellBack { get; }

    private DsCapture(string deviceName, VideoFormat format, YuvLayout layout, double requestedFps, double maxFps, bool fellBack,
        AudioFormat? audio, string? audioPin, string? audioError, IMediaControl control, List<Callback> callbacks, List<object> com)
    {
        DeviceName = deviceName;
        Format = format;
        Layout = layout;
        RequestedFps = requestedFps;
        MaxFps = maxFps;
        FellBack = fellBack;
        Audio = audio;
        AudioPinName = audioPin;
        AudioError = audioError;
        _control = control;
        _callbacks = callbacks;
        _com = com;
    }

    /// <param name="onAudio">null 이면 소리 핀을 붙이지 않는다.</param>
    public static DsCapture Open(string deviceNamePart, int width, int height, double fps, string? fourCc,
        BufferCallback onVideo, BufferCallback? onAudio)
    {
        var com = new List<object>();
        var callbacks = new List<Callback>();
        try
        {
            var device = DsGraph.FindDevice(deviceNamePart, orFirst: true);
            var graph = (IGraphBuilder)DsGraph.Create(DsGuids.FilterGraph);
            com.Add(graph);
            var capture = DirectShowDevices.BindFilter(device.DisplayName);
            com.Add(capture);
            Com.Check(graph.AddFilter(capture, "Capture"), "AddFilter(Capture)");

            // 출력 핀을 영상 · 소리로 나눈다
            IPin? videoPin = null;
            List<VideoFormat> videoFormats = [];
            var audioPins = new List<(IPin Pin, string Name, List<AudioFormat> Formats)>();
            foreach (var pin in DirectShowDevices.GetPins(capture))
            {
                com.Add(pin);
                var (name, dir) = DirectShowDevices.GetPinInfo(pin);
                if (dir != PinDirection.Output || pin is not IAMStreamConfig cfg) continue;
                var v = new List<VideoFormat>();
                var a = new List<AudioFormat>();
                DirectShowDevices.ReadCaps(cfg, v, a);
                if (v.Count > 0 && videoPin is null) { videoPin = pin; videoFormats = v; }
                else if (a.Count > 0) audioPins.Add((pin, name, a));
            }
            if (videoPin is null) throw new InvalidOperationException("영상 출력 핀이 없어요");

            // 그릴 수 있는 서브타입만. 딱 맞는 게 없으면(다른 캡처보드) 가장 가까운 것으로 연다 — 무엇으로 열었는지는 Format 이 알려 준다
            bool Usable(VideoFormat f) => (fourCc is null || f.SubtypeName == fourCc) && YuvLayouts.TryParse(f.SubtypeName, out _);
            var usable = videoFormats.Where(Usable).ToList();
            var exact = YuvLayouts.Supported.Where(s => fourCc is null || s == fourCc)
                .Select(s => VideoFormatPicker.Pick(usable, width, height, fps, s)).FirstOrDefault(f => f is not null);
            var (pick, pickFps) = exact is not null ? (exact, fps)
                : VideoFormatPicker.PickNearest(usable, width, height, fps, _ => true)
                  ?? throw new NotSupportedException(NoFormatMessage(videoFormats, fourCc));
            DsGraph.SetVideoFormat((IAMStreamConfig)videoPin, pick.Index, pickFps);

            var videoGrabber = AttachGrabber(graph, videoPin, "Video", onVideo, com, callbacks);
            var connected = DsGraph.ReadConnected(videoGrabber, mt => DirectShowDevices.TryReadVideo(mt, pick.Index, out var f) ? f : null) ?? pick;
            if (!YuvLayouts.TryParse(connected.SubtypeName, out var layout))
                throw new NotSupportedException($"{connected.SubtypeName} 로 연결됐는데 그릴 수 없어요");
            var sameSize = usable.Where(f => f.Width == connected.Width && f.Height == connected.Height).ToList();
            var maxFps = sameSize.Count > 0 ? sameSize.Max(VideoFormatPicker.MaxFps) : pickFps;

            AudioFormat? audio = null;
            string? audioPinName = null, audioError = null;
            if (onAudio is not null)
            {
                try
                {
                    (audio, audioPinName) = AttachAudio(graph, audioPins, onAudio, com, callbacks);
                }
                catch (Exception ex)
                {
                    audioError = ex.Message;   // 소리 없이도 화면은 띄운다
                }
            }

            if (graph is IMediaFilter mf) Com.Check(mf.SetSyncSource(IntPtr.Zero), "SetSyncSource(null)");
            return new DsCapture(device.Name, connected, layout, pickFps, maxFps, exact is null, audio, audioPinName, audioError,
                (IMediaControl)graph, callbacks, com);
        }
        catch
        {
            ReleaseAll(com);
            throw;
        }
    }

    /// <summary>
    /// 소리 핀을 붙인다. 포맷은 <b>PCM 48kHz · 2ch · 16bit 로 직접 지정</b>한다 — 지정하지 않으면 핀의 현재 포맷을 따라
    /// 같은 핀이 2ch 로도 8ch 로도 붙었다(11-27). 지정이 안 되면(다른 앱이 먼저 잡은 경우 등) 붙은 포맷 그대로 받는다.
    /// </summary>
    private static (AudioFormat Format, string PinName) AttachAudio(IGraphBuilder graph,
        List<(IPin Pin, string Name, List<AudioFormat> Formats)> pins, BufferCallback onAudio, List<object> com, List<Callback> callbacks)
    {
        if (pins.Count == 0) throw new InvalidOperationException("소리 출력 핀이 없어요");
        var chosen = pins.FirstOrDefault(p => p.Name.Equals(PreferredAudioPin, StringComparison.OrdinalIgnoreCase));
        if (chosen.Pin is null) chosen = pins[0];

        var want = chosen.Formats.FirstOrDefault(f => f.FormatTag == 1 && f.SampleRate == 48000 && f.Channels == 2 && f.BitsPerSample == 16);
        if (want is not null)
        {
            try { DsGraph.SetCapsFormat((IAMStreamConfig)chosen.Pin, want.Index); }
            catch (COMException) { /* 붙은 포맷 그대로 받는다 */ }
        }

        var grabber = AttachGrabber(graph, chosen.Pin, "Audio", onAudio, com, callbacks);
        var connected = DsGraph.ReadConnected(grabber, mt => DirectShowDevices.TryReadAudio(mt, 0, out var f) ? f : null)
            ?? throw new InvalidOperationException("소리 포맷을 읽지 못했어요");
        if (connected.SampleRate != 48000) throw new NotSupportedException($"48kHz 가 아니에요 ({connected.SampleRate} Hz)");
        return (connected, chosen.Name);
    }

    private static ISampleGrabber AttachGrabber(IGraphBuilder graph, IPin source, string name, BufferCallback onBuffer,
        List<object> com, List<Callback> callbacks)
    {
        var grabberFilter = (IBaseFilter)DsGraph.Create(DsGuids.SampleGrabber);
        var nullRenderer = (IBaseFilter)DsGraph.Create(DsGuids.NullRenderer);
        com.Add(grabberFilter);
        com.Add(nullRenderer);
        Com.Check(graph.AddFilter(grabberFilter, $"{name}Grabber"), $"AddFilter({name}Grabber)");
        Com.Check(graph.AddFilter(nullRenderer, $"{name}Null"), $"AddFilter({name}Null)");

        var callback = new Callback(onBuffer);
        callbacks.Add(callback);
        var grabber = (ISampleGrabber)grabberFilter;
        Com.Check(grabber.SetBufferSamples(false), "SetBufferSamples");
        Com.Check(grabber.SetCallback(callback, 0), "SetCallback");

        var gIn = DsGraph.FindPin(grabberFilter, PinDirection.Input, com);
        var gOut = DsGraph.FindPin(grabberFilter, PinDirection.Output, com);
        var nIn = DsGraph.FindPin(nullRenderer, PinDirection.Input, com);
        Com.Check(graph.ConnectDirect(source, gIn, IntPtr.Zero), $"ConnectDirect({name} → Grabber)");
        Com.Check(graph.ConnectDirect(gOut, nIn, IntPtr.Zero), $"ConnectDirect({name}Grabber → Null)");
        return grabber;
    }

    public void Start()
    {
        if (_running) return;
        Com.Check(_control.Run(), "Run");
        _running = true;
    }

    public void Stop()
    {
        if (!_running) return;
        _control.Stop();   // 스트리밍 스레드가 끝날 때까지 기다린다 — 이 뒤로는 콜백이 오지 않는다
        _running = false;
    }

    public void Dispose()
    {
        Stop();
        ReleaseAll(_com);
        GC.KeepAlive(_callbacks);
    }

    /// <summary>영상 입력 장치 이름 (DirectShow 영상 입력 범주 · 설정 창 목록).</summary>
    public static List<string> ListDevices() =>
        DirectShowDevices.Enumerate(DsGuids.VideoInputDeviceCategory).Select(d => d.Name).ToList();

    /// <summary>
    /// 장치가 내주는 영상 포맷 중 그릴 수 있는 것(NV12 · YUY2 · UYVY · 설정 창 목록).
    /// 이미 열려 있어도 필터를 하나 더 만들어 읽기만 한다 — 두 앱이 같이 열 수 있는 장치라 괜찮다.
    /// </summary>
    public static List<VideoFormat> ListVideoFormats(string deviceNamePart)
    {
        var com = new List<object>();
        try
        {
            var device = DsGraph.FindDevice(deviceNamePart, orFirst: true);
            var filter = DirectShowDevices.BindFilter(device.DisplayName);
            com.Add(filter);
            foreach (var pin in DirectShowDevices.GetPins(filter))
            {
                com.Add(pin);
                if (DirectShowDevices.GetPinInfo(pin).Direction != PinDirection.Output || pin is not IAMStreamConfig cfg) continue;
                var v = new List<VideoFormat>();
                DirectShowDevices.ReadCaps(cfg, v, []);
                if (v.Count > 0) return v.Where(f => YuvLayouts.TryParse(f.SubtypeName, out _)).ToList();
            }
            return [];
        }
        finally
        {
            ReleaseAll(com);
        }
    }

    /// <summary>
    /// 그릴 수 있는 포맷이 없을 때 — 장치가 내주는 포맷을 서브타입마다 가장 큰 해상도 · FPS 로 줄여 보인다
    /// (다른 캡처보드를 쓰는 사람이 화면 사진만 보내도 원인을 알 수 있게).
    /// </summary>
    private static string NoFormatMessage(List<VideoFormat> formats, string? fourCc)
    {
        if (formats.Count == 0) return "장치가 영상 포맷을 알려 주지 않아요";
        var summary = formats
            .GroupBy(f => f.SubtypeName)
            .Select(g =>
            {
                var top = g.OrderByDescending(f => f.Width * f.Height).ThenByDescending(VideoFormatPicker.MaxFps).First();
                return $"{g.Key} 최대 {top.Width}x{top.Height} @ {VideoFormatPicker.MaxFps(top):0.##} ({g.Count()}가지)";
            });
        var drawable = string.Join(" · ", YuvLayouts.Supported);
        var head = fourCc is null ? $"그릴 수 있는 포맷({drawable})이 없어요."
            : YuvLayouts.TryParse(fourCc, out _) ? $"{fourCc} 포맷이 없어요."
            : $"{fourCc} 는 그릴 수 없어요({drawable} 만).";
        return $"{head} 이 장치가 내주는 포맷: {string.Join(", ", summary)}";
    }

    private static void ReleaseAll(List<object> com)
    {
        for (var i = com.Count - 1; i >= 0; i--) Com.Release(com[i]);
        com.Clear();
    }

    [ComVisible(true)]
    private sealed class Callback(BufferCallback onBuffer) : ISampleGrabberCB
    {
        public int SampleCB(double sampleTime, IntPtr sample)
        {
            var data = MediaSample.GetPointer(sample);
            var length = MediaSample.GetActualDataLength(sample);
            if (data != IntPtr.Zero && length > 0)
            {
                try { onBuffer(data, length); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"버퍼 처리 실패: {ex}"); }
            }
            return 0;
        }

        public int BufferCB(double sampleTime, IntPtr buffer, int length) => 0;
    }
}
