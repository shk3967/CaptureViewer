namespace CaptureViewer.Core.Record;

public enum RecordCodec
{
    /// <summary>어디서나 재생된다 (기본)</summary>
    H264,
    /// <summary>같은 화질에 용량이 약 2/3 — 재생 환경을 조금 탄다(Windows 는 HEVC 확장이 있어야 재생)</summary>
    Hevc,
}

public enum RecordQuality { Normal, High, Best }

/// <summary>
/// 녹화 설정 (12-14 · 기본값은 Claude 가 정함 — 사용자 위임).
/// FPS 0 = 신호 그대로(최대 120). 리플레이 0 = 끔. 폴더 null · 빈 문자열 = 동영상\CaptureViewer.
/// 높이 0 = 캡처 그대로 · 1080 · 720 (비율대로 줄임 · 캡처보다 크게는 안 함). 리플레이 정리 0 = 끔 · 그 밖은 리플레이 파일 합계 한도(GB).
/// 정리는 "리플레이 *.mp4" 만 오래된 것부터 휴지통으로 — 직접 녹화한 것 · 스크린샷은 건드리지 않는다.
/// </summary>
public sealed record RecordOptions(
    RecordCodec Codec = RecordCodec.H264,
    RecordQuality Quality = RecordQuality.High,
    int Fps = 60,
    int ReplaySeconds = 60,
    string? Folder = null,
    int Height = 0,
    int ReplayLimitGB = 0)
{
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "CaptureViewer");

    public string FolderOrDefault => string.IsNullOrWhiteSpace(Folder) ? DefaultFolder : Folder;

    /// <summary>녹화 크기 — 높이를 고르면 비율대로 줄인다(짝수 · 캡처보다 크게는 안 함).</summary>
    public (int Width, int Height) OutputSize(int width, int height)
    {
        if (Height <= 0 || Height >= height) return (width, height);
        var w = (int)Math.Round(width * (double)Height / height / 2) * 2;
        return (w, Height / 2 * 2);
    }

    /// <summary>실제로 녹화할 FPS — 신호보다 높게는 안 한다.</summary>
    public double EffectiveFps(double signalFps)
    {
        var signal = signalFps > 1 ? signalFps : 60;
        return Fps <= 0 ? signal : Math.Min(Fps, signal);
    }

    /// <summary>
    /// 목표 비트레이트(Mbps). 픽셀 · 초당 장면 수에 비례 — H.264 기준 화소당 0.10 / 0.16 / 0.26 비트, HEVC 는 그 65%.
    /// 1440p60 H.264 "높음" ≈ 35 Mbps (게임 녹화에 흔히 쓰는 정도) · 1080p60 ≈ 20 Mbps.
    /// </summary>
    public double Mbps(int width, int height, double fps)
    {
        var bpp = Quality switch { RecordQuality.Normal => 0.10, RecordQuality.Best => 0.26, _ => 0.16 };
        if (Codec == RecordCodec.Hevc) bpp *= 0.65;
        return Math.Clamp(width * height * fps * bpp / 1e6, 4, 160);
    }
}

/// <summary>인코더가 낸 한 덩어리 (영상 한 장 · AAC 한 프레임). 시각은 100ns 단위 · 녹화기 기준 시각부터.</summary>
public sealed record EncodedPacket(bool Video, long Time, long Duration, bool Key, byte[] Data);
