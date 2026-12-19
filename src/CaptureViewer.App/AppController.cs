using System.Diagnostics;
using System.Reflection;
using CaptureViewer.Core.Audio;
using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Record;
using CaptureViewer.Core.Render;

namespace CaptureViewer.App;

/// <summary>설정 창이 보는 지금 상태 (UI 스레드가 바꿀 때마다 통째로 새로 만든다).</summary>
internal sealed record AppState(
    string Device, int RequestedWidth, int RequestedHeight, double RequestedFps, VideoFormat? Connected, string? CaptureError,
    double InputFps, double UniqueFps,
    ColorOptions Color, bool AlwaysOnTop, bool Fullscreen,
    string? AudioDeviceId, string? AudioDeviceName, int Volume, bool Muted,
    bool ShowStats, bool SkipDuplicates, bool FrameGeneration, string Version, bool AutoFps, double PreferredFps, bool FellBack,
    string? AudioInputId, string? AudioInputName,
    RecordOptions Record, bool Recording, TimeSpan RecordElapsed, long RecordBytes, string? RecordPath,
    double ReplayAvailable, long ReplayBytes, string? EncoderName, string? RecordError,
    string HotkeyScreenshot, string HotkeyReplay, string HotkeyRecord, string? HotkeyConflict, bool HotkeysSuspended,
    bool ScreenshotToClipboard);

/// <summary>
/// 앱의 동작을 한곳에 모은다 — 단축키 · 우클릭 메뉴 · 설정 창이 같은 메서드를 부른다.
/// 메서드는 모두 UI 스레드(영상 창의 메시지 루프)에서 돈다. 다른 스레드(설정 창)는 <see cref="Do"/> 로 넘긴다.
/// </summary>
internal sealed class AppController
{
    private readonly AppSettings _settings;
    private readonly LaunchOptions _options;
    private readonly VideoWindow _window;
    private readonly VideoRenderer _renderer;
    private readonly WasapiOutput _audio;
    private readonly RateMeter _stats = new();
    private readonly string _version;
    private readonly Recorder? _recorder;   // 녹화 · 리플레이 (12-14) — MF 를 못 쓰면 null
    private readonly string? _recorderError;
    private double _signalFps = 60;          // 캡처 콜백이 읽는다 (녹화 FPS "신호 그대로")
    private readonly HashSet<HotkeyAction> _hotkeyFailed = [];   // 다른 앱이 먼저 잡아 전역 등록에 실패한 것 (영상 창에서는 된다)
    private bool _hotkeysSuspended;                              // 설정 창에서 키를 받는 동안 잠깐 푼다
    private int _shotRequested;                                  // 1 = 다음 캡처 프레임을 스크린샷으로 (캡처 스레드가 0 으로)
    private SettingsWindowHost? _settingsWindow;

    private DsCapture? _capture;
    private string? _captureError;
    private WasapiCapture? _audioIn;   // 소리 핀이 없는 캡처보드(GC570) · 사용자가 고른 녹음 장치
    private string? _audioMissing;     // 소리를 못 붙인 이유 (붙었으면 null)
    private int _vw, _vh;          // 캡처 콜백이 읽는다 — 캡처를 시작하기 전에 정한다
    private YuvLayout _layout;
    private long _captured;
    private bool _audioStarted;
    private (double In, double Out, double WorkMs, double Unique) _last;
    private string _device;
    private int _reqWidth, _reqHeight;
    private double _reqFps;            // 지금 캡처에 요청한 FPS (자동 맞추기로 낮아질 수 있다)
    private double _preferredFps;      // 사용자가 고른 FPS (설정 · 실행 인자)

    // 입력 FPS 자동 맞추기 (1초마다 · UI 스레드)
    private static readonly double[] AutoFpsSteps = [240, 144, 120, 60, 30];
    private int _lowSeconds, _staticSeconds, _settleSeconds;
    private bool _retryArmed = true;

    /// <summary>설정 창이 다시 그려야 할 때 (UI 스레드에서 부른다).</summary>
    public event Action? StateChanged;

    /// <summary>지금 상태 (아무 스레드에서나 읽어도 된다 — 통째로 바꿔 끼운다).</summary>
    public AppState State { get; private set; } = null!;

    private AppController(AppSettings settings, LaunchOptions options, VideoWindow window, VideoRenderer renderer, WasapiOutput audio)
    {
        _settings = settings;
        _options = options;
        _window = window;
        _renderer = renderer;
        _audio = audio;
        _version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        _device = options.Device ?? settings.Device;
        _reqWidth = options.Width ?? settings.CaptureWidth;
        _reqHeight = options.Height ?? settings.CaptureHeight;
        _reqFps = options.Fps ?? settings.CaptureFps;
        _preferredFps = _reqFps;
        try { _recorder = new Recorder(settings.Record); }
        catch (Exception ex) { _recorderError = ex.Message; }
    }

