using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using CaptureViewer.App.Settings;

namespace CaptureViewer.App;

/// <summary>
/// 설정 창을 <b>전용 STA 스레드</b>에서 띄운다 — 영상 창은 WPF 가 아닌 Win32 메시지 루프라, 같은 스레드에 WPF 창을 두면
/// 키보드 처리(Tab 이동 · 단축키)가 WPF 디스패처를 거치지 않아 어긋난다. 스레드는 처음 열 때 만들고 닫아도 남겨 다시 쓴다.
/// 영상 창을 주인(owner)으로 둬 영상 창 위에 뜨고 함께 최소화된다.
/// </summary>
internal sealed class SettingsWindowHost
{
    private readonly AppController _app;
    private readonly IntPtr _owner;
    private Dispatcher? _dispatcher;
    private SettingsWindow? _window;

    public SettingsWindowHost(AppController app, IntPtr owner)
    {
        _app = app;
        _owner = owner;
    }

    /// <summary>열기 (이미 열려 있으면 앞으로).</summary>
    public void Show()
    {
        if (_dispatcher is null)
        {
            using var ready = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                _dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            { IsBackground = true, Name = "설정 창" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
        }
        _dispatcher!.BeginInvoke(() =>
        {
            if (_window is null)
            {
                _window = new SettingsWindow(_app) { WindowStartupLocation = WindowStartupLocation.CenterOwner };
                new WindowInteropHelper(_window).Owner = _owner;
                _window.Closed += (_, _) => _window = null;
                _window.Show();
            }
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
        });
    }

    /// <summary>앱을 닫을 때 — 창을 닫고 스레드를 끝낸다.</summary>
    public void Close()
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null) return;
        dispatcher.Invoke(() => _window?.Close());
        dispatcher.InvokeShutdown();
    }
}
