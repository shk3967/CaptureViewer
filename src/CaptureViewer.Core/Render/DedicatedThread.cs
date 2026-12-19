using System.Collections.Concurrent;

namespace CaptureViewer.Core.Render;

/// <summary>
/// 맡긴 일을 늘 같은 스레드 하나에서 돌린다.
/// FRUC 는 안에서 CUDA 를 쓰고 CUDA 컨텍스트는 만든 스레드에 붙는다 — 만들기 · 처리 · 없애기를 한 스레드에서 해야 하고,
/// 한 스레드에 FRUC 를 둘 만들면 앞의 것이 Generic 으로 실패했다(11-28). 그래서 FRUC 하나에 이 스레드 하나.
/// </summary>
public sealed class DedicatedThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _thread;

    public DedicatedThread(string name)
    {
        _thread = new Thread(() =>
        {
            foreach (var a in _work.GetConsumingEnumerable()) a();
        })
        { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public Task<T> Run<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try { tcs.SetResult(f()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        _work.CompleteAdding();
        if (Thread.CurrentThread != _thread) _thread.Join(2000);
        _work.Dispose();
    }
}
