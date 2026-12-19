using System.Runtime.InteropServices;

namespace CaptureViewer.Core.Interop;

/// <summary>COM 호출 공통 도우미.</summary>
public static class Com
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;

    /// <summary>실패 HRESULT 면 무엇을 하다 실패했는지 붙여서 던진다.</summary>
    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} 실패 (0x{hr:X8})", hr);
    }

    /// <summary>RCW 를 바로 놓는다. GC 를 기다리면 장치를 쥔 채로 남아 다음 열기가 실패할 수 있다.</summary>
    public static void Release(object? o)
    {
        if (o is not null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o);
    }

    /// <summary>
    /// 한 번 받은 만큼만 놓는다 — 여러 곳이 같은 COM 객체를 받는 경우(MMDeviceEnumerator 는 프로세스에 하나라 RCW 도 하나를 나눠 쓴다).
    /// <see cref="Release(object?)"/>(Final)로 놓으면 다른 스레드가 쥔 같은 RCW 까지 끊겨, 앱을 닫을 때
    /// 소리 출력의 장치 알림 해제가 InvalidComObjectException 으로 죽었다(11-29 · 녹음 장치 스레드가 먼저 끝난 뒤).
    /// </summary>
    public static void ReleaseShared(object? o)
    {
        if (o is not null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
    }

    public static void Release(IntPtr p)
    {
        if (p != IntPtr.Zero) Marshal.Release(p);
    }

    /// <summary>CoTaskMem 로 받은 유니코드 문자열을 읽고 해제한다.</summary>
    public static string? TakeString(IntPtr p)
    {
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }
}
