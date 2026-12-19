using CaptureViewer.Core.Audio;
using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Render;

namespace CaptureViewer.App;

internal static class Program
{
    /// <summary>
    /// 앱은 하나만 — 둘이 뜨면 먼저 연 쪽의 FPS 를 서로 나눠 받아(드라이버 규칙) 헷갈린다.
    /// 이미 떠 있으면 이번 것은 조용히 끝낸다.
    /// </summary>
    private const string SingleInstanceName = @"Local\CaptureViewer.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        using var single = new Mutex(initiallyOwned: true, SingleInstanceName, out var first);
        if (!first) return 0;

        var app = AppController.Create(AppSettings.Load(), LaunchOptions.Parse(args));
        if (app is null) return 1;
        app.Run();
        return 0;
    }
}

/// <summary>소리를 어디서 받는지 (상태 패널 · 제목 표시줄).</summary>
/// <param name="Name">받는 곳 (캡처보드 핀 · 녹음 장치 이름). 못 붙였으면 null</param>
/// <param name="Missing">못 붙인 이유</param>
/// <param name="InputError">녹음 장치를 못 연 이유 (다시 여는 중)</param>
/// <param name="FromRecorder">녹음 장치에서 받는다 (GC570 등)</param>
internal sealed record AudioSource(string? Name, string? Missing, string? InputError, bool FromRecorder);

/// <summary>상태 패널(Tab) 줄 · 제목 표시줄 문구.</summary>
internal static class StatusPanel
{
    /// <summary>상태 패널 줄. 1초마다 다시 만든다.</summary>
    public static List<OverlayRow> Rows(DsCapture capture, WasapiOutput audio, AudioSource source, VideoRenderer renderer,
        AppSettings settings, double requestedFps, (double In, double Out, double WorkMs, double Unique) rate, OverlayRow? recordRow = null, string? shortcuts = null)
    {
        var f = capture.Format;
        var lowFps = rate.In > 0 && rate.In < requestedFps * 0.9;
        var rows = new List<OverlayRow>
        {
            new("장치", capture.DeviceName),
            new("영상", $"{f.Width}x{f.Height} {f.SubtypeName}"),
            new("입력", lowFps ? $"{rate.In:0} fps{UniqueLabel(rate)} · 요청 {requestedFps:0} (콘솔 출력이 낮거나 다른 앱이 먼저 열었어요)" : $"{rate.In:0} fps{UniqueLabel(rate)}",
                lowFps ? OverlayTone.Warn : OverlayTone.Normal),
            new("표시", $"{rate.Out:0} fps · 처리 {rate.WorkMs:0.00} ms"),
            new("색", renderer.Color.Label),
            FrameGenRow(renderer.FrameGenStatus),
        };

        if (source.Name is null) rows.Add(new("소리", $"없음 ({source.Missing ?? "핀 없음"})", OverlayTone.Bad));
        else if (source.InputError is { } inErr) rows.Add(new("소리", $"입력 실패 ({source.Name} · {inErr})", OverlayTone.Bad));
        else if (audio.Error is { } err) rows.Add(new("소리", $"출력 실패 ({err})", OverlayTone.Bad));
        else
        {
            var from = source.FromRecorder ? $" · {source.Name}" : "";
            rows.Add(new("소리", audio.Muted ? $"음소거{from}" : $"{settings.Volume}% · 지연 {audio.LatencyMs} ms{from}",
                audio.Muted ? OverlayTone.Warn : OverlayTone.Normal));
            var glitches = audio.Underruns + audio.Drops;
            rows.Add(new("끊김 · 버림", $"{audio.Underruns} · {audio.Drops}", glitches > 0 ? OverlayTone.Bad : OverlayTone.Good));
        }
        if (recordRow is not null) rows.Add(recordRow);
        rows.Add(new("단축키", shortcuts ?? "S 설정 · Tab 상태 · F11 전체 화면 · 1 2 3 창 크기 · M 음소거 · 우클릭 메뉴"));
        return rows;
    }

    private static OverlayRow FrameGenRow(FrameGenInfo fg)
    {
        if (!fg.Wanted) return new("프레임 생성", "끔");
        if (fg.Error is { } err) return new("프레임 생성", $"사용 불가 ({err})", OverlayTone.Bad);
        if (!fg.Active) return new("프레임 생성", "준비 중", OverlayTone.Warn);
        var rep = fg.Repeated > 0 ? $" · 반복 {fg.Repeated}" : "";
        var skip = fg.Skipped > 0 ? $" · 건너뜀 {fg.Skipped}" : "";
        var drop = fg.Dropped > 0 ? $" · 버림 {fg.Dropped}" : "";
        return new("프레임 생성",
            $"FRUC {fg.Multiplier}배 · 실제 {fg.BaseFps:0} → {fg.BaseFps * fg.Multiplier:0} fps · 보간 {fg.AverageMs:0.0} ms · " +
            $"원본 지연 {fg.DelayMs:0} ms · 늦음 {fg.LateMs:0.0} ms{rep}{skip}{drop}", OverlayTone.Good);
    }

    public static string AudioLabel(AudioSource source, WasapiOutput audio, AppSettings settings)
    {
        if (source.Name is null) return $"소리 없음 ({source.Missing ?? "핀 없음"})";
        if (source.InputError is { } inErr) return $"소리 입력 실패 ({inErr})";
        if (audio.Error is { } err) return $"소리 출력 실패 ({err})";
        var state = audio.Muted ? "음소거" : $"{settings.Volume}%";
        var glitches = audio.Underruns + audio.Drops > 0 ? $" · 끊김 {audio.Underruns} · 버림 {audio.Drops}" : "";
        return $"소리 {state} · {audio.LatencyMs}ms{glitches}";
    }

    /// <summary>겹친 장면이 있으면 " (실제 60)" 처럼 — 60fps 게임은 120 신호에 같은 장면이 두 번씩 온다.</summary>
    public static string UniqueLabel((double In, double Out, double WorkMs, double Unique) rate) =>
        rate.In > 0 && rate.Unique < rate.In * 0.95 ? $" (실제 {rate.Unique:0})" : "";
}

/// <summary>실행 인자. 장치 · 크기 · FPS 는 주면 저장된 설정보다 앞선다(이번 실행만).</summary>
/// <param name="SkipDuplicates">겹친 장면 거르기 (--keep-duplicates 로 끈다 · 시험용)</param>
/// <param name="PauseTest">8초마다 3초씩 그리지 않기 (--pause-test · 시험용)</param>
/// <param name="Format">영상 포맷을 하나로 (--format YUY2 · 시험용 — 다른 캡처보드처럼 NV12 없이 그려 보기)</param>
internal sealed record LaunchOptions(string? Device, int? Width, int? Height, double? Fps, bool SkipDuplicates = true, bool PauseTest = false,
    string? Format = null)
{
    public static LaunchOptions Parse(string[] args)
    {
        var o = new LaunchOptions(null, null, null, null);
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i].ToLowerInvariant())
            {
                case "--device": o = o with { Device = Next() }; break;
                case "--fps": o = o with { Fps = double.Parse(Next()) }; break;
                case "--size":
                    var p = Next().ToLowerInvariant().Split('x');
                    o = o with { Width = int.Parse(p[0]), Height = int.Parse(p[1]) };
                    break;
                case "--keep-duplicates": o = o with { SkipDuplicates = false }; break;
                case "--pause-test": o = o with { PauseTest = true }; break;
                case "--format": o = o with { Format = Next().ToUpperInvariant() }; break;
            }
        }
        return o;
    }
}