    /// <summary>창 · 렌더러 · 소리 · 캡처를 만든다. 캡처를 못 열면 이유를 보이고 null.</summary>
    public static AppController? Create(AppSettings settings, LaunchOptions options)
    {
        var window = new VideoWindow(settings);
        var (cw, ch) = window.ClientSize;
        var audio = new WasapiOutput { Volume = settings.Volume / 100f, Muted = settings.Muted, DeviceId = settings.AudioDeviceId };
        VideoRenderer renderer;
        try
        {
            var font = Path.Combine(AppContext.BaseDirectory, "Fonts", "NanumBarunGothic.ttf");
            renderer = new VideoRenderer(window.Hwnd, cw, ch, font) { Color = settings.Color };
        }
        catch (Exception ex)
        {
            audio.Dispose();
            Native.MessageBox(IntPtr.Zero, $"화면을 준비하지 못했어요.\n\n{ex.Message}", "CaptureViewer", 0x10);
            return null;
        }

        var app = new AppController(settings, options, window, renderer, audio);
        try
        {
            app.OpenCapture(app._device, app._reqWidth, app._reqHeight, app._reqFps);
        }
        catch (Exception ex)
        {
            audio.Dispose();
            renderer.Dispose();
            Native.MessageBox(IntPtr.Zero, $"캡처를 시작하지 못했어요.\n\n{ex.Message}", "CaptureViewer", 0x10);
            return null;
        }
        app.Wire();
        return app;
    }

    private void Wire()
    {
        _renderer.UiScale = _window.DpiScale;
        _renderer.FrameGeneration = _settings.FrameGeneration;
        _renderer.SkipDuplicates = _options.SkipDuplicates && _settings.SkipDuplicates;
        _renderer.PauseTest = _options.PauseTest;
        _window.Resized += (w, h) =>
        {
            _renderer.UiScale = _window.DpiScale;   // 다른 DPI 모니터로 옮기면 크기도 바뀐다
            _renderer.Resize(w, h);
            _renderer.Redraw();
        };
        _window.PaintRequested += _renderer.Redraw;
        _window.CaptionChanged += _renderer.SetCaption;
        _window.KeyPressed += OnKey;
        _window.ContextMenuRequested += ShowMenu;
        _window.Closing += OnClosing;
        _window.TitleProvider = Title;
        _window.HotkeyPressed += id => RunHotkey((HotkeyAction)id);
        ApplyHotkeys();
        if (_recorder is not null)
        {
            _audio.Tap = _recorder.OnAudio;
            _recorder.Notice += m => _window.Post(() => { _renderer.ShowToast(m, 3.0); Changed(); });
        }
    }

    public void Run()
    {
        _capture?.Start();
        StartAudioIfNeeded();
        _window.Show();
        if (FallbackToast(_reqWidth, _reqHeight, _preferredFps) is { } fallback) _renderer.ShowToast(fallback, 4.0);
        _window.AlwaysOnTop = _settings.AlwaysOnTop;
        UpdatePanel();
        Publish();
        VideoWindow.RunMessageLoop();
    }

    /// <summary>다른 스레드(설정 창)에서 — UI 스레드에서 돌린다.</summary>
    public void Do(Action<AppController> action) => _window.Post(() => action(this));

    // ══════════════════ 캡처 ══════════════════

    private void OpenCapture(string device, int width, int height, double fps)
    {
        _audioIn?.Dispose();   // 소리 입력도 장치에 맞춰 다시 고른다
        _audioIn = null;
        // 포맷은 NV12 → YUY2 → UYVY 순 (--format 으로 하나만 · 시험용). 딱 맞는 게 없으면 가장 가까운 것으로 열린다(다른 캡처보드)
        // 녹음 장치를 골라 두었으면 소리 핀은 붙이지 않는다(링 버퍼에 두 곳이 같이 넣으면 섞여 깨진다)
        var capture = DsCapture.Open(device, width, height, fps, _options.Format,
            onVideo: (data, length) =>
            {
                Interlocked.Increment(ref _captured);
                _renderer.SubmitFrame(data, length, _vw, _vh, _layout);
                _recorder?.OnVideo(data, length, _vw, _vh, _layout, _signalFps);   // 화면에 그린 뒤 — 지연에 끼지 않는다
                if (Volatile.Read(ref _shotRequested) == 1 && Interlocked.Exchange(ref _shotRequested, 0) == 1) SaveScreenshot(data, length);
            },
            onAudio: _settings.AudioInputId is null ? _audio.Push : null);
        (_vw, _vh, _layout) = (capture.Format.Width, capture.Format.Height, capture.Layout);
        _window.SetAspect(_vw, _vh);
        if (capture.Audio is { } af)
        {
            _audio.SetInputFormat(af.Channels, af.BitsPerSample);
            _audioMissing = null;
        }
        else OpenAudioInput(capture);
        _capture = capture;
        _captureError = null;
        // 장치를 못 찾아 첫 장치로 열었으면 그 이름으로 (설정 창 목록이 그 장치를 고르게). 해상도는 고른 값 그대로 — 저장도 고른 값
        if (!capture.DeviceName.Contains(device, StringComparison.OrdinalIgnoreCase)) device = capture.DeviceName;
        (_device, _reqWidth, _reqHeight, _reqFps) = (device, width, height, capture.RequestedFps);
        _signalFps = capture.RequestedFps;
    }

    /// <summary>고른 해상도 · FPS 가 이 장치에 없어 가까운 것으로 열었을 때 알림.</summary>
    private string? FallbackToast(int width, int height, double fps) =>
        _capture is { FellBack: true } c
            ? $"{width}x{height} @ {fps:0.##} 을 못 받는 장치라 {c.Format.Width}x{c.Format.Height} @ {c.RequestedFps:0.##} 으로 열었어요"
            : null;

