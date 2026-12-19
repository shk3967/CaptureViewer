using System.Diagnostics;
using System.Runtime.InteropServices;
using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Interop;
using CaptureViewer.Core.Record;
using CaptureViewer.Core.Render;

namespace DeviceProbe;

/// <summary>
/// 녹화 시험 (12-14) — 앱의 Recorder 를 그대로 쓴다. 캡처보드는 두 앱이 같이 열 수 있어 앱을 켠 채로 돌려도 된다(FPS 는 먼저 연 앱 것).
/// 소리는 캡처보드 핀을 붙이지 않고 440Hz 시험 음을 넣는다(쓰고 있는 앱의 소리를 건드리지 않게 · AAC 경로만 시험).
/// 흐름: 2초 리플레이 쌓기 → 녹화 --seconds → 멈춤 → 리플레이 저장 → 두 파일을 소스 리더로 다시 읽어 장 수 · 길이 · 키 프레임을 확인.
/// </summary>
public static class RecordCommand
{
    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string url, IMFAttributes? attributes, out IMFSourceReader reader);

    public static void Run(Options o)
    {
        var codec = o.Codec == "hevc" ? RecordCodec.Hevc : RecordCodec.H264;
        var folder = o.Out ?? Path.Combine(Path.GetTempPath(), "CaptureViewerRecordTest");
        var options = new RecordOptions(codec, RecordQuality.High, o.RecordFps, ReplaySeconds: 10, Folder: folder, Height: o.RecordHeight);
        var notices = new List<string>();
        using var recorder = new Recorder(options);
        recorder.Notice += m => { lock (notices) notices.Add(m); Console.WriteLine($"  알림: {m}"); };

        var layout = YuvLayout.Nv12;
        int w = 0, h = 0;
        double signalFps = o.Fps;
        long frames = 0, work = 0;
        Screenshot.Frame? shot = null;
        var wantShot = 1;
        using var capture = DsCapture.Open(o.Device, o.Width, o.Height, o.Fps, o.Format, onVideo: (data, length) =>
        {
            var t = Stopwatch.GetTimestamp();
            recorder.OnVideo(data, length, w, h, layout, signalFps);
            if (Interlocked.Exchange(ref wantShot, 0) == 1) shot = Screenshot.Copy(data, length, w, h, layout);
            Interlocked.Add(ref work, Stopwatch.GetTimestamp() - t);
            Interlocked.Increment(ref frames);
        }, onAudio: null);
        (w, h, layout) = (capture.Format.Width, capture.Format.Height, capture.Layout);
        Console.WriteLine($"캡처 {capture.Format} · 녹화 {codec} · FPS {(o.RecordFps <= 0 ? "신호 그대로" : o.RecordFps)} · {options.Mbps(w, h, options.EffectiveFps(signalFps)):0} Mbps");

        var stop = false;
        var tone = new Thread(() =>
        {
            var buf = new short[480 * 2];
            long n = 0;
            var next = Stopwatch.GetTimestamp();
            while (!Volatile.Read(ref stop))
            {
                for (var i = 0; i < 480; i++, n++)
                    buf[2 * i] = buf[2 * i + 1] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * n / 48000.0));
                recorder.OnAudio(buf);
                next += Stopwatch.Frequency / 100;
                var wait = (next - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                if (wait > 0) Thread.Sleep((int)wait);
            }
        }) { IsBackground = true };

        capture.Start();
        tone.Start();
        Thread.Sleep(500);
        if (shot is not null)
        {
            var sw = Stopwatch.StartNew();
            var png = Path.Combine(folder, "스크린샷 시험.png");
            Screenshot.Save(Screenshot.Render(shot, new ColorOptions()), png);
            Console.WriteLine($"스크린샷 {shot.Width}x{shot.Height} {shot.Layout} → {new FileInfo(png).Length / 1e6:0.0} MB · {sw.ElapsedMilliseconds} ms");
        }
        Thread.Sleep(2500);
        Console.WriteLine($"인코더: {recorder.EncoderName ?? "(없음)"} {recorder.Error}");
        var path = recorder.StartRecording();
        Console.WriteLine($"녹화 시작 → {Path.GetFileName(path)}");
        for (var s = 0; s < o.Seconds; s += 5)
        {
            Thread.Sleep(TimeSpan.FromSeconds(Math.Min(5, o.Seconds - s)));
            using var me = Process.GetCurrentProcess();
            Console.WriteLine($"  {s + 5,3}초 · 링 {recorder.ReplayBytes / 1e6:0} MB ({recorder.ReplayAvailableSeconds:0}초) · 관리 힙 {GC.GetTotalMemory(false) / 1e6:0} MB · " +
                $"프로세스 {me.PrivateMemorySize64 / 1e6:0} MB · GC {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        }
        Console.WriteLine($"녹화 {recorder.Elapsed.TotalSeconds:0.0}초 · {recorder.RecordedBytes / 1e6:0.0} MB · 리플레이 버퍼 {recorder.ReplayAvailableSeconds:0.0}초 · {recorder.ReplayBytes / 1e6:0} MB");
        recorder.StopRecording();
        Console.WriteLine($"리플레이 저장 요청: {recorder.SaveReplay()}");
        for (var i = 0; i < 100 && notices.Count(n => n.StartsWith("녹화 저장") || n.StartsWith("리플레이 저장")) < 2; i++) Thread.Sleep(100);
        Volatile.Write(ref stop, true);
        capture.Stop();
        var f = Interlocked.Read(ref frames);
        Console.WriteLine($"캡처 {f}장 · 캡처 스레드에서 녹화가 쓴 시간 평균 {Interlocked.Read(ref work) * 1000.0 / Stopwatch.Frequency / Math.Max(1, f):0.000} ms");

        foreach (var file in Directory.GetFiles(folder, "*.mp4").OrderBy(File.GetCreationTime).TakeLast(2))
            Verify(file);
    }

    private static void Verify(string file)
    {
        Console.WriteLine($"\n{Path.GetFileName(file)} · {new FileInfo(file).Length / 1e6:0.0} MB");
        if (MFCreateSourceReaderFromURL(file, null, out var reader) != 0) { Console.WriteLine("  다시 읽지 못함"); return; }
        try
        {
            var counts = new Dictionary<uint, (int N, int Keys, long First, long Last)>();
            while (true)
            {
                var hr = reader.ReadSample(Mf.AllStreams, 0, out var stream, out var flags, out var ts, out var sample);
                if (hr != 0 || (flags & Mf.StreamFlagEndOfStream) != 0) { if (sample != IntPtr.Zero) Marshal.Release(sample); break; }
                if (sample == IntPtr.Zero) continue;
                var s = (IMFSample)Marshal.GetObjectForIUnknown(sample);
                var key = MfEnc.SampleCleanPoint;
                var isKey = s.GetUINT32(ref key, out var v) == 0 && v != 0;
                Marshal.ReleaseComObject(s);
                Marshal.Release(sample);
                counts.TryGetValue(stream, out var c);
                counts[stream] = (c.N + 1, c.Keys + (isKey ? 1 : 0), c.N == 0 ? ts : c.First, ts);
            }
            foreach (var (stream, c) in counts.OrderBy(k => k.Key))
            {
                var dur = (c.Last - c.First) / 1e7;
                Console.WriteLine($"  스트림 {stream}: {c.N}개 · 키 {c.Keys} · {c.First / 1e7:0.000} → {c.Last / 1e7:0.000}초 ({(dur > 0 ? (c.N - 1) / dur : 0):0.0}/초)");
            }
        }
        finally { Marshal.ReleaseComObject(reader); }
        Snapshot(file, Path.ChangeExtension(file, ".bmp"));
    }

    private static readonly Guid EnableVideoProcessing = new("FB394F3D-CCF1-42EE-BBB3-F9B845D5681D");
    private static readonly Guid VideoFormatRgb32 = new("00000016-0000-0010-8000-00AA00389B71");

    /// <summary>1초쯤의 한 장을 RGB32 로 풀어 BMP 로 (그림이 제대로 들어갔는지 눈으로).</summary>
    private static unsafe void Snapshot(string file, string bmp)
    {
        Com.Check(Mf.MFCreateAttributes(out var attrs, 1), "MFCreateAttributes");
        var key = EnableVideoProcessing;
        attrs.SetUINT32(ref key, 1);
        if (MFCreateSourceReaderFromURL(file, attrs, out var reader) != 0) return;
        try
        {
            var (type, t) = MfEnc.NewMediaType();
            MfEnc.Set(t, MfGuids.MtMajorType, MfGuids.MediaTypeVideo);
            MfEnc.Set(t, MfGuids.MtSubtype, VideoFormatRgb32);
            Com.Check(reader.SetCurrentMediaType(Mf.FirstVideoStream, IntPtr.Zero, type), "RGB32");
            Marshal.Release(type);
            Com.Check(reader.GetCurrentMediaType(Mf.FirstVideoStream, out var cur), "GetCurrentMediaType");
            var ca = MfEnc.Attributes(cur);
            var fs = MfGuids.MtFrameSize;
            ca.GetUINT64(ref fs, out var size);
            Marshal.Release(cur);
            int w = (int)(size >> 32), h = (int)(size & 0xFFFFFFFF);
            for (var i = 0; i < 400; i++)
            {
                var hr = reader.ReadSample(Mf.FirstVideoStream, 0, out _, out var flags, out var ts, out var sample);
                if (hr != 0 || (flags & Mf.StreamFlagEndOfStream) != 0) break;
                if (sample == IntPtr.Zero) continue;
                var s = (IMFSample)Marshal.GetObjectForIUnknown(sample);
                try
                {
                    if (ts < 10_000_000) continue;
                    s.ConvertToContiguousBuffer(out var buf);
                    buf.Lock(out var p, out _, out var len);
                    // 32비트 BMP (위에서 아래로 · 높이를 음수로)
                    using (var fs2 = File.Create(bmp))
                    using (var bw = new BinaryWriter(fs2))
                    {
                        var pixels = w * h * 4;
                        bw.Write((ushort)0x4D42); bw.Write(54 + pixels); bw.Write(0); bw.Write(54);
                        bw.Write(40); bw.Write(w); bw.Write(-h); bw.Write((ushort)1); bw.Write((ushort)32);
                        bw.Write(0); bw.Write(pixels); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
                        bw.Write(new ReadOnlySpan<byte>((void*)p, pixels));
                    }
                    buf.Unlock();
                    Marshal.ReleaseComObject(buf);
                    Console.WriteLine($"  스냅샷 {ts / 1e7:0.00}초 → {Path.GetFileName(bmp)} ({w}x{h})");
                    return;
                }
                finally
                {
                    Marshal.ReleaseComObject(s);
                    Marshal.Release(sample);
                }
            }
        }
        finally { Marshal.ReleaseComObject(reader); }
    }
}
