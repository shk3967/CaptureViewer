using System.Runtime.InteropServices;
using static CaptureViewer.App.Native;

namespace CaptureViewer.App;

/// <summary>
/// 테두리 없는 영상 창 (Win32).
///
/// <b>WS_OVERLAPPEDWINDOW 를 그대로 두고 비클라이언트 영역만 없앤다</b>(WM_NCCALCSIZE → 0) — 스타일을 WS_POPUP 으로
/// 바꾸면 윈도우 11 의 둥근 모서리 · 그림자 · 스냅 · 최소화 애니메이션이 사라진다.
/// 창 어디를 잡아도 옮겨지고(HTCAPTION), 가장자리는 크기 조절, 크기를 바꿀 때 영상 비율을 지킨다.
///
/// 전체 화면은 "테두리 없는 창으로 모니터를 덮기"다 (DXGI 배타적 전체 화면이 아님) — Lossless Scaling 이
/// 창으로 잡을 수 있어야 하고, 테어링 허용 스왑체인이면 DWM 을 건너뛰는 출력이 되어 지연도 같다.
/// 전환: 더블클릭 · Alt+Enter · F11 · 최대화(Win+↑), 나가기: Esc 도 된다.
///
/// <b>제목 표시줄은 두지 않는다</b> (11-27 · 사용자 — 정보는 OSD 에 다 있고 영상만 꽉 찬 쪽이 깔끔하다).
/// 대신 마우스가 오른쪽 위 모서리 근처로 오면 [최소화] [닫기] 버튼을 영상 위에 그린다(<see cref="CaptionChanged"/> → 렌더러).
/// 마우스 위치는 30ms 타이머로 본다 — 창 안쪽 대부분이 HTCAPTION(끌어서 이동)이라 WM_MOUSEMOVE 가 오지 않는다.
/// 버튼 위만 HTCLIENT 로 돌려 클릭을 받는다. 버튼은 모서리에서 안쪽에 둬 오른쪽 위 크기 조절은 그대로 된다.
/// </summary>
internal sealed class VideoWindow
{
    private const string ClassName = "CaptureViewer.VideoWindow";
    private static readonly IntPtr StatsTimer = 1;
    private static readonly IntPtr HoverTimer = 2;

    private bool _captionVisible;
    private CaptureViewer.Core.Render.CaptionButton _hover, _pressed;

    /// <summary>창 버튼 상태가 바뀌었다 (null = 숨김).</summary>
    public event Action<CaptureViewer.Core.Render.CaptionButtons?>? CaptionChanged;

    private readonly WndProc _proc;   // 네이티브가 부르는 동안 GC 되지 않게 붙잡아 둔다
    private readonly AppSettings _settings;
    private RECT _restoreRect;
    private double _aspect = 16.0 / 9.0;

    public IntPtr Hwnd { get; }
    public bool IsFullscreen { get; private set; }

    /// <summary>창 크기(픽셀)가 바뀌었다.</summary>
    public event Action<int, int>? Resized;

    /// <summary>다시 그려야 한다 (WM_PAINT).</summary>
    public event Action? PaintRequested;

    /// <summary>제목 표시줄 문구. 인자 true = 1초 타이머(통계를 새로 잰다), false = 설정이 바뀌어 문구만 다시.</summary>
    public Func<bool, string>? TitleProvider { get; set; }

    public void RefreshTitle()
    {
        if (TitleProvider is not null) SetWindowText(Hwnd, TitleProvider(false));
    }

    /// <summary>창이 닫히기 직전 (캡처 · 렌더러 정리).</summary>
    public event Action? Closing;

    /// <summary>창이 쓰지 않는 키 — (가상 키 코드, 꾹 눌러 반복된 입력인가).</summary>
    public event Action<int, bool>? KeyPressed;

    /// <summary>우클릭 (화면 좌표). 창 대부분이 HTCAPTION 이라 기본으로는 시스템 메뉴가 뜬다 — 우리 메뉴로 바꾼다.</summary>
    public event Action<int, int>? ContextMenuRequested;

    /// <summary>전역 단축키가 눌렸다 (RegisterHotKey 의 id · 다른 앱이 앞에 있어도).</summary>
    public event Action<int>? HotkeyPressed;

    // 다른 스레드(설정 창)가 UI 스레드에 맡기는 일
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _invokes = new();

    /// <summary>UI 스레드에서 돌린다 (설정 창 · 다른 스레드에서 부른다).</summary>
    public void Post(Action action)
    {
        _invokes.Enqueue(action);
        PostMessage(Hwnd, WM_APP_INVOKE, IntPtr.Zero, IntPtr.Zero);
    }