    /// <summary>
    /// 캡처 필터에 소리 핀이 없거나(GC570 — 소리는 "디지털 오디오 인터페이스" 녹음 장치로 따로 나온다) 녹음 장치를 골라 두었을 때.
    /// 자동이면 이름이 맞는 녹음 장치만 쓴다 — Windows 기본 녹음 장치는 보통 마이크라 자기 목소리가 귀로 돌아온다.
    /// </summary>
    private void OpenAudioInput(DsCapture capture)
    {
        var chosen = _settings.AudioInputId;
        var input = chosen is not null
            ? AudioDevices.ListInputs().FirstOrDefault(i => i.Id == chosen)
            : AudioDevices.FindCaptureCardInput(capture.DeviceName);
        if (input is null)
        {
            _audioMissing = chosen is not null ? "고른 녹음 장치가 없어요 — 설정 창에서 소리 입력을 다시 골라 주세요"
                : $"{capture.AudioError ?? "소리 핀 없음"} · 캡처보드 녹음 장치도 못 찾았어요 — 설정 창에서 소리 입력을 골라 주세요";
            return;
        }
        _audio.SetInputFormat(2, 16);   // WasapiCapture 는 늘 48kHz · 2ch · 16bit
        _audioIn = new WasapiCapture(input.Id, input.Name, _audio.Push);
        _audioMissing = null;
    }

    /// <summary>상태 패널 · 제목 표시줄용 소리 입력 요약.</summary>
    private AudioSource AudioSourceInfo => new(AudioInputName, _audioMissing, _audioIn?.Error, _audioIn is not null);

    /// <summary>지금 소리를 받는 곳 (설정 창 · 상태 패널). 못 붙였으면 null.</summary>
    private string? AudioInputName =>
        _audioIn?.Name ?? (_capture?.Audio is not null ? $"캡처보드 {_capture.AudioPinName} 핀" : null);

    private void StartAudioIfNeeded()
    {
        _audioIn?.Start();
        if (_audioStarted || (_capture?.Audio is null && _audioIn is null)) return;
        _audio.Start();
        _audioStarted = true;
    }

    /// <summary>장치 · 해상도 · FPS 를 바꾼다 (앱을 다시 켜지 않고 · 사용자가 고른 값 — 저장한다). 실패하면 원래대로 되돌린다.</summary>
    public void ChangeCapture(string device, int width, int height, double fps)
    {
        _preferredFps = fps;
        Reopen(device, width, height, fps, remember: true, toast: null);
    }

    /// <param name="remember">설정에 저장 (자동 맞추기로 낮춘 FPS 는 저장하지 않는다)</param>
    private void Reopen(string device, int width, int height, double fps, bool remember, string? toast)
    {
        var previous = (_device, _reqWidth, _reqHeight, _reqFps);
        _capture?.Dispose();   // 스트리밍 스레드가 멈춘 뒤라 콜백이 더 오지 않는다
        _capture = null;
        (_lowSeconds, _staticSeconds, _settleSeconds) = (0, 0, 3);
        try
        {
            OpenCapture(device, width, height, fps);
            if (remember) (_settings.Device, _settings.CaptureWidth, _settings.CaptureHeight, _settings.CaptureFps) = (device, width, height, fps);
            if (FallbackToast(width, height, fps) is { } fallback) _renderer.ShowToast(fallback, 3.0);
            else _renderer.ShowToast(toast ?? $"{_capture!.Format.Width}x{_capture.Format.Height} @ {_reqFps:0.##}", toast is null ? 1.5 : 2.5);
        }
        catch (Exception ex)
        {
            _captureError = ex.Message;
            _renderer.ShowToast("바꾸지 못했어요 — 원래대로 돌려요", 2.5);
            try { OpenCapture(previous._device, previous._reqWidth, previous._reqHeight, previous._reqFps); }
            catch (Exception again) { _captureError = again.Message; }
        }
        _capture?.Start();
        StartAudioIfNeeded();
        Changed();
    }

    /// <summary>
    /// 입력 FPS 자동 맞추기 (1초마다). 콘솔 신호가 요청보다 낮으면(PS4 · PS5 홈 = 60Hz) 120 을 요청해도 캡처보드가 같은 장면을
    /// 불규칙하게 끼워 70 쯤으로 보내 진짜 장면의 도착이 들쭉날쭉했다(11-29 · 사용자: "PS4 는 60 으로 해야 할 것 같다").
    ///  - 내리기: 들어오는 FPS 가 요청의 90% 아래로 3초 이어지면 → 그 아래 흔한 FPS(60 등)로 다시 연다. 저장은 하지 않는다.
    ///  - 올리기: 낮춘 상태에서 화면이 3초 멈춰 있으면(신호 없음 · 콘솔 바꾸는 중) → 사용자가 고른 FPS 를 한 번 다시 시도한다.
    ///    멈춘 동안 한 번만 — 다시 움직여야 또 시도한다(일시 정지 화면에서 오락가락하지 않게).
    /// OBS 가 먼저 60 으로 열어도 같아 보여 60 으로 맞춘다(어차피 그 이상은 못 받는다). 겹친 장면 거르기를 끄면 멈춤을 알 수 없어 올리기는 안 한다.
    /// </summary>
    private void AutoFps()
    {
        if (!_settings.AutoFps || _capture is null) return;
        if (_settleSeconds > 0) { _settleSeconds--; return; }   // 다시 연 직후는 첫 프레임까지 200 ~ 400ms 걸려 숫자가 낮다

        // 내리기
        _lowSeconds = _last.In > 5 && _last.In < _reqFps * 0.9 ? _lowSeconds + 1 : 0;
        if (_lowSeconds >= 3)
        {
            var target = AutoFpsSteps.Where(f => f < _reqFps - 0.5 && f <= _last.In + 5).DefaultIfEmpty(0).Max();
            if (target > 0)
            {
                _retryArmed = false;   // 지금 멈춰 있어도 곧바로 다시 올리지 않게 — 한 번 움직인 뒤에
                Reopen(_device, _reqWidth, _reqHeight, target, remember: false, toast: $"신호가 {target:0}Hz 라 {target:0} fps 로 맞췄어요");
                return;
            }
        }

        // 올리기 — 장치가 이 해상도에서 못 받는 FPS 는 시도하지 않는다(GC570 은 60 까지 · 다시 열어 봐야 60)
        var ceiling = Math.Min(_preferredFps, _capture.MaxFps);
        if (_reqFps >= ceiling - 0.5) return;
        if (_last.Unique >= 1) { _staticSeconds = 0; _retryArmed = true; return; }
        if (++_staticSeconds >= 3 && _retryArmed)
        {
            _retryArmed = false;
            Reopen(_device, _reqWidth, _reqHeight, _preferredFps, remember: false, toast: $"신호가 바뀌었는지 {_preferredFps:0} fps 로 다시 시도해요");
        }
    }

