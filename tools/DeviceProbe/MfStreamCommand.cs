using System.Diagnostics;
using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Interop;

namespace DeviceProbe;

/// <summary>Media Foundation 소스 리더로 영상만 받아 본다 (동기 ReadSample).</summary>
public static class MfStreamCommand
{
    public static void Run(Options o)
    {
        MediaFoundationDevices.Startup();
        try
        {
            var device = MediaFoundationDevices.Enumerate()
                .FirstOrDefault(d => d.Name.Contains(o.Device, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"MF 장치에 \"{o.Device}\" 가 없어요");
            Console.WriteLine($"MF 장치: [{device.Index}] {device.Name}");

            var sw = Stopwatch.StartNew();
            using var session = MfCaptureSession.Open(device.Index);
            Console.WriteLine($"열기 {sw.ElapsedMilliseconds} ms");

            var formats = session.NativeVideoFormats();
            var pick = FormatPicker.Pick(formats, o)
                ?? throw new InvalidOperationException($"{o.Target} 포맷이 없어요 (list 로 확인)");
            Console.WriteLine($"포맷: [{pick.Index}] {pick}");
            session.SelectNativeFormat(pick.Index);

            var stats = new FrameStats();
            var errors = 0;
            var ticks = 0;
            var deadline = Stopwatch.GetTimestamp() + (long)(o.Seconds * Stopwatch.Frequency);
            while (Stopwatch.GetTimestamp() < deadline)
            {
                var hr = session.Reader.ReadSample(Mf.FirstVideoStream, 0, out _, out var flags, out var ts, out var sample);
                if (hr < 0)
                {
                    Console.WriteLine($"ReadSample 실패 0x{hr:X8}");
                    errors++;
                    if (errors > 3) break;
                    continue;
                }
                if ((flags & Mf.StreamFlagStreamTick) != 0) ticks++;
                if ((flags & Mf.StreamFlagCurrentTypeChanged) != 0) Console.WriteLine("포맷이 바뀌었다는 표시가 왔어요");
                if ((flags & (Mf.StreamFlagError | Mf.StreamFlagEndOfStream)) != 0)
                {
                    Console.WriteLine($"스트림이 끝났어요 (flags 0x{flags:X})");
                    Com.Release(sample);
                    break;
                }
                if (sample != IntPtr.Zero)
                {
                    stats.Add(ts / 10_000_000.0);
                    Com.Release(sample);
                }
            }

            Console.WriteLine(stats.Report(pick.Fps));
            if (ticks > 0) Console.WriteLine($"스트림 틱(빈 구간) {ticks}회");
        }
        finally { MediaFoundationDevices.Shutdown(); }
    }
}
