namespace CaptureViewer.Core.Capture;

/// <summary>원하는 포맷 고르기 — 크기가 같고 FPS 가 맞는 것 중 서브타입 선호 순서대로. 없으면 가장 가까운 것.</summary>
public static class VideoFormatPicker
{
    // NV12 를 먼저: 4:2:0 이라 YUY2 보다 작고, 셰이더 변환이 단순하다
    private static readonly string[] Preference = ["NV12", "YUY2", "P010", "UYVY", "RGB32", "ARGB32", "RGB24", "MJPG"];

    public static VideoFormat? Pick(IEnumerable<VideoFormat> formats, int width, int height, double fps, string? fourCc = null) =>
        formats
            .Where(f => f.Width == width && f.Height == height)
            .Where(f => fourCc is null || f.SubtypeName == fourCc)
            .Where(f => FpsFits(f, fps))
            .OrderBy(f => Rank(f.SubtypeName))
            .ThenBy(f => Math.Abs(f.Fps - fps))
            .FirstOrDefault();

    /// <summary>
    /// 딱 맞는 포맷이 없을 때 (다른 캡처보드 · 예: GC570 은 1080p60 까지) 가장 가까운 것과 그때 요청할 FPS.
    /// 순서: 요청 크기 안에 드는 것 → 요청 FPS 를 넘지 않는 가장 높은 FPS → 큰 해상도 → 서브타입 선호.
    /// 게임 화면이라 FPS 를 해상도보다 앞에 둔다. 요청보다 큰 것만 있으면 가장 작은 것.
    /// </summary>
    public static (VideoFormat Format, double Fps)? PickNearest(IEnumerable<VideoFormat> formats, int width, int height, double fps,
        Func<VideoFormat, bool> usable)
    {
        var best = formats
            .Where(usable)
            .Select(f => (Format: f, Fps: ClampFps(f, fps)))
            .Select(c => (c.Format, c.Fps, Fits: c.Format.Width <= width && c.Format.Height <= height))
            .OrderByDescending(c => c.Fits)
            .ThenByDescending(c => c.Fps <= fps + 0.5 ? c.Fps : -c.Fps)
            .ThenByDescending(c => c.Fits ? c.Format.Width * c.Format.Height : -(c.Format.Width * c.Format.Height))
            .ThenBy(c => Rank(c.Format.SubtypeName))
            .Select(c => ((VideoFormat, double)?)(c.Format, c.Fps))
            .FirstOrDefault();
        return best;
    }

    /// <summary>이 포맷이 받을 수 있는 가장 높은 FPS.</summary>
    public static double MaxFps(VideoFormat f) => Math.Max(f.Fps, f.MaxFps ?? f.Fps);

    // 요청 FPS 를 포맷이 받을 수 있는 범위로 (범위가 없으면 그 포맷의 FPS)
    private static double ClampFps(VideoFormat f, double fps) =>
        f.MaxFps is { } max ? Math.Clamp(fps, Math.Min(f.Fps, max), Math.Max(f.Fps, max)) : f.Fps;

    // DirectShow 는 항목 하나가 FPS 범위(MaxFps 까지)를 갖기도 한다
    private static bool FpsFits(VideoFormat f, double fps) =>
        Math.Abs(f.Fps - fps) < 0.5 || (f.MaxFps is { } max && max + 0.5 >= fps && f.Fps <= fps + 0.5);

    private static int Rank(string name)
    {
        var i = Array.IndexOf(Preference, name);
        return i < 0 ? Preference.Length : i;
    }
}