    public void SetAutoFps(bool on)
    {
        _settings.AutoFps = on;
        if (!on && _reqFps < _preferredFps - 0.5)
        {
            Reopen(_device, _reqWidth, _reqHeight, _preferredFps, remember: false, toast: null);   // 끄면 고른 FPS 로 되돌린다
            return;
        }
        _renderer.ShowToast(on ? "입력 FPS 자동 맞추기 켬" : "입력 FPS 자동 맞추기 끔");
        Changed();
    }

    // ══════════════════ 화면 · 소리 · 표시 ══════════════════

    public void SetColor(ColorOptions color)
    {
        _renderer.Color = color;
        _settings.Color = color;
        _renderer.ShowToast(color.Label);
        Changed();
    }

    public void SetAlwaysOnTop(bool on)
    {
        _settings.AlwaysOnTop = on;
        _window.AlwaysOnTop = on;
        _renderer.ShowToast(on ? "항상 위 켬" : "항상 위 끔");
        Changed();
    }

    public void SetFullscreen(bool on)
    {
        _window.SetFullscreen(on);
        Changed();
    }

    public void SetVolume(int volume)
    {
        _settings.Volume = Math.Clamp(volume, 0, 100);
        _audio.Volume = _settings.Volume / 100f;
        _renderer.ShowVolume(_settings.Volume, _audio.Muted);
        Changed();
    }

    public void SetMuted(bool muted)
    {
        _audio.Muted = _settings.Muted = muted;
        _renderer.ShowVolume(_settings.Volume, muted);
        Changed();
    }

    /// <summary>소리 입력을 바꾼다 (null = 자동). 소리 핀을 붙이고 떼야 해서 캡처를 다시 연다(화면이 잠깐 끊긴다).</summary>
    public void SetAudioInput(string? id)
    {
        if (id == _settings.AudioInputId) return;
        _settings.AudioInputId = id;
        Reopen(_device, _reqWidth, _reqHeight, _reqFps, remember: false, toast: null);
        _renderer.ShowToast(AudioInputName is { } now ? $"소리 입력: {now}" : "소리 입력을 못 붙였어요", 2.5);
    }

    public void SetAudioDevice(string? id)
    {
        _settings.AudioDeviceId = id;
        _audio.DeviceId = id;
        Changed();
    }

    public void SetShowStats(bool on)
    {
        _settings.ShowStats = on;
        UpdatePanel();
        Changed();
    }

    public void SetSkipDuplicates(bool on)
    {
        _settings.SkipDuplicates = on;
        _renderer.SkipDuplicates = on;
        _renderer.ShowToast(on ? "겹친 장면 거르기 켬" : "겹친 장면 거르기 끔");
        Changed();
    }

    public void SetFrameGeneration(bool on)
    {
        _settings.FrameGeneration = on;
        _renderer.FrameGeneration = on;
        _renderer.ShowToast(on ? "프레임 생성 켬 · FRUC (실험)" : "프레임 생성 끔");
        Changed();
    }

    public void OpenSettings()
    {
        _settingsWindow ??= new SettingsWindowHost(this, _window.Hwnd);
        _settingsWindow.Show();
    }

    // ══════════════════ 단축키 · 메뉴 ══════════════════

    // 단축키 — 바꾼 값은 창을 닫을 때 저장된다
    //   S = 설정 · Tab = 상태 표시 · G = 프레임 생성(실험) · C = 색 공식(BT.709 ↔ 601) · R = 범위(제한 ↔ 전체) · M = 음소거 · ← → = 볼륨 5%
    //   볼륨은 ↑ ↓ 였다가 ← → 로 옮겼다(11-27 · 사용자 — TV 처럼 아래 게이지와 함께)
    private void OnKey(int key, bool repeat)
    {
        var isVolumeKey = key is Native.VK_LEFT or Native.VK_RIGHT;
        if (repeat && !isVolumeKey) return;   // 볼륨만 꾹 누르면 반복
        if (MatchLocalHotkey(key)) return;   // 전역 등록이 안 된 단축키는 영상 창에서라도
        switch (key)
        {
            case 'S': OpenSettings(); break;
            case Native.VK_TAB: SetShowStats(!_settings.ShowStats); break;
            case 'G': SetFrameGeneration(!_settings.FrameGeneration); break;
            case 'C':
                var c = _renderer.Color;
                SetColor(c with { Matrix = c.Matrix == ColorMatrix.Bt709 ? ColorMatrix.Bt601 : ColorMatrix.Bt709 });
                break;
            case 'R':
                SetColor(_renderer.Color with { FullRange = !_renderer.Color.FullRange });
                break;
            case 'M': SetMuted(!_audio.Muted); break;
            case '1': SetWindowSize(100); break;
            case '2': SetWindowSize(75); break;
            case '3': SetWindowSize(50); break;
            case Native.VK_LEFT:
            case Native.VK_RIGHT:
                SetVolume(_settings.Volume + (key == Native.VK_RIGHT ? 5 : -5));
                break;
        }
    }

