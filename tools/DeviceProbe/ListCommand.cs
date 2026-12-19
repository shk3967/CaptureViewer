using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Interop;

namespace DeviceProbe;

/// <summary>장치 · 핀 · 포맷 목록. 포맷은 (서브타입, 크기) 로 묶어 FPS 만 나열한다.</summary>
public static class ListCommand
{
    public static void Run(Options o)
    {
        DirectShowCategory("DirectShow · 영상 입력 장치", DsGuids.VideoInputDeviceCategory);
        // 이름만 — 오디오 칩 드라이버 중에 GetStreamCaps 에서 접근 위반으로 죽는 것이 있다 (Realtek USB Audio · 11-27).
        // 캡처보드는 위 영상 입력 범주에서 핀까지 본다.
        DirectShowCategory("DirectShow · WDM 캡처 장치 (KSCATEGORY_CAPTURE)", DsGuids.KsCategoryCapture, describe: false);
        DirectShowCategory("DirectShow · 크로스바", DsGuids.KsCategoryCrossbar, describe: false);
        DirectShowCategory("DirectShow · 오디오 입력 장치", DsGuids.AudioInputDeviceCategory, describe: false);
        MediaFoundation();
    }

    private static void DirectShowCategory(string title, Guid category, bool describe = true)
    {
        Console.WriteLine($"══ {title} ══");
        var devices = DirectShowDevices.Enumerate(category);
        if (devices.Count == 0) Console.WriteLine("  (없음)");
        for (var i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            Console.WriteLine($"[{i}] {d.Name}");
            Console.WriteLine($"    {d.DisplayName}");
            if (!describe) continue;
            try
            {
                var filter = DirectShowDevices.BindFilter(d.DisplayName);
                try
                {
                    foreach (var pin in DirectShowDevices.Describe(filter)) PrintPin(pin);
                }
                finally { Com.Release(filter); }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    필터를 못 열었어요: {ex.Message}");
            }
        }
        Console.WriteLine();
    }

    private static void PrintPin(DirectShowDevices.Pin pin)
    {
        var dir = pin.Direction == PinDirection.Output ? "출력" : "입력";
        var cat = pin.Category is null ? "" : $" · {pin.Category}";
        var note = pin.Note is null ? "" : $" · {pin.Note}";
        Console.WriteLine($"    핀 \"{pin.Name}\" ({dir}{cat}){note}");
        PrintVideo(pin.Video, "      ");
        foreach (var a in pin.Audio.DistinctBy(a => a.ToString())) Console.WriteLine($"      {a}");
    }

    public static void PrintVideo(IReadOnlyList<VideoFormat> formats, string indent)
    {
        foreach (var g in formats.GroupBy(f => (f.SubtypeName, f.Width, f.Height))
                                 .OrderBy(g => g.Key.SubtypeName).ThenByDescending(g => g.Key.Width * g.Key.Height))
        {
            var fps = g.Select(f => f.MaxFps is { } m && Math.Abs(m - f.Fps) > 0.01 ? $"{f.Fps:0.##}~{m:0.##}" : $"{f.Fps:0.##}")
                       .Distinct();
            Console.WriteLine($"{indent}{g.Key.SubtypeName,-6} {g.Key.Width}x{g.Key.Height}  @ {string.Join(", ", fps)}");
        }
    }

    private static void MediaFoundation()
    {
        Console.WriteLine("══ Media Foundation · 영상 캡처 장치 ══");
        MediaFoundationDevices.Startup();
        try
        {
            var devices = MediaFoundationDevices.Enumerate();
            if (devices.Count == 0) Console.WriteLine("  (없음)");
            foreach (var d in devices)
            {
                Console.WriteLine($"[{d.Index}] {d.Name}");
                Console.WriteLine($"    {d.SymbolicLink}");
                try
                {
                    using var session = MfCaptureSession.Open(d.Index);
                    PrintVideo(session.NativeVideoFormats(), "      ");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"    못 열었어요: {ex.Message}");
                }
            }
        }
        finally { MediaFoundationDevices.Shutdown(); }
        Console.WriteLine();
    }
}
