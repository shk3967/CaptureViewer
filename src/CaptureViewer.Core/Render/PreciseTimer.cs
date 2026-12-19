using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CaptureViewer.Core.Render;

/// <summary>
/// 정해진 시각까지 기다린다 (0.1ms 안팎). 프레임 생성의 반 간격(120fps 원본이면 4.17ms) 출력에 쓴다.
/// 고해상도 대기 타이머로 거의 다 기다리고 마지막 0.3ms 는 바쁘게 돈다 — Thread.Sleep 은 1ms 단위로 튄다.
/// </summary>
public sealed class PreciseTimer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x2;
    private const uint TimerAllAccess = 0x1F0003;
    private static readonly long SpinTicks = Stopwatch.Frequency * 3 / 10_000;   // 0.3ms

    private readonly IntPtr _timer;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint ms);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public PreciseTimer()
    {
        _timer = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
    }

    /// <summary>Stopwatch 시각 <paramref name="dueTicks"/> 까지 기다린다 (이미 지났으면 바로).</summary>
    public void WaitUntil(long dueTicks)
    {
        var left = dueTicks - Stopwatch.GetTimestamp();
        if (left <= 0) return;
        if (_timer != IntPtr.Zero && left > SpinTicks)
        {
            var relative100ns = -(long)((left - SpinTicks) * 10_000_000.0 / Stopwatch.Frequency);   // 음수 = 지금부터
            if (SetWaitableTimer(_timer, ref relative100ns, 0, IntPtr.Zero, IntPtr.Zero, false))
                WaitForSingleObject(_timer, 1000);
        }
        while (Stopwatch.GetTimestamp() < dueTicks) Thread.SpinWait(20);
    }

    public void Dispose()
    {
        if (_timer != IntPtr.Zero) CloseHandle(_timer);
    }
}