    // ══════════════════ 녹화 (12-14) ══════════════════

    /// <summary>녹화 시작 · 멈춤 (F9 · 우클릭 · 설정 창). 멈추면 파일 마무리는 녹화기가 하고 끝나면 알림이 온다.</summary>
    public void ToggleRecording()
    {
        if (_recorder is null)
        {
            _renderer.ShowToast($"녹화를 쓸 수 없어요 — {_recorderError}", 3.0);
            return;
        }
        if (_recorder.IsRecording)
        {
            _recorder.StopRecording();
            _renderer.ShowToast("녹화를 멈췄어요 — 저장하는 중…", 1.5);
        }
        else
        {
            var path = _recorder.StartRecording();
            _renderer.ShowToast($"녹화 시작 — {Path.GetFileName(path)}{(HotkeyOf(HotkeyAction.Record) is { IsValid: true } k ? $" ({k} 로 멈춤)" : "")}", 2.5);
        }
        UpdateBadge();
        Changed();
    }

    /// <summary>리플레이 저장 (F8 · 우클릭 · 설정 창) — 마지막 N 초. 저장이 끝나면 알림.</summary>
    public void SaveReplay()
    {
        if (_recorder is null) { _renderer.ShowToast($"녹화를 쓸 수 없어요 — {_recorderError}", 3.0); return; }
        if (_settings.ReplaySeconds <= 0) { _renderer.ShowToast("리플레이가 꺼져 있어요 — 설정 → 녹화에서 켜요", 2.5); return; }
        _renderer.ShowToast(_recorder.SaveReplay() ? "리플레이 저장하는 중…" : "아직 저장할 장면이 없거나 저장하는 중이에요", 2.0);
    }

    public void SetRecordOptions(RecordOptions options)
    {
        _settings.Record = options;
        _recorder?.Configure(options);
        Changed();
    }

    // ══════════════════ 스크린샷 (12-14) ══════════════════

    /// <summary>다음 캡처 프레임을 PNG 로 (원본 해상도 · OSD 없음 · 녹화 폴더). 캡처 스레드가 복사하고 변환 · 저장은 다른 스레드.</summary>
    public void TakeScreenshot()
    {
        if (_capture is null) { _renderer.ShowToast("캡처가 열려 있지 않아요", 2.0); return; }
        Interlocked.Exchange(ref _shotRequested, 1);
    }

    public void SetScreenshotToClipboard(bool on)
    {
        _settings.ScreenshotToClipboard = on;
        Changed();
    }

