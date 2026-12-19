using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CaptureViewer.Core.Audio;
using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Record;
using CaptureViewer.Core.Render;

namespace CaptureViewer.App.Settings;

/// <summary>
/// 설정 창 (WPF · 전용 스레드 — <see cref="SettingsWindowHost"/>). 값을 바꾸면 <see cref="AppController.Do"/> 로 영상 창의 UI 스레드에 넘겨
/// 바로 적용한다(입력 장치 · 해상도만 [적용] — 그래프를 다시 짜느라 화면이 잠깐 끊겨서).
/// 단축키 · 우클릭 메뉴로 바뀐 값도 <see cref="AppController.StateChanged"/> 로 따라온다.
/// 목록(장치 · 포맷 · 소리 출력)은 이 스레드에서 읽는다 — DirectShow · Core Audio 열거는 몇십 ms 걸린다.
/// </summary>
internal partial class SettingsWindow : Window
{
    /// <summary>해상도 · FPS 한 가지.</summary>
    private sealed record CaptureMode(int Width, int Height, double Fps)
    {
        public override string ToString() => $"{Width} × {Height} · {Fps:0.##} fps";
    }

    private sealed record AudioChoice(string? Id, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>콤보 상자 한 줄 (보이는 글자 · 값).</summary>
    private sealed record Choice<T>(T Value, string Name)
    {
        public override string ToString() => Name;
    }

    private static readonly List<Choice<RecordCodec>> Codecs =
        [new(RecordCodec.H264, "H.264 — 어디서나 재생돼요 (기본)"), new(RecordCodec.Hevc, "HEVC — 용량 약 2/3 · 재생 환경을 조금 타요")];
    private static readonly List<Choice<RecordQuality>> Qualities =
        [new(RecordQuality.Normal, "보통"), new(RecordQuality.High, "높음 (기본)"), new(RecordQuality.Best, "최고")];
    private static readonly List<Choice<int>> RecordFpsChoices =
        [new(60, "60 fps (기본)"), new(0, "신호 그대로 (최대 120)"), new(30, "30 fps")];
    private static readonly List<Choice<int>> ReplayChoices =
        [new(0, "끔"), new(30, "30초"), new(60, "1분 (기본)"), new(120, "2분"), new(300, "5분")];
    private static readonly List<Choice<int>> HeightChoices =
        [new(0, "캡처 그대로 (기본)"), new(1080, "1080p 로 줄이기"), new(720, "720p 로 줄이기")];
    private static readonly List<Choice<int>> LimitChoices =
        [new(0, "끔 (기본)"), new(10, "10GB 넘으면 정리"), new(20, "20GB 넘으면 정리"), new(50, "50GB 넘으면 정리"), new(100, "100GB 넘으면 정리")];

    /// <summary>키를 받는 중인 단축키 칸 (null = 아님).</summary>
    private HotkeyAction? _capturing;

    /// <summary>마지막으로 본 탭 (창을 닫았다 열어도 같은 탭 · 앱을 켜 있는 동안만).</summary>
    private static string _lastTab = "TabVideo";

    // 게임 입력에 쓰는 것만 — GC573 은 640x480 · 30fps 까지 40가지를 내줘 목록이 너무 길었다
    private static readonly double[] CommonFps = [240, 144, 120, 60];
    private const int MinModeWidth = 1280, MinModeHeight = 720;

    private readonly AppController _app;
    private bool _updating;
    private string? _modesFor;

    public SettingsWindow(AppController app)
    {
        _app = app;
        InitializeComponent();
        // 글꼴: 실행 파일 옆 Fonts\ 의 나눔바른고딕 (시스템에 설치하지 않는다 · OSD 와 같은 파일)
        Resources["UiFont"] = new FontFamily(new Uri(Path.Combine(AppContext.BaseDirectory, "Fonts") + Path.DirectorySeparatorChar), "./#NanumBarunGothic");
        SourceInitialized += (_, _) => RoundCorners();
        Loaded += (_, _) =>
        {
            ((RadioButton)FindName(_lastTab)).IsChecked = true;
            LoadLists();
            Refresh();
        };
        _app.StateChanged += OnStateChanged;
        Closed += (_, _) =>
        {
            _app.StateChanged -= OnStateChanged;
            if (_capturing is not null) _app.Do(a => a.SuspendHotkeys(false));
        };
        PreviewKeyDown += OnPreviewKeyDown;
        Deactivated += (_, _) => EndCapture(null);
    }

    private void OnStateChanged() => Dispatcher.BeginInvoke(Refresh);

    /// <summary>둥근 모서리 · 옅은 테두리 (DWM — 영상 창 · 사용자 툴과 같게).</summary>
    private void RoundCorners()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var round = Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        var border = 0x00423B3A;   // #3A3B42
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref border, sizeof(int));
    }

    // ══════════════════ 목록 ══════════════════

    private void LoadLists()
    {
        _updating = true;
        try
        {
            var state = _app.State;
            var devices = SafeList(DsCapture.ListDevices);
            CbDevice.ItemsSource = devices;
            CbDevice.SelectedItem = devices.FirstOrDefault(d => d.Contains(state.Device, StringComparison.OrdinalIgnoreCase));
            LoadModes(CbDevice.SelectedItem as string ?? state.Device);

            // "지금 나오는 곳" 줄은 뺐다(11-29 · 사용자) — 기본 장치를 고르면 무엇이 기본인지만 이름 옆에 보인다
            var defaultName = AudioDevices.DefaultOutputName();
            var outputs = new List<AudioChoice> { new(null, defaultName is null ? "Windows 기본 장치" : $"Windows 기본 · {defaultName}") };
            outputs.AddRange(SafeList(AudioDevices.ListOutputs).Select(o => new AudioChoice(o.Id, o.Name)));
            CbAudio.ItemsSource = outputs;

            // 소리 입력: 자동 = 캡처보드 소리 핀(GC573), 없으면 이름이 맞는 녹음 장치(GC570). 못 찾으면 여기서 직접 고른다
            var inputs = new List<AudioChoice> { new(null, "자동 (캡처보드)") };
            inputs.AddRange(SafeList(AudioDevices.ListInputs).Select(o => new AudioChoice(o.Id, o.Name)));
            CbAudioIn.ItemsSource = inputs;

            CbRecCodec.ItemsSource = Codecs;
            CbRecQuality.ItemsSource = Qualities;
            CbRecFps.ItemsSource = RecordFpsChoices;
            CbReplay.ItemsSource = ReplayChoices;
            CbRecHeight.ItemsSource = HeightChoices;
            CbReplayLimit.ItemsSource = LimitChoices;
        }
        finally { _updating = false; }
    }

    private static List<T> SafeList<T>(Func<List<T>> read)
    {
        try { return read(); }
        catch (Exception) { return []; }
    }

    /// <summary>장치가 내주는 포맷(NV12 · YUY2 · UYVY) → 해상도마다 흔한 FPS (장치 최대 FPS 이하).</summary>
    private void LoadModes(string device)
    {
        if (_modesFor == device) return;
        _modesFor = device;
        var formats = SafeList(() => DsCapture.ListVideoFormats(device));
        var modes = formats
            .Where(f => f.Width >= MinModeWidth && f.Height >= MinModeHeight)
            .GroupBy(f => (f.Width, f.Height))
            .SelectMany(g =>
            {
                var max = g.Max(f => f.MaxFps ?? f.Fps);
                return CommonFps.Where(fps => fps <= max + 0.5).Select(fps => new CaptureMode(g.Key.Width, g.Key.Height, fps));
            })
            .Distinct()
            .OrderByDescending(m => m.Width * m.Height).ThenByDescending(m => m.Fps)
            .ToList();
        CbMode.ItemsSource = modes;
        var s = _app.State;
        // 고른 값이 이 장치에 없으면(다른 캡처보드 · 가까운 것으로 열림) 지금 연결된 것을 — [적용]을 누르면 그 값이 저장된다
        CbMode.SelectedItem = modes.FirstOrDefault(m => m.Width == s.RequestedWidth && m.Height == s.RequestedHeight && Math.Abs(m.Fps - s.PreferredFps) < 0.5)
            ?? (s.Connected is { } c ? modes.FirstOrDefault(m => m.Width == c.Width && m.Height == c.Height && Math.Abs(m.Fps - s.RequestedFps) < 0.5) : null);
    }

    // ══════════════════ 상태 → 화면 ══════════════════

    private void Refresh()
    {
        var s = _app.State;
        _updating = true;
        try
        {
            if (s.Connected is { } f)
            {
                var real = s.UniqueFps > 0 && s.UniqueFps < s.InputFps * 0.95 ? $" · 실제 장면 {s.UniqueFps:0}" : "";
                var auto = s.FellBack ? $" · 고른 {s.RequestedWidth} × {s.RequestedHeight} · {s.PreferredFps:0} fps 가 없는 장치라 가까운 것으로"
                    : s.RequestedFps < s.PreferredFps - 0.5 ? $" · 자동으로 {s.RequestedFps:0} fps 요청 중" : "";
                TxtInputNow.Text = $"지금 {f.Width} × {f.Height} {f.SubtypeName} · 입력 {s.InputFps:0} fps{real}{auto}";
            }
            else TxtInputNow.Text = "캡처가 열려 있지 않아요";
            var lowFps = s.InputFps > 0 && s.InputFps < s.RequestedFps * 0.9;
            TxtInputWarn.Text = s.CaptureError is { } err ? $"바꾸지 못했어요: {err}"
                : lowFps ? $"요청한 {s.RequestedFps:0} fps 보다 낮아요 — 콘솔이 60Hz 로 내보내고 있거나(PS4 · PS5 홈 등), OBS 처럼 다른 앱이 먼저 열어 그 FPS 를 따라가고 있어요" : "";
            TxtInputWarn.Visibility = TxtInputWarn.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateApplyButton();

            RbBt709.IsChecked = s.Color.Matrix == ColorMatrix.Bt709;
            RbBt601.IsChecked = s.Color.Matrix == ColorMatrix.Bt601;
            RbLimited.IsChecked = !s.Color.FullRange;
            RbFull.IsChecked = s.Color.FullRange;
            ChkFullscreen.IsChecked = s.Fullscreen;
            ChkTop.IsChecked = s.AlwaysOnTop;

            if (CbAudio.ItemsSource is List<AudioChoice> outputs)
                CbAudio.SelectedItem = outputs.FirstOrDefault(o => o.Id == s.AudioDeviceId) ?? outputs[0];
            if (CbAudioIn.ItemsSource is List<AudioChoice> inputs)
            {
                // 자동일 때는 지금 무엇을 쓰는지 이름 옆에 (예: "자동 · 디지털 오디오 인터페이스 (…)")
                inputs[0] = new AudioChoice(null, s.AudioInputName is { } now ? $"자동 · {now}" : "자동 (캡처보드) · 못 찾음");
                CbAudioIn.Items.Refresh();
                CbAudioIn.SelectedItem = inputs.FirstOrDefault(o => o.Id == s.AudioInputId) ?? inputs[0];
            }
            SlVolume.Value = s.Volume;
            TxtVolume.Text = $"{s.Volume}%";
            ChkMute.IsChecked = s.Muted;
            SlVolume.IsEnabled = !s.Muted;

            ChkStats.IsChecked = s.ShowStats;
            ChkDedup.IsChecked = s.SkipDuplicates;
            ChkFg.IsChecked = s.FrameGeneration;
            ChkAutoFps.IsChecked = s.AutoFps;
            ChkShotClipboard.IsChecked = s.ScreenshotToClipboard;
            RefreshRecord(s);
            RefreshHotkeys(s);
            TxtAboutVersion.Text = $"CaptureViewer v{s.Version}";
            TxtVersion.Text = $"CaptureViewer {s.Version} · 바꾼 값은 앱을 닫을 때 저장돼요";
        }
        finally { _updating = false; }
    }

    private void UpdateApplyButton()
    {
        var s = _app.State;
        var device = CbDevice.SelectedItem as string;
        var mode = CbMode.SelectedItem as CaptureMode;
        var sameDevice = device is null || device.Contains(s.Device, StringComparison.OrdinalIgnoreCase);
        var sameMode = mode is null || (mode.Width == s.RequestedWidth && mode.Height == s.RequestedHeight && Math.Abs(mode.Fps - s.PreferredFps) < 0.5);
        BtnApplyInput.IsEnabled = mode is not null && !(sameDevice && sameMode);
    }

    // ══════════════════ 화면 → 앱 ══════════════════

    private void CbDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || CbDevice.SelectedItem is not string device) return;
        _updating = true;
        try { LoadModes(device); }
        finally { _updating = false; }
        UpdateApplyButton();
    }

    private void CbMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) UpdateApplyButton();
    }

    private void BtnApplyInput_Click(object sender, RoutedEventArgs e)
    {
        if (CbMode.SelectedItem is not CaptureMode mode) return;
        var device = CbDevice.SelectedItem as string ?? _app.State.Device;
        BtnApplyInput.IsEnabled = false;
        TxtInputNow.Text = "바꾸는 중…";
        _app.Do(a => a.ChangeCapture(device, mode.Width, mode.Height, mode.Fps));
    }

    private void Color_Checked(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var color = new ColorOptions(RbBt601.IsChecked == true ? ColorMatrix.Bt601 : ColorMatrix.Bt709, RbFull.IsChecked == true);
        _app.Do(a => a.SetColor(color));
    }

    private void ChkFullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkFullscreen.IsChecked == true;
        _app.Do(a => a.SetFullscreen(on));
    }

    private void ChkTop_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkTop.IsChecked == true;
        _app.Do(a => a.SetAlwaysOnTop(on));
    }

    private void CbAudio_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || CbAudio.SelectedItem is not AudioChoice choice) return;
        _app.Do(a => a.SetAudioDevice(choice.Id));
    }

    private void CbAudioIn_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || CbAudioIn.SelectedItem is not AudioChoice choice || choice.Id == _app.State.AudioInputId) return;
        _app.Do(a => a.SetAudioInput(choice.Id));
    }

    private void SlVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        TxtVolume.Text = $"{(int)SlVolume.Value}%";
        if (_updating) return;
        var v = (int)Math.Round(SlVolume.Value);
        _app.Do(a => a.SetVolume(v));
    }

    private void ChkMute_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkMute.IsChecked == true;
        _app.Do(a => a.SetMuted(on));
    }

    private void ChkStats_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkStats.IsChecked == true;
        _app.Do(a => a.SetShowStats(on));
    }

    private void ChkDedup_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkDedup.IsChecked == true;
        _app.Do(a => a.SetSkipDuplicates(on));
    }

    private void ChkFg_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkFg.IsChecked == true;
        _app.Do(a => a.SetFrameGeneration(on));
    }

    private void ChkAutoFps_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkAutoFps.IsChecked == true;
        _app.Do(a => a.SetAutoFps(on));
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    // ══════════════════ 탭 ══════════════════

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton tab || PageVideo is null) return;
        _lastTab = tab.Name;
        PageVideo.Visibility = tab == TabVideo ? Visibility.Visible : Visibility.Hidden;
        PageScreen.Visibility = tab == TabScreen ? Visibility.Visible : Visibility.Hidden;
        PageSound.Visibility = tab == TabSound ? Visibility.Visible : Visibility.Hidden;
        PageRecord.Visibility = tab == TabRecord ? Visibility.Visible : Visibility.Hidden;
        PageKeys.Visibility = tab == TabKeys ? Visibility.Visible : Visibility.Hidden;
        PageAbout.Visibility = tab == TabAbout ? Visibility.Visible : Visibility.Hidden;
    }

    // ══════════════════ 녹화 (12-14) ══════════════════

    private static string Duration(int seconds) => seconds % 60 == 0 ? $"{seconds / 60}분" : $"{seconds}초";

    private void RefreshRecord(AppState s)
    {
        var r = s.Record;
        CbRecCodec.SelectedItem = Codecs.First(c => c.Value == r.Codec);
        CbRecQuality.SelectedItem = Qualities.First(c => c.Value == r.Quality);
        CbRecFps.SelectedItem = RecordFpsChoices.FirstOrDefault(c => c.Value == r.Fps) ?? RecordFpsChoices[0];
        CbReplay.SelectedItem = ReplayChoices.FirstOrDefault(c => c.Value == r.ReplaySeconds) ?? ReplayChoices[2];
        CbRecHeight.SelectedItem = HeightChoices.FirstOrDefault(c => c.Value == r.Height) ?? HeightChoices[0];
        CbReplayLimit.SelectedItem = LimitChoices.FirstOrDefault(c => c.Value == r.ReplayLimitGB) ?? LimitChoices[0];
        if (PageRecord.Visibility == Visibility.Visible) TxtFolderSummary.Text = FolderSummary(r.FolderOrDefault);
        TxtRecFolder.Text = r.FolderOrDefault;
        TxtRecFolder.ToolTip = r.FolderOrDefault;

        var (cw, ch) = s.Connected is { } f ? (f.Width, f.Height) : (s.RequestedWidth, s.RequestedHeight);
        var (w, h) = r.OutputSize(cw, ch);
        var fps = r.EffectiveFps(s.RequestedFps);
        var mbps = r.Mbps(w, h, fps);
        TxtRecRate.Text = $"지금 입력({w} × {h})이면 {fps:0} fps · 약 {mbps:0} Mbps — 1분에 약 {mbps * 60 / 8:0} MB";
        TxtReplayDesc.Text = r.ReplaySeconds > 0
            ? $"{(s.HotkeyReplay.Length > 0 ? $"{s.HotkeyReplay} 을 누르면" : "저장하면")} 마지막 {Duration(r.ReplaySeconds)}을 파일로 저장해요 · 그동안 메모리를 약 {mbps * r.ReplaySeconds / 8:0} MB 써요"
            : "꺼 두면 녹화할 때만 인코더를 써요";

        TxtRecStatus.Foreground = (Brush)FindResource(s.RecordError is not null ? "Red" : s.Recording ? "Red" : "TextBody");
        TxtRecStatus.Text = s.RecordError is { } err ? err
            : s.Recording ? $"● 녹화 중 {s.RecordElapsed:hh\\:mm\\:ss} · {s.RecordBytes / 1e9:0.00} GB"
            : r.ReplaySeconds > 0 ? $"리플레이 {s.ReplayAvailable:0} / {r.ReplaySeconds}초 모임{(s.EncoderName is { } n ? $" · {n}" : "")}"
            : "녹화 대기 중";
        static string Key(string k) => k.Length > 0 ? $" ({k})" : "";
        BtnRecord.Content = (s.Recording ? "녹화 멈춤" : "녹화 시작") + Key(s.HotkeyRecord);
        BtnReplay.Content = "리플레이 저장" + Key(s.HotkeyReplay);
        BtnReplay.IsEnabled = r.ReplaySeconds > 0;
    }

    private RecordOptions RecordFromUi(string? folder) => new(
        (CbRecCodec.SelectedItem as Choice<RecordCodec>)?.Value ?? RecordCodec.H264,
        (CbRecQuality.SelectedItem as Choice<RecordQuality>)?.Value ?? RecordQuality.High,
        (CbRecFps.SelectedItem as Choice<int>)?.Value ?? 60,
        (CbReplay.SelectedItem as Choice<int>)?.Value ?? 60,
        folder,
        (CbRecHeight.SelectedItem as Choice<int>)?.Value ?? 0,
        (CbReplayLimit.SelectedItem as Choice<int>)?.Value ?? 0);

    private void Record_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        var options = RecordFromUi(_app.State.Record.Folder);
        _app.Do(a => a.SetRecordOptions(options));
    }

    private void ChkShotClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var on = ChkShotClipboard.IsChecked == true;
        _app.Do(a => a.SetScreenshotToClipboard(on));
    }

    private void BtnPickFolder_Click(object sender, RoutedEventArgs e)
    {
        var current = _app.State.Record.FolderOrDefault;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "녹화 저장 폴더", InitialDirectory = Directory.Exists(current) ? current : "" };
        if (dialog.ShowDialog(this) != true) return;
        var options = RecordFromUi(dialog.FolderName);
        _app.Do(a => a.SetRecordOptions(options));
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = _app.State.Record.FolderOrDefault;
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start("explorer.exe", $"\"{folder}\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private static string FolderSummary(string folder)
    {
        try
        {
            var s = RecordFolder.Summarize(folder);
            static string Size(long b) => b >= 1_000_000_000 ? $"{b / 1e9:0.0}GB" : $"{b / 1e6:0}MB";
            return $"녹화 {s.Records}개 {Size(s.RecordBytes)} · 리플레이 {s.Replays}개 {Size(s.ReplayBytes)} · 스크린샷 {s.Shots}개 {Size(s.ShotBytes)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    // ══════════════════ 단축키 (12-14) ══════════════════

    private Button HotkeyButton(HotkeyAction a) => a switch
    {
        HotkeyAction.Screenshot => BtnKeyShot,
        HotkeyAction.Replay => BtnKeyReplay,
        _ => BtnKeyRecord,
    };

    private void RefreshHotkeys(AppState s)
    {
        foreach (var (a, text) in new[] { (HotkeyAction.Screenshot, s.HotkeyScreenshot), (HotkeyAction.Replay, s.HotkeyReplay), (HotkeyAction.Record, s.HotkeyRecord) })
        {
            var b = HotkeyButton(a);
            b.Content = _capturing == a ? "키를 누르세요…" : string.IsNullOrEmpty(text) ? "없음" : text;
        }
        if (_capturing is null)
        {
            TxtHotkeyWarn.Text = s.HotkeyConflict ?? "";
            TxtHotkeyWarn.Visibility = TxtHotkeyWarn.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>칸을 누르면 키를 받는다 — 그동안 전역 단축키를 잠깐 푼다(안 풀면 그 키가 여기까지 안 온다).</summary>
    private void HotkeyBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<HotkeyAction>(tag, out var action)) return;
        _capturing = action;
        TxtHotkeyWarn.Visibility = Visibility.Collapsed;
        _app.Do(a => a.SuspendHotkeys(true));
        Refresh();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturing is not { } action) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;   // 보조 키만 — 다음 키를 기다린다
        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) { EndCapture(null); return; }
        if (key == Key.Back && Keyboard.Modifiers == ModifierKeys.None) { EndCapture(""); return; }
        var hotkey = new Hotkey(Keyboard.Modifiers, key);
        if (!hotkey.IsValid)
        {
            TxtHotkeyWarn.Text = $"{hotkey} 는 쓸 수 없어요 — F 키가 아니면 Ctrl · Alt · Shift · Win 중 하나와 함께 눌러 주세요";
            TxtHotkeyWarn.Visibility = Visibility.Visible;
            return;
        }
        EndCapture(hotkey.ToString());
    }

    /// <summary>키 받기를 끝낸다 (text: 새 단축키 · "" = 끄기 · null = 그대로).</summary>
    private void EndCapture(string? text)
    {
        if (_capturing is not { } action) return;
        _capturing = null;
        if (text is null) _app.Do(a => a.SuspendHotkeys(false));
        else _app.Do(a => a.SetHotkey(action, text));
        Refresh();
    }

    // ══════════════════ 정보 ══════════════════

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
        e.Handled = true;
    }

    private void BtnOpenSettingsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            System.Diagnostics.Process.Start("explorer.exe", $"\"{AppSettings.Folder}\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private void BtnRecord_Click(object sender, RoutedEventArgs e) => _app.Do(a => a.ToggleRecording());

    private void BtnReplay_Click(object sender, RoutedEventArgs e) => _app.Do(a => a.SaveReplay());
}
