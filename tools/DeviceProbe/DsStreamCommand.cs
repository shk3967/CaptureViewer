using System.Runtime.InteropServices;
using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Interop;

namespace DeviceProbe;

/// <summary>
/// DirectShow 그래프로 영상 + 오디오를 받아 본다:
/// 캡처 필터 ─(영상 핀)→ SampleGrabber → NullRenderer, ─(오디오 핀)→ SampleGrabber → NullRenderer.
/// 기준 시계를 떼어 내(SetSyncSource(null)) 렌더러가 기다리지 않게 한다 — 도착 간격만 보려는 것이다.
/// </summary>
public static class DsStreamCommand
{
    public static void Run(Options o)
    {
        var device = FindDevice(o.Device);
        Console.WriteLine($"DS 장치: {device.Name}");

        var graph = (IGraphBuilder)Create(DsGuids.FilterGraph);
        var toRelease = new List<object> { graph };
        try
        {
            var capture = DirectShowDevices.BindFilter(device.DisplayName);
            toRelease.Add(capture);
            Com.Check(graph.AddFilter(capture, "Capture"), "AddFilter(Capture)");

            IPin? videoPin = null, audioPin = null;
            var video = new List<VideoFormat>();
            var audio = new List<AudioFormat>();
            foreach (var pin in DirectShowDevices.GetPins(capture))
            {
                toRelease.Add(pin);
                var (name, dir) = DirectShowDevices.GetPinInfo(pin);
                if (dir != PinDirection.Output || pin is not IAMStreamConfig cfg) continue;
                var v = new List<VideoFormat>();
                var a = new List<AudioFormat>();
                DirectShowDevices.ReadCaps(cfg, v, a);
                var category = DirectShowDevices.GetPinCategory(pin);
                // 영상은 캡처 핀을 우선 (미리보기 핀이 따로 있을 수 있다)
                if (v.Count > 0 && (videoPin is null || category == DsGuids.PinCategoryCapture))
                {
                    videoPin = pin;
                    video = v;
                    Console.WriteLine($"영상 핀: \"{name}\" ({DirectShowDevices.CategoryName(category)})");
                }
                if (a.Count > 0 && audioPin is null && (o.AudioPin is null || name.Equals(o.AudioPin, StringComparison.OrdinalIgnoreCase)))
                {
                    audioPin = pin;
                    audio = a;
                    Console.WriteLine($"오디오 핀: \"{name}\" ({a[0]})");
                }
            }
            if (videoPin is null) throw new InvalidOperationException("영상 출력 핀이 없어요");

            var pick = FormatPicker.Pick(video, o) ?? throw new InvalidOperationException($"{o.Target} 포맷이 없어요");
            SetFormat((IAMStreamConfig)videoPin, pick.Index, o.Fps);
            Console.WriteLine($"포맷: [{pick.Index}] {pick} → {o.Fps:0.##} fps 로 설정");

            var videoStats = new FrameStats();
            var buffered = o.VideoBytes || o.SnapPath is not null;
            var videoCb = new GrabberCallback(videoStats, buffered, snapAt: o.SnapPath is null ? -1 : 60);
            Attach(graph, videoPin, "Video", videoCb, buffered, toRelease, out var videoGrabber);

            FrameStats? audioStats = null;
            ISampleGrabber? audioGrabber = null;
            if (audioPin is not null && !o.NoAudio)
            {
                audioStats = new FrameStats();
                Attach(graph, audioPin, "Audio", new GrabberCallback(audioStats, buffered: true), buffered: true, toRelease, out audioGrabber);
            }
            else if (audioPin is null)
            {
                Console.WriteLine("오디오 출력 핀이 없어요");
            }

            Console.WriteLine($"연결된 영상 타입: {ConnectedVideo(videoGrabber)}");
            var audioFormat = audioGrabber is null ? null : ConnectedAudio(audioGrabber);
            if (audioFormat is not null) Console.WriteLine($"연결된 오디오 타입: {audioFormat}");

            if (graph is IMediaFilter mf) Com.Check(mf.SetSyncSource(IntPtr.Zero), "SetSyncSource(null)");
            var control = (IMediaControl)graph;
            var hr = control.Run();
            Com.Check(hr, "Run");
            Thread.Sleep(TimeSpan.FromSeconds(o.Seconds));
            control.Stop();

            Console.WriteLine("── 영상 ──");
            Console.WriteLine(videoStats.Report(o.Fps));
            if (o.SnapPath is not null)
            {
                if (videoCb.Snapshot is { } snap && pick.SubtypeName == "NV12")
                {
                    // 줄 간격은 폭과 같다고 본다 (GC573 1440p · 1080p 에서 맞음)
                    Nv12Bitmap.Save(snap, pick.Width, pick.Height, pick.Width, pick.Width * pick.Height, o.SnapPath);
                    Console.WriteLine($"스냅샷 저장: {o.SnapPath}");
                }
                else Console.WriteLine("스냅샷을 못 찍었어요 (NV12 만 지원 · 프레임이 60개 넘게 와야 해요)");
            }
            if (o.VideoBytes && videoStats.Count > 0)
                Console.WriteLine($"프레임 평균 {videoStats.Bytes / videoStats.Count:N0} 바이트 (NV12 기준 1440p = 5,529,600 · 1080p = 3,110,400)");
            if (audioStats is not null)
            {
                Console.WriteLine("── 오디오 ──");
                Console.WriteLine($"버퍼 {audioStats.Count}개 · {audioStats.Bytes:N0} 바이트");
                if (audioFormat is { } af && af.SampleRate > 0)
                {
                    var bytesPerSec = af.SampleRate * af.Channels * af.BitsPerSample / 8.0;
                    Console.WriteLine($"받은 소리 길이 {audioStats.Bytes / bytesPerSec:0.00} 초 (측정 {o.Seconds:0.##} 초)");
                }
                var sizes = audioStats.Count > 0 ? audioStats.Bytes / audioStats.Count : 0;
                Console.WriteLine($"버퍼 평균 {sizes:N0} 바이트");
                Console.WriteLine(audioStats.Report(0));
            }
        }
        finally
        {
            toRelease.Reverse();
            foreach (var x in toRelease) Com.Release(x);
        }
    }