    /// <summary>캡처 스레드 — 버퍼를 복사만 하고 돌아간다. 파일과 클립보드는 따로 — 하나가 안 돼도 다른 하나는 한다.</summary>
    private void SaveScreenshot(IntPtr data, int length)
    {
        var frame = Screenshot.Copy(data, length, _vw, _vh, _layout);
        if (frame is null) return;
        var color = _renderer.Color;
        var path = RecordFolder.NewPath(_settings.Record.FolderOrDefault, RecordFolder.ShotPrefix, ".png");
        var toClipboard = _settings.ScreenshotToClipboard;
        Task.Run(() =>
        {
            var picture = Screenshot.Render(frame, color);
            string? saveError = null;
            try
            {
                Screenshot.Save(picture, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                saveError = ex.Message;
            }
            var copied = toClipboard && ClipboardImage.Set(_window.Hwnd, picture);
            var message = (saveError, toClipboard, copied) switch
            {
                (null, false, _) => $"스크린샷 저장: {Path.GetFileName(path)}",
                (null, true, true) => "스크린샷 저장 · 클립보드에 복사",
                (null, true, false) => "스크린샷 저장 · 클립보드에는 복사하지 못했어요",
                (_, _, true) => $"클립보드에만 복사했어요 — 파일 저장 실패: {saveError}",
                _ => $"스크린샷을 저장하지 못했어요: {saveError}",
            };
            _window.Post(() => { _renderer.ShowToast(message, 2.5); Changed(); });
        });
    }

    // ══════════════════ 전역 단축키 (12-14) ══════════════════

    private Hotkey HotkeyOf(HotkeyAction a) => Hotkey.Parse(a switch
    {
        HotkeyAction.Screenshot => _settings.HotkeyScreenshot,
        HotkeyAction.Replay => _settings.HotkeyReplay,
        _ => _settings.HotkeyRecord,
    });

    private static readonly HotkeyAction[] HotkeyActions = [HotkeyAction.Screenshot, HotkeyAction.Replay, HotkeyAction.Record];

    /// <summary>
    /// 전역으로 다시 등록한다 — 다른 앱을 보고 있어도 된다(사용자의 다른 툴과 같은 방식). 다른 앱이 먼저 잡은 키는 실패 →
    /// 설정 창에 알리고, 영상 창이 앞에 있을 때는 그래도 된다(<see cref="MatchLocalHotkey"/>).
    /// </summary>
    private void ApplyHotkeys()
    {
        foreach (var a in HotkeyActions) Native.UnregisterHotKey(_window.Hwnd, (int)a);
        _hotkeyFailed.Clear();
        if (_hotkeysSuspended) return;
        foreach (var a in HotkeyActions)
        {
            var k = HotkeyOf(a);
            if (!k.IsValid) continue;
            if (!Native.RegisterHotKey(_window.Hwnd, (int)a, k.NativeModifiers | Native.MOD_NOREPEAT, (uint)k.VirtualKey)) _hotkeyFailed.Add(a);
        }
    }

    private void RunHotkey(HotkeyAction a)
    {
        switch (a)
        {
            case HotkeyAction.Screenshot: TakeScreenshot(); break;
            case HotkeyAction.Replay: SaveReplay(); break;
            case HotkeyAction.Record: ToggleRecording(); break;
        }
    }

    /// <summary>영상 창에서 눌린 키가 (전역 등록이 안 된) 단축키면 실행.</summary>
    private bool MatchLocalHotkey(int vk)
    {
        if (_hotkeysSuspended) return false;
        static bool Down(int key) => (Native.GetKeyState(key) & 0x8000) != 0;
        var mods = (Down(0x11) ? System.Windows.Input.ModifierKeys.Control : 0) | (Down(0x12) ? System.Windows.Input.ModifierKeys.Alt : 0) |
                   (Down(0x10) ? System.Windows.Input.ModifierKeys.Shift : 0) | (Down(0x5B) || Down(0x5C) ? System.Windows.Input.ModifierKeys.Windows : 0);
        foreach (var a in HotkeyActions)
        {
            var k = HotkeyOf(a);
            if (k.IsValid && k.VirtualKey == vk && k.Modifiers == mods) { RunHotkey(a); return true; }
        }
        return false;
    }

    /// <summary>설정 창이 키를 받는 동안 전역 단축키를 잠깐 푼다 (안 풀면 그 키가 설정 창까지 안 온다).</summary>
    public void SuspendHotkeys(bool suspend)
    {
        _hotkeysSuspended = suspend;
        ApplyHotkeys();
        Publish();
    }

    /// <summary>단축키를 바꾼다 (빈 문자열 = 끔). 다른 동작과 겹치면 그쪽은 비운다.</summary>
    public void SetHotkey(HotkeyAction action, string text)
    {
        foreach (var other in HotkeyActions)
            if (other != action && text.Length > 0 && HotkeyOf(other).ToString() == text) SetHotkeyText(other, "");
        SetHotkeyText(action, text);
        _hotkeysSuspended = false;
        ApplyHotkeys();
        Changed();
    }

    private void SetHotkeyText(HotkeyAction a, string text)
    {
        switch (a)
        {
            case HotkeyAction.Screenshot: _settings.HotkeyScreenshot = text; break;
            case HotkeyAction.Replay: _settings.HotkeyReplay = text; break;
            default: _settings.HotkeyRecord = text; break;
        }
    }

    private string KeyName(HotkeyAction a, string what) => HotkeyOf(a) is { IsValid: true } k ? $" · {k} {what}" : "";

    /// <summary>메뉴 오른쪽 키 글자 ("\tF9" · 없으면 빈 문자열).</summary>
    private string KeyTab(HotkeyAction a) => HotkeyOf(a) is { IsValid: true } k ? $"\t{k}" : "";

    private string? HotkeyConflict => _hotkeyFailed.Count == 0 ? null
        : $"다른 앱이 이미 쓰는 키예요 — 영상 창이 앞에 있을 때만 돼요: {string.Join(" · ", _hotkeyFailed.Select(a => HotkeyOf(a).ToString()))}";

    /// <summary>상태 패널 맨 아래 단축키 줄.</summary>
    private string ShortcutHint()
    {
        string K(HotkeyAction a, string name) => HotkeyOf(a) is { IsValid: true } k ? $" · {k} {name}" : "";
        return $"S 설정 · Tab 상태 · F11 전체 화면 · 1 2 3 창 크기{K(HotkeyAction.Record, "녹화")}{K(HotkeyAction.Replay, "리플레이")}{K(HotkeyAction.Screenshot, "스크린샷")} · M 음소거 · 우클릭 메뉴";
    }

    /// <summary>오른쪽 위 "REC 12:34" (녹화 중만 · 1초마다).</summary>
    private void UpdateBadge()
    {
        if (_recorder is not { IsRecording: true } r) { _renderer.SetBadge(null); return; }
        var t = r.Elapsed;
        _renderer.SetBadge(t.TotalHours >= 1 ? $"REC {(int)t.TotalHours}:{t:mm\\:ss}" : $"REC {t:mm\\:ss}");
    }

    /// <summary>상태 패널 "녹화" 줄.</summary>
    private OverlayRow RecordRow()
    {
        if (_recorder is null) return new("녹화", $"쓸 수 없음 ({_recorderError})", OverlayTone.Bad);
        if (_recorder.Error is { } err) return new("녹화", err, OverlayTone.Bad);
        if (_recorder.IsRecording)
            return new("녹화", $"● {_recorder.Elapsed:hh\\:mm\\:ss} · {_recorder.RecordedBytes / 1e9:0.00} GB · {_recorder.EncoderName}", OverlayTone.Bad);
        if (_settings.ReplaySeconds > 0)
            return new("녹화", $"리플레이 {_recorder.ReplayAvailableSeconds:0} / {_settings.ReplaySeconds}초 · {_recorder.ReplayBytes / 1e6:0} MB{KeyName(HotkeyAction.Replay, "저장")}{KeyName(HotkeyAction.Record, "녹화")}");
        return new("녹화", $"리플레이 꺼짐{KeyName(HotkeyAction.Record, "녹화")}");
    }

    /// <summary>창 크기 바로 바꾸기 (원본 = 캡처 해상도와 같은 픽셀 · 1 / 2 / 3 · 우클릭 "창 크기"). 친구 피드백(12-06).</summary>
    private static readonly int[] WindowPercents = [100, 75, 50];

    public void SetWindowSize(int percent)
    {
        if (_vw <= 0 || _vh <= 0) return;
        var fits = _window.ResizeTo((int)Math.Round(_vw * percent / 100.0), (int)Math.Round(_vh * percent / 100.0));
        var (w, h) = _window.ClientSize;
        var label = percent == 100 ? "원본" : $"{percent}%";
        _renderer.ShowToast(fits ? $"창 {w} × {h} ({label})" : $"화면보다 커서 {w} × {h} 로 맞췄어요 — 원본 크기는 F11 전체 화면이 가까워요", fits ? 1.5 : 3.0);
        Changed();
    }

    private const int MenuSettings = 1, MenuFullscreen = 2, MenuStats = 3, MenuTop = 4, MenuMinimize = 5, MenuClose = 6, MenuRecord = 7, MenuReplay = 8, MenuShot = 9, MenuSizeBase = 100;

    /// <summary>우클릭 메뉴 (Win32 팝업 — 영상 창 위에 따로 창을 띄우지 않는다).</summary>
    private void ShowMenu(int x, int y)
    {
        var menu = Native.CreatePopupMenu();
        var sizes = Native.CreatePopupMenu();   // 하위 메뉴 — 위 메뉴에 붙으면 DestroyMenu(menu) 가 함께 없앤다
        try
        {
            static uint Check(bool on) => on ? Native.MF_CHECKED : 0;
            var (cw, ch) = _window.ClientSize;
            for (var i = 0; i < WindowPercents.Length; i++)
            {
                var p = WindowPercents[i];
                var (w, h) = ((int)Math.Round(_vw * p / 100.0), (int)Math.Round(_vh * p / 100.0));
                var same = !_window.IsFullscreen && cw == w && ch == h;
                var name = p == 100 ? "원본 크기" : $"{p}%";
                Native.AppendMenu(sizes, Native.MF_STRING | Check(same), MenuSizeBase + i, $"{name} ({w} × {h})\t{i + 1}");
            }
            Native.AppendMenu(menu, Native.MF_STRING, MenuSettings, "설정…\tS");
            Native.AppendMenu(menu, Native.MF_SEPARATOR, 0, null);
            Native.AppendMenu(menu, Native.MF_POPUP, sizes, "창 크기");
            Native.AppendMenu(menu, Native.MF_STRING | (_recorder is null ? Native.MF_GRAYED : 0), MenuRecord, (_recorder?.IsRecording == true ? "녹화 멈춤" : "녹화 시작") + KeyTab(HotkeyAction.Record));
            Native.AppendMenu(menu, Native.MF_STRING | (_recorder is null || _settings.ReplaySeconds <= 0 ? Native.MF_GRAYED : 0), MenuReplay, "리플레이 저장" + KeyTab(HotkeyAction.Replay));
            Native.AppendMenu(menu, Native.MF_STRING, MenuShot, "스크린샷" + KeyTab(HotkeyAction.Screenshot));
            Native.AppendMenu(menu, Native.MF_STRING | Check(_window.IsFullscreen), MenuFullscreen, "전체 화면\tF11");
            Native.AppendMenu(menu, Native.MF_STRING | Check(_settings.ShowStats), MenuStats, "상태 패널\tTab");
            Native.AppendMenu(menu, Native.MF_STRING | Check(_settings.AlwaysOnTop), MenuTop, "항상 위");
            Native.AppendMenu(menu, Native.MF_SEPARATOR, 0, null);
            Native.AppendMenu(menu, Native.MF_STRING, MenuMinimize, "최소화");
            Native.AppendMenu(menu, Native.MF_STRING, MenuClose, "닫기\tAlt+F4");
            Native.SetForegroundWindow(_window.Hwnd);   // 없으면 메뉴 밖을 눌러도 안 닫힌다
            var cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON, x, y, _window.Hwnd, IntPtr.Zero);
            switch (cmd)
            {
                case MenuSettings: OpenSettings(); break;
                case MenuFullscreen: SetFullscreen(!_window.IsFullscreen); break;
                case MenuStats: SetShowStats(!_settings.ShowStats); break;
                case MenuTop: SetAlwaysOnTop(!_settings.AlwaysOnTop); break;
                case MenuMinimize: _window.Minimize(); break;
                case MenuClose: _window.Close(); break;
                case MenuRecord: ToggleRecording(); break;
                case MenuReplay: SaveReplay(); break;
                case MenuShot: TakeScreenshot(); break;
                case >= MenuSizeBase when cmd - MenuSizeBase < WindowPercents.Length: SetWindowSize(WindowPercents[cmd - MenuSizeBase]); break;
            }
        }
        finally
        {
            Native.DestroyMenu(menu);
        }
    }