    private bool _alwaysOnTop;

    /// <summary>항상 위.</summary>
    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set
        {
            _alwaysOnTop = value;
            SetWindowPos(Hwnd, value ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void ShowContextMenuAtCursor()
    {
        GetCursorPos(out var c);
        ContextMenuRequested?.Invoke(c.X, c.Y);
    }

    public void Minimize() => ShowWindow(Hwnd, SW_MINIMIZE);

    public void Close() => DestroyWindow(Hwnd);

    public VideoWindow(AppSettings settings)
    {
        _settings = settings;
        _proc = Proc;
        UseDarkMenus();   // 우클릭 메뉴를 영상 · 설정 창과 같은 어두운 색으로

        var instance = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            Size = Marshal.SizeOf<WNDCLASSEX>(),
            Style = CS_DBLCLKS,
            WndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            Instance = instance,
            Cursor = LoadCursor(IntPtr.Zero, IDC_ARROW),
            ClassName = ClassName,
            // 작업 표시줄 · Alt+Tab 아이콘 (app.ico · 없으면 기본 아이콘)
            Icon = LoadImage(instance, (IntPtr)AppIconResource, IMAGE_ICON, GetSystemMetrics(SM_CXICON), GetSystemMetrics(SM_CYICON), 0),
            IconSmall = LoadImage(instance, (IntPtr)AppIconResource, IMAGE_ICON, GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON), 0),
        };
        if (RegisterClassEx(ref wc) == 0) throw new InvalidOperationException($"RegisterClassEx 실패 ({Marshal.GetLastWin32Error()})");

        var rect = InitialRect(settings);
        Hwnd = CreateWindowEx(WS_EX_APPWINDOW, ClassName, "CaptureViewer", WS_OVERLAPPEDWINDOW,
            rect.Left, rect.Top, rect.Width, rect.Height, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (Hwnd == IntPtr.Zero) throw new InvalidOperationException($"CreateWindowEx 실패 ({Marshal.GetLastWin32Error()})");

        // 만들 때 오는 WM_NCCALCSIZE 는 wParam = FALSE 라 기본 테두리가 잡힌다 — 프레임을 다시 계산시켜 없앤다
        SetWindowPos(Hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);

        _restoreRect = rect;
        SetCorners(round: true);
        var border = 0x00423B3A;   // COLORREF 0x00BBGGRR = #3A3B42 (옅은 테두리)
        DwmSetWindowAttribute(Hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        SetTimer(Hwnd, StatsTimer, 1000, IntPtr.Zero);
        SetTimer(Hwnd, HoverTimer, 30, IntPtr.Zero);
    }

    // ── 오른쪽 위 창 버튼 ──

    /// <summary>버튼 자리 (클라이언트 픽셀): [최소화] [닫기].</summary>
    private (System.Drawing.RectangleF Minimize, System.Drawing.RectangleF Close) CaptionRects()
    {
        GetClientRect(Hwnd, out var rc);
        var s = DpiScale;
        float w = 40 * s, h = 32 * s, gap = 6 * s, margin = 12 * s;
        var close = new System.Drawing.RectangleF(rc.Right - margin - w, margin, w, h);
        var minimize = new System.Drawing.RectangleF(close.X - gap - w, margin, w, h);
        return (minimize, close);
    }

    private CaptureViewer.Core.Render.CaptionButton ButtonAt(POINT client)
    {
        if (!_captionVisible) return CaptureViewer.Core.Render.CaptionButton.None;
        var (minimize, close) = CaptionRects();
        if (close.Contains(client.X, client.Y)) return CaptureViewer.Core.Render.CaptionButton.Close;
        if (minimize.Contains(client.X, client.Y)) return CaptureViewer.Core.Render.CaptionButton.Minimize;
        return CaptureViewer.Core.Render.CaptionButton.None;
    }

    /// <summary>마우스가 오른쪽 위 근처(약 220 x 120)에 있으면 버튼을 보인다. 누르는 중이면 계속 보인다.</summary>
    private void UpdateCaption()
    {
        GetCursorPos(out var pt);
        ScreenToClient(Hwnd, ref pt);
        GetClientRect(Hwnd, out var rc);
        var s = DpiScale;
        var inside = !IsIconic(Hwnd) && pt.X >= 0 && pt.Y >= 0 && pt.X < rc.Right && pt.Y < rc.Bottom;
        var near = inside && pt.X >= rc.Right - 220 * s && pt.Y <= 120 * s;

        var visible = near || _pressed != CaptureViewer.Core.Render.CaptionButton.None;
        var wasVisible = _captionVisible;
        _captionVisible = visible;
        var hover = ButtonAt(pt);
        if (visible == wasVisible && hover == _hover) return;
        _hover = hover;
        PublishCaption();
    }

    private void PublishCaption()
    {
        if (!_captionVisible) { CaptionChanged?.Invoke(null); return; }
        var (minimize, close) = CaptionRects();
        CaptionChanged?.Invoke(new CaptureViewer.Core.Render.CaptionButtons(minimize, close, _hover, _pressed));
    }

    private void PressCaption(IntPtr lParam)
    {
        _pressed = ButtonAt(new POINT { X = LoWord(lParam), Y = HiWord(lParam) });
        SetCapture(Hwnd);
        PublishCaption();
    }

    private void ReleaseCaption(IntPtr lParam)
    {
        var pressed = _pressed;
        _pressed = CaptureViewer.Core.Render.CaptionButton.None;
        ReleaseCapture();
        var at = ButtonAt(new POINT { X = LoWord(lParam), Y = HiWord(lParam) });
        if (at == pressed)
        {
            if (pressed == CaptureViewer.Core.Render.CaptionButton.Close) { DestroyWindow(Hwnd); return; }
            if (pressed == CaptureViewer.Core.Render.CaptionButton.Minimize)
            {
                _captionVisible = false;   // 되살렸을 때 버튼이 남아 있지 않게
                _hover = CaptureViewer.Core.Render.CaptionButton.None;
                PublishCaption();
                ShowWindow(Hwnd, SW_MINIMIZE);
                return;
            }
        }
        PublishCaption();
    }

    /// <summary>저장된 자리가 지금 어느 모니터에도 없으면(모니터를 뺐다) 주 모니터 가운데 1280x720.</summary>
    private static RECT InitialRect(AppSettings s)
    {
        if (s.HasPlacement)
        {
            var r = new RECT { Left = s.Left, Top = s.Top, Right = s.Left + s.Width, Bottom = s.Top + s.Height };
            if (MonitorFromRect(ref r, MONITOR_DEFAULTTONULL) != IntPtr.Zero) return r;
        }
        var probe = new RECT { Left = 0, Top = 0, Right = 1, Bottom = 1 };
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorFromRect(ref probe, MONITOR_DEFAULTTONEAREST), ref info);
        const int w = 1280, h = 720;
        var left = info.Work.Left + (info.Work.Width - w) / 2;
        var top = info.Work.Top + (info.Work.Height - h) / 2;
        return new RECT { Left = left, Top = top, Right = left + w, Bottom = top + h };
    }

    public void Show()
    {
        ShowWindow(Hwnd, SW_SHOWNORMAL);
        if (_settings.Fullscreen) SetFullscreen(true);
    }

    /// <summary>영상 비율 (크기 조절 때 지킨다).</summary>
    public void SetAspect(int width, int height)
    {
        if (width > 0 && height > 0) _aspect = (double)width / height;
    }

    public (int Width, int Height) ClientSize
    {
        get
        {
            GetClientRect(Hwnd, out var r);
            return (r.Width, r.Height);
        }
    }

    /// <summary>이 창이 있는 모니터의 DPI / 96.</summary>
    public float DpiScale => GetDpiForWindow(Hwnd) / 96f;

    /// <summary>
    /// 창(= 영상 영역 · 테두리가 없어 창 크기가 곧 영상 크기)을 이 픽셀 크기로. 전체 화면이면 먼저 나온다.
    /// 가운데 자리는 그대로 두고, 모니터 작업 영역(작업 표시줄 뺀 곳) 밖으로 나가면 안쪽으로 민다.
    /// 작업 영역보다 크면 비율을 지켜 들어가는 가장 큰 크기로 줄이고 false.
    /// </summary>
    public bool ResizeTo(int width, int height)
    {
        if (IsFullscreen) SetFullscreen(false);
        GetWindowRect(Hwnd, out var cur);
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorFromWindow(Hwnd, MONITOR_DEFAULTTONEAREST), ref info);
        var work = info.Work;
        var fits = width <= work.Width && height <= work.Height;
        if (!fits)
        {
            var scale = Math.Min((double)work.Width / width, (double)work.Height / height);
            (width, height) = ((int)Math.Floor(width * scale), (int)Math.Floor(height * scale));
        }
        var left = Math.Clamp(cur.Left + cur.Width / 2 - width / 2, work.Left, work.Right - width);
        var top = Math.Clamp(cur.Top + cur.Height / 2 - height / 2, work.Top, work.Bottom - height);
        SetWindowPos(Hwnd, IntPtr.Zero, left, top, width, height, SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE);
        return fits;
    }

