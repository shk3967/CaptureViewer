using System.Runtime.InteropServices;

namespace CaptureViewer.Core.Record;

/// <summary>
/// 녹화 폴더 — 파일 이름 · 종류별 합계 · 리플레이 정리 (12-14).
/// 정리는 "리플레이 *.mp4" 만, 합계가 한도를 넘으면 오래된 것부터 <b>휴지통으로</b>(되살릴 수 있게).
/// 직접 녹화한 파일 · 스크린샷은 사용자가 남기려고 만든 것이라 건드리지 않는다.
/// </summary>
public static class RecordFolder
{
    public const string RecordPrefix = "녹화", ReplayPrefix = "리플레이", ShotPrefix = "스크린샷";

    public sealed record Summary(int Records, long RecordBytes, int Replays, long ReplayBytes, int Shots, long ShotBytes);

    /// <summary>새 파일 경로 (같은 초에 둘이면 (2) 를 붙인다).</summary>
    public static string NewPath(string folder, string kind, string extension)
    {
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");
        var path = Path.Combine(folder, $"{kind} {stamp}{extension}");
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{kind} {stamp} ({n}){extension}");
        return path;
    }

    public static Summary Summarize(string folder)
    {
        if (!Directory.Exists(folder)) return new(0, 0, 0, 0, 0, 0);
        (int N, long B) Sum(string pattern)
        {
            var files = new DirectoryInfo(folder).GetFiles(pattern);
            return (files.Length, files.Sum(f => f.Length));
        }
        var r = Sum($"{RecordPrefix} *.mp4");
        var p = Sum($"{ReplayPrefix} *.mp4");
        var s = Sum($"{ShotPrefix} *.png");
        return new(r.N, r.B, p.N, p.B, s.N, s.B);
    }

    /// <summary>리플레이 합계가 한도를 넘으면 오래된 것부터 휴지통으로. keep 은 지우지 않는다(방금 저장한 것). 지운 개수.</summary>
    public static int CleanupReplays(string folder, long limitBytes, string? keep)
    {
        if (limitBytes <= 0 || !Directory.Exists(folder)) return 0;
        var files = new DirectoryInfo(folder).GetFiles($"{ReplayPrefix} *.mp4").OrderBy(f => f.LastWriteTimeUtc).ToList();
        var total = files.Sum(f => f.Length);
        var removed = 0;
        foreach (var f in files)
        {
            if (total <= limitBytes) break;
            if (keep is not null && string.Equals(f.FullName, Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) continue;
            if (!Recycle(f.FullName)) continue;
            total -= f.Length;
            removed++;
        }
        return removed;
    }

    // 휴지통으로 — SHFileOperation 은 대화상자 · 확인 없이(FOF_SILENT · NOCONFIRMATION · NOERRORUI), 되살릴 수 있게(ALLOWUNDO)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOp
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        public int Aborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShFileOp op);

    private static bool Recycle(string path)
    {
        const uint FoDelete = 3;
        const ushort AllowUndo = 0x40, NoConfirmation = 0x10, Silent = 0x4, NoErrorUi = 0x400;
        var op = new ShFileOp { Func = FoDelete, From = path + '\0' + '\0', Flags = AllowUndo | NoConfirmation | Silent | NoErrorUi };
        return SHFileOperation(ref op) == 0 && op.Aborted == 0 && !File.Exists(path);
    }
}