    // ══════════════════ 표시 ══════════════════

    private void Changed()
    {
        _window.RefreshTitle();
        if (_settings.ShowStats) UpdatePanel();
        Publish();
    }

    private void Publish()
    {
        State = new AppState(_device, _reqWidth, _reqHeight, _reqFps, _capture?.Format, _captureError,
            _last.In, _last.Unique,
            _renderer.Color, _settings.AlwaysOnTop, _window.IsFullscreen,
            _settings.AudioDeviceId, _audio.DeviceName, _settings.Volume, _audio.Muted,
            _settings.ShowStats, _renderer.SkipDuplicates, _settings.FrameGeneration, _version, _settings.AutoFps, _preferredFps,
            _capture?.FellBack ?? false, _settings.AudioInputId, AudioInputName,
            _settings.Record, _recorder?.IsRecording == true, _recorder?.Elapsed ?? TimeSpan.Zero, _recorder?.RecordedBytes ?? 0, _recorder?.RecordingPath,
            _recorder?.ReplayAvailableSeconds ?? 0, _recorder?.ReplayBytes ?? 0, _recorder?.EncoderName, _recorderError ?? _recorder?.Error,
            _settings.HotkeyScreenshot, _settings.HotkeyReplay, _settings.HotkeyRecord, HotkeyConflict, _hotkeysSuspended,
            _settings.ScreenshotToClipboard);
        StateChanged?.Invoke();
    }