    public void ToggleFullscreen() => SetFullscreen(!IsFullscreen);

    public void SetFullscreen(bool on)
    {
        if (on == IsFullscreen) return;
        if (on)
        {
            GetWindowRect(Hwnd, out _restoreRect);
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(MonitorFromWindow(Hwnd, MONITOR_DEFAULTTONEAREST), ref info);
            IsFullscreen = true;
            SetWindowLongPtr(Hwnd, GWL_STYLE, unchecked((IntPtr)(WS_POPUP | WS_VISIBLE)));
            SetCorners(round: false);
            var m = info.Monitor;
            SetWindowPos(Hwnd, IntPtr.Zero, m.Left, m.Top, m.Width, m.Height, SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
        }
        else
        {
            IsFullscreen = false;
            SetWindowLongPtr(Hwnd, GWL_STYLE, unchecked((IntPtr)(WS_OVERLAPPEDWINDOW | WS_VISIBLE)));
            SetCorners(round: true);
            var r = _restoreRect;
            SetWindowPos(Hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
        }
    }

    private void SetCorners(bool round)
    {
        var pref = round ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(Hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
    }

    public static void RunMessageLoop()
    {
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCCALCSIZE:
                // 창 전체를 클라이언트로 (제목 표시줄 · 테두리 없음)
                if (wParam != IntPtr.Zero) return IntPtr.Zero;
                break;

            case WM_NCHITTEST:
                return HitTest(lParam);

            case WM_NCLBUTTONDBLCLK:
                if ((int)wParam == HTCAPTION) { ToggleFullscreen(); return IntPtr.Zero; }
                break;

            case WM_LBUTTONDOWN:
                if (ButtonAt(new POINT { X = LoWord(lParam), Y = HiWord(lParam) }) != CaptureViewer.Core.Render.CaptionButton.None)
                    PressCaption(lParam);
                return IntPtr.Zero;

            case WM_LBUTTONUP:
                if (_pressed != CaptureViewer.Core.Render.CaptionButton.None) ReleaseCaption(lParam);
                return IntPtr.Zero;

            case WM_LBUTTONDBLCLK:   // 전체 화면에서는 클라이언트로 온다 · 버튼을 빠르게 두 번 누른 것은 두 번째 누름으로
                if (ButtonAt(new POINT { X = LoWord(lParam), Y = HiWord(lParam) }) != CaptureViewer.Core.Render.CaptionButton.None)
                    PressCaption(lParam);
                else
                    ToggleFullscreen();
                return IntPtr.Zero;

            case WM_SYSCOMMAND:
                if (((int)wParam & 0xFFF0) == SC_MAXIMIZE) { SetFullscreen(true); return IntPtr.Zero; }
                break;

            case WM_SYSKEYDOWN:
                // Alt+Enter (lParam 29번 비트 = Alt). 반복 입력(30번 비트)은 무시
                if ((int)wParam == VK_RETURN && ((long)lParam & (1L << 29)) != 0)
                {
                    if (((long)lParam & (1L << 30)) == 0) ToggleFullscreen();
                    return IntPtr.Zero;
                }
                break;

            case WM_KEYDOWN:
                if ((int)wParam == VK_F11) { ToggleFullscreen(); return IntPtr.Zero; }
                if ((int)wParam == VK_ESCAPE && IsFullscreen) { SetFullscreen(false); return IntPtr.Zero; }
                KeyPressed?.Invoke((int)wParam, ((long)lParam & (1L << 30)) != 0);
                return IntPtr.Zero;

            case WM_SIZING:
                KeepAspect((int)wParam, lParam);
                return 1;

            case WM_SIZE:
                Resized?.Invoke(LoWord(lParam) & 0xFFFF, HiWord(lParam) & 0xFFFF);
                if (_captionVisible) PublishCaption();   // 버튼 자리는 오른쪽 끝 기준이라 크기와 같이 움직인다
                return IntPtr.Zero;

            case WM_ERASEBKGND:
                return 1;   // 배경은 D3D 가 그린다 (지우면 깜빡인다)

            case WM_PAINT:
                ValidateRect(hwnd, IntPtr.Zero);
                PaintRequested?.Invoke();
                return IntPtr.Zero;

            case WM_DPICHANGED:
                var suggested = Marshal.PtrToStructure<RECT>(lParam);
                SetWindowPos(hwnd, IntPtr.Zero, suggested.Left, suggested.Top, suggested.Width, suggested.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                return IntPtr.Zero;

            // 우클릭: 창 대부분이 HTCAPTION 이라 오른쪽 버튼은 비클라이언트(NC) 메시지로 오고, 그 기본 처리는 WM_CONTEXTMENU 를 보내지 않는다
            // (11-29 · 실제 우클릭으로 메뉴가 안 떴다 — WM_CONTEXTMENU 를 직접 보내 시험해서 놓쳤다). 그래서 버튼을 직접 받는다.
            // 가장자리(크기 조절)에서는 기본 처리에 맡긴다. 전체 화면 · 창 버튼 위는 클라이언트(WM_RBUTTONUP)로 온다.
            case WM_NCRBUTTONDOWN:
                if ((int)wParam == HTCAPTION) return IntPtr.Zero;
                break;

            case WM_NCRBUTTONUP:
                if ((int)wParam == HTCAPTION) { ShowContextMenuAtCursor(); return IntPtr.Zero; }
                break;

            case WM_RBUTTONUP:
                ShowContextMenuAtCursor();
                return IntPtr.Zero;

            case WM_CONTEXTMENU:
                {
                    int x = LoWord(lParam), y = HiWord(lParam);
                    if (x == -1 && y == -1) { GetCursorPos(out var c); (x, y) = (c.X, c.Y); }   // 키보드(메뉴 키 · Shift+F10)
                    ContextMenuRequested?.Invoke(x, y);
                    return IntPtr.Zero;
                }

            case WM_HOTKEY:
                HotkeyPressed?.Invoke((int)wParam);
                return IntPtr.Zero;

            case WM_APP_INVOKE:
                while (_invokes.TryDequeue(out var action)) action();
                return IntPtr.Zero;

            case WM_TIMER:
                if (wParam == StatsTimer && TitleProvider is not null) SetWindowText(hwnd, TitleProvider(true));
                else if (wParam == HoverTimer) UpdateCaption();
                return IntPtr.Zero;

            case WM_DESTROY:
                KillTimer(hwnd, StatsTimer);
                KillTimer(hwnd, HoverTimer);
                SavePlacement();
                Closing?.Invoke();
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>가장자리 = 크기 조절, 나머지 = 끌어서 옮기기. 전체 화면에서는 둘 다 막는다.</summary>
    private IntPtr HitTest(IntPtr lParam)
    {
        var pt = new POINT { X = LoWord(lParam), Y = HiWord(lParam) };
        ScreenToClient(Hwnd, ref pt);
        if (IsFullscreen || ButtonAt(pt) != CaptureViewer.Core.Render.CaptionButton.None) return HTCLIENT;   // 버튼은 클릭을 받아야 한다

        GetClientRect(Hwnd, out var rc);
        var edge = (int)Math.Round(8 * GetDpiForWindow(Hwnd) / 96.0);

        var left = pt.X < edge;
        var right = pt.X >= rc.Right - edge;
        var top = pt.Y < edge;
        var bottom = pt.Y >= rc.Bottom - edge;
        return (IntPtr)(top && left ? HTTOPLEFT
            : top && right ? HTTOPRIGHT
            : bottom && left ? HTBOTTOMLEFT
            : bottom && right ? HTBOTTOMRIGHT
            : left ? HTLEFT
            : right ? HTRIGHT
            : top ? HTTOP
            : bottom ? HTBOTTOM
            : HTCAPTION);
    }

    /// <summary>끄는 가장자리에 따라 반대쪽 변을 맞춰 영상 비율을 지킨다 (창 = 클라이언트라 그대로 계산).</summary>
    private void KeepAspect(int edge, IntPtr lParam)
    {
        var r = Marshal.PtrToStructure<RECT>(lParam);
        switch (edge)
        {
            case WMSZ_LEFT or WMSZ_RIGHT:
                r.Bottom = r.Top + (int)Math.Round(r.Width / _aspect);
                break;
            case WMSZ_TOP or WMSZ_BOTTOM:
                r.Right = r.Left + (int)Math.Round(r.Height * _aspect);
                break;
            case WMSZ_TOPLEFT or WMSZ_TOPRIGHT:
                r.Top = r.Bottom - (int)Math.Round(r.Width / _aspect);
                break;
            case WMSZ_BOTTOMLEFT or WMSZ_BOTTOMRIGHT:
                r.Bottom = r.Top + (int)Math.Round(r.Width / _aspect);
                break;
        }
        Marshal.StructureToPtr(r, lParam, false);
    }

    private void SavePlacement()
    {
        RECT r;
        if (IsFullscreen) r = _restoreRect;
        else GetWindowRect(Hwnd, out r);
        _settings.Left = r.Left;
        _settings.Top = r.Top;
        _settings.Width = r.Width;
        _settings.Height = r.Height;
        _settings.Fullscreen = IsFullscreen;
        _settings.Save();
    }
}
