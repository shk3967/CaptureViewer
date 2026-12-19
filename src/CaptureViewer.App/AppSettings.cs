using System.Text.Json;
using System.Text.Json.Serialization;
using CaptureViewer.Core.Render;

namespace CaptureViewer.App;

/// <summary>
/// 창 배치 · 색 옵션. <c>%AppData%\CaptureViewer\settings.json</c> —
/// 실행 파일 옆이 아닌 이유: 빌드 폴더를 지우거나 옮겨도 남아야 하고, 모니터 배치는 PC 마다 다르다.
/// (처음엔 창 배치만 <c>window.json</c> 에 뒀다 — 없으면 그것을 읽는다)
/// </summary>
internal sealed class AppSettings
{
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Fullscreen { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ColorMatrix Matrix { get; set; } = ColorMatrix.Bt709;
    public bool FullRange { get; set; }

    /// <summary>소리 0 ~ 100 (%).</summary>
    public int Volume { get; set; } = 100;
    public bool Muted { get; set; }

    /// <summary>상태 패널 (Tab).</summary>
    public bool ShowStats { get; set; }

    /// <summary>프레임 생성 (G · 실험 · FRUC).</summary>
    public bool FrameGeneration { get; set; }

    /// <summary>캡처 장치 (DirectShow 이름 일부). 실행 인자 --device 가 있으면 그쪽.</summary>
    public string Device { get; set; } = "AVerMedia";

    /// <summary>캡처 해상도 · FPS. 실행 인자 --size · --fps 가 있으면 그쪽.</summary>
    public int CaptureWidth { get; set; } = 2560;
    public int CaptureHeight { get; set; } = 1440;
    public double CaptureFps { get; set; } = 120;

    /// <summary>입력 FPS 자동 맞추기 — 콘솔 신호가 요청보다 낮으면(60Hz) 그 FPS 로 다시 연다. CaptureFps 는 고른 값 그대로 둔다.</summary>
    public bool AutoFps { get; set; } = true;

    /// <summary>소리 출력 장치 ID (null = Windows 기본 장치).</summary>
    public string? AudioDeviceId { get; set; }

    /// <summary>소리 입력 녹음 장치 ID (null = 자동: 캡처보드 소리 핀 → 없으면 이름이 맞는 녹음 장치).</summary>
    public string? AudioInputId { get; set; }

    /// <summary>항상 위.</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>앞 장면과 똑같은 프레임은 그리지 않기 (LS 가 실제 장면 FPS 로 잡게). 실행 인자 --keep-duplicates 면 끈다.</summary>
    public bool SkipDuplicates { get; set; } = true;

    /// <summary>녹화 (12-14 · 설정 창 "녹화" 탭). 기본: H.264 · 높음 · 60 fps · 리플레이 1분 · 동영상\CaptureViewer.</summary>
    public CaptureViewer.Core.Record.RecordCodec RecordCodec { get; set; } = CaptureViewer.Core.Record.RecordCodec.H264;
    public CaptureViewer.Core.Record.RecordQuality RecordQuality { get; set; } = CaptureViewer.Core.Record.RecordQuality.High;
    public int RecordFps { get; set; } = 60;
    public int ReplaySeconds { get; set; } = 60;
    public string? RecordFolder { get; set; }
    public int RecordHeight { get; set; }          // 0 = 캡처 그대로 · 1080 · 720
    public int ReplayLimitGB { get; set; }         // 0 = 정리 안 함

    /// <summary>스크린샷을 파일로 저장하면서 클립보드에도 넣기 (12-20 · 클립보드에 있던 것은 그림으로 바뀐다).</summary>
    public bool ScreenshotToClipboard { get; set; } = true;

    /// <summary>바꿀 수 있는 전역 단축키 (12-14 · 사용자의 다른 툴과 같은 표기 · 빈 값 = 끔).</summary>
    public string HotkeyScreenshot { get; set; } = "F7";
    public string HotkeyReplay { get; set; } = "F8";
    public string HotkeyRecord { get; set; } = "F9";

    [JsonIgnore]
    public CaptureViewer.Core.Record.RecordOptions Record
    {
        get => new(RecordCodec, RecordQuality, RecordFps, ReplaySeconds, RecordFolder, RecordHeight, ReplayLimitGB);
        set => (RecordCodec, RecordQuality, RecordFps, ReplaySeconds, RecordFolder, RecordHeight, ReplayLimitGB) =
            (value.Codec, value.Quality, value.Fps, value.ReplaySeconds, value.Folder, value.Height, value.ReplayLimitGB);
    }

    [JsonIgnore]
    public bool HasPlacement => Width > 0 && Height > 0;

    [JsonIgnore]
    public ColorOptions Color
    {
        get => new(Matrix, FullRange);
        set => (Matrix, FullRange) = (value.Matrix, value.FullRange);
    }

    internal static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CaptureViewer");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static string LegacyPath => Path.Combine(Folder, "window.json");

    public static AppSettings Load()
    {
        foreach (var path in new[] { FilePath, LegacyPath })
        {
            try
            {
                if (File.Exists(path)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // 깨진 파일이면 다음 후보 · 기본값으로 연다 — 창을 못 여는 것보다 낫다
            }
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 저장 실패는 다음 실행에서 기본값으로 열릴 뿐이다
        }
    }
}