    private void UpdatePanel() =>
        _renderer.SetOverlayRows(_settings.ShowStats && _capture is not null
            ? StatusPanel.Rows(_capture, _audio, AudioSourceInfo, _renderer, _settings, _reqFps, _last, RecordRow(), ShortcutHint()) : null);

    private string Title(bool sample)
    {
        if (sample)
        {
            _last = _stats.Sample(Interlocked.Read(ref _captured), _renderer.PresentedFrames, _renderer.WorkTicks, _renderer.DuplicateFrames);
            // 신호가 없거나 화면이 멈췄을 때도 패널 갱신 · 알림이 사라지게. 패널 갱신이 이미 다시 그리므로 한 번만 —
            // 둘 다 부르면 0.5ms 간격으로 두 번 Present 해 두 번째가 16ms 기다렸다(PresentMon · 11-29)
            if (_settings.ShowStats) UpdatePanel();
            else _renderer.RedrawIfIdle();
            UpdateBadge();
            AutoFps();
            Publish();   // 설정 창의 입력 FPS 도 1초마다
        }
        if (_capture is not { } capture) return $"CaptureViewer {_version} · 캡처 없음";
        var fmt = capture.Format;
        var warn = _last.In > 0 && _last.In < _reqFps * 0.9 ? " · FPS 가 요청보다 낮아요 (콘솔 출력이 낮거나 다른 앱이 먼저 열었어요)" : "";
        return $"CaptureViewer {_version} · {fmt.Width}x{fmt.Height} {fmt.SubtypeName} · {_renderer.Color.Label} · " +
               $"입력 {_last.In:0}{StatusPanel.UniqueLabel(_last)} · 표시 {_last.Out:0} · 처리 {_last.WorkMs:0.00}ms · " +
               $"{StatusPanel.AudioLabel(AudioSourceInfo, _audio, _settings)}{warn}";
    }

    private void OnClosing()
    {
        _settingsWindow?.Close();
        // FRUC 는 작업 스레드만 없앨 수 있다 — 캡처를 멈추기 전에 내려놓게 한다
        _renderer.ShutdownFrameGeneration(TimeSpan.FromMilliseconds(300));
        _capture?.Dispose();   // 스트리밍 스레드를 먼저 멈춰야 렌더러 · 소리 출력을 놓을 수 있다
        _audio.Tap = null;
        _recorder?.Dispose();   // 녹화 중이면 MP4 를 마무리한다 (안 하면 재생이 안 되는 파일이 남는다)
        _audioIn?.Dispose();
        _audio.Dispose();
        _renderer.Dispose();
    }

    /// <summary>1초 단위 비율 계산 (제목 표시줄 · 상태 패널).</summary>
    private sealed class RateMeter
    {
        private long _lastCaptured, _lastPresented, _lastWork, _lastDuplicates, _lastTicks = Stopwatch.GetTimestamp();

        public (double In, double Out, double WorkMs, double Unique) Sample(long captured, long presented, long workTicks, long duplicates)
        {
            var now = Stopwatch.GetTimestamp();
            var sec = (double)(now - _lastTicks) / Stopwatch.Frequency;
            var frames = captured - _lastCaptured;
            var unique = Math.Max(0, frames - (duplicates - _lastDuplicates));   // 겹친 장면은 처리하지 않는다 — 처리 시간은 실제 장면 한 장 기준
            var result = (
                sec > 0 ? frames / sec : 0,
                sec > 0 ? (presented - _lastPresented) / sec : 0,
                unique > 0 ? (workTicks - _lastWork) * 1000.0 / Stopwatch.Frequency / unique : 0,
                sec > 0 ? unique / sec : 0);
            (_lastCaptured, _lastPresented, _lastWork, _lastDuplicates, _lastTicks) = (captured, presented, workTicks, duplicates, now);
            return result;
        }
    }
}
