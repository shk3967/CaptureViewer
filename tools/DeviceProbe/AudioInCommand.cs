using System.Diagnostics;
using CaptureViewer.Core.Audio;

namespace DeviceProbe;

/// <summary>
/// 녹음 장치(WASAPI) 확인 — 소리 핀이 없는 캡처보드(GC570 등)용 경로를 이 PC 에서 시험한다.
/// 목록 · 영상 장치 이름(--device)으로 캡처보드 녹음 장치 찾기 · 고른 장치(--audio-pin 이름 일부 · 없으면 찾은 것)에서 받은 속도 · 닫는 데 걸린 시간.
/// </summary>
public static class AudioInCommand
{
    public static void Run(Options o)
    {
        var inputs = AudioDevices.ListInputs();
        Console.WriteLine($"녹음 장치 {inputs.Count}개");
        foreach (var i in inputs) Console.WriteLine($"  {i.Name}");
        var found = AudioDevices.FindCaptureCardInput(o.Device);
        Console.WriteLine($"\"{o.Device}\" 로 찾은 캡처보드 녹음 장치: {found?.Name ?? "없음"}");

        var pick = o.AudioPin is { } part ? inputs.FirstOrDefault(i => i.Name.Contains(part, StringComparison.OrdinalIgnoreCase)) : found;
        if (pick is null) { Console.WriteLine("받을 장치 없음 (--audio-pin 으로 이름 일부를 주면 그 장치로)"); return; }

        long bytes = 0, calls = 0;
        using var capture = new WasapiCapture(pick.Id, pick.Name, (_, n) => { Interlocked.Add(ref bytes, n); Interlocked.Increment(ref calls); });
        var sw = Stopwatch.StartNew();
        capture.Start();
        Thread.Sleep(TimeSpan.FromSeconds(o.Seconds));
        var elapsed = sw.Elapsed.TotalSeconds;
        var frames = Interlocked.Read(ref bytes) / 4;
        Console.WriteLine($"{pick.Name}: {frames / elapsed:0} 프레임/초 (48000 이 정상) · 묶음 {calls} · 오류 {capture.Error ?? "없음"}");
        sw.Restart();
        capture.Dispose();
        Console.WriteLine($"닫기 {sw.ElapsedMilliseconds} ms");
    }
}