    private static DirectShowDevices.Device FindDevice(string name)
    {
        foreach (var cat in new[] { DsGuids.VideoInputDeviceCategory, DsGuids.KsCategoryCapture })
        {
            var d = DirectShowDevices.Enumerate(cat).FirstOrDefault(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (d is not null) return d;
        }
        throw new InvalidOperationException($"DS 장치에 \"{name}\" 가 없어요");
    }

    private static object Create(Guid clsid) =>
        Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, throwOnError: true)!)!;

    private static void SetFormat(IAMStreamConfig config, int capsIndex, double fps)
    {
        Com.Check(config.GetNumberOfCapabilities(out _, out var size), "GetNumberOfCapabilities");
        var caps = Marshal.AllocCoTaskMem(Math.Max(size, 128));
        try
        {
            Com.Check(config.GetStreamCaps(capsIndex, out var pmt, caps), "GetStreamCaps");
            try
            {
                DirectShowDevices.SetAvgTimePerFrame(DsMediaType.Read(pmt), fps);
                Com.Check(config.SetFormat(pmt), "SetFormat");
            }
            finally { DsMediaType.Free(pmt); }
        }
        finally { Marshal.FreeCoTaskMem(caps); }
    }

    private static void Attach(IGraphBuilder graph, IPin source, string name, GrabberCallback callback, bool buffered,
        List<object> toRelease, out ISampleGrabber grabber)
    {
        var grabberFilter = (IBaseFilter)Create(DsGuids.SampleGrabber);
        var nullRenderer = (IBaseFilter)Create(DsGuids.NullRenderer);
        toRelease.Add(grabberFilter);
        toRelease.Add(nullRenderer);
        Com.Check(graph.AddFilter(grabberFilter, $"{name}Grabber"), $"AddFilter({name}Grabber)");
        Com.Check(graph.AddFilter(nullRenderer, $"{name}Null"), $"AddFilter({name}Null)");

        grabber = (ISampleGrabber)grabberFilter;
        Com.Check(grabber.SetBufferSamples(false), "SetBufferSamples");
        Com.Check(grabber.SetCallback(callback, buffered ? 1 : 0), "SetCallback");

        var gPins = DirectShowDevices.GetPins(grabberFilter);
        var nPins = DirectShowDevices.GetPins(nullRenderer);
        toRelease.AddRange(gPins);
        toRelease.AddRange(nPins);
        var gIn = gPins.First(p => DirectShowDevices.GetPinInfo(p).Direction == PinDirection.Input);
        var gOut = gPins.First(p => DirectShowDevices.GetPinInfo(p).Direction == PinDirection.Output);
        Com.Check(graph.ConnectDirect(source, gIn, IntPtr.Zero), $"ConnectDirect({name} → Grabber)");
        Com.Check(graph.ConnectDirect(gOut, nPins[0], IntPtr.Zero), $"ConnectDirect({name}Grabber → Null)");
    }

    private static string ConnectedVideo(ISampleGrabber grabber)
    {
        var pmt = Marshal.AllocCoTaskMem(Marshal.SizeOf<AMMediaType>());
        try
        {
            if (grabber.GetConnectedMediaType(pmt) != Com.S_OK) return "?";
            try
            {
                var mt = DsMediaType.Read(pmt);
                return DirectShowDevices.TryReadVideo(mt, 0, out var f) ? f.ToString() : MediaSubtype.Name(mt.SubType);
            }
            finally { DsMediaType.Free(pmt, freeStruct: false); }
        }
        finally { Marshal.FreeCoTaskMem(pmt); }
    }

    private static AudioFormat? ConnectedAudio(ISampleGrabber grabber)
    {
        var pmt = Marshal.AllocCoTaskMem(Marshal.SizeOf<AMMediaType>());
        try
        {
            if (grabber.GetConnectedMediaType(pmt) != Com.S_OK) return null;
            try { return DirectShowDevices.TryReadAudio(DsMediaType.Read(pmt), 0, out var f) ? f : null; }
            finally { DsMediaType.Free(pmt, freeStruct: false); }
        }
        finally { Marshal.FreeCoTaskMem(pmt); }
    }

    /// <summary>
    /// SampleGrabber 콜백. 영상은 SampleCB(복사 없음), 오디오 · 크기 측정 · 스냅샷은 BufferCB.
    /// snapAt 번째 프레임은 복사해 둔다 (시작 직후 프레임은 검게 올 수 있어 조금 뒤 것을 쓴다).
    /// </summary>
    [ComVisible(true)]
    private sealed class GrabberCallback(FrameStats stats, bool buffered, int snapAt = -1) : ISampleGrabberCB
    {
        public byte[]? Snapshot { get; private set; }

        public int SampleCB(double sampleTime, IntPtr sample)
        {
            if (!buffered) stats.Add(sampleTime);
            return 0;
        }

        public int BufferCB(double sampleTime, IntPtr buffer, int length)
        {
            if (!buffered) return 0;
            if (snapAt >= 0 && Snapshot is null && stats.Count >= snapAt)
            {
                var copy = new byte[length];
                Marshal.Copy(buffer, copy, 0, length);
                Snapshot = copy;
            }
            stats.Add(sampleTime, length);
            return 0;
        }
    }

}
