using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace CaptureViewer.Core.Render;

/// <summary>프레임 생성 상태 (OSD 용).</summary>
/// <param name="Wanted">켜 달라고 했나</param>
/// <param name="Active">실제로 돌고 있나</param>
/// <param name="Error">켜지 못한 이유</param>
/// <param name="AverageMs">보간(한 쌍 — FRUC 들이 동시에)에 걸린 시간 (최근 평균)</param>
/// <param name="Skipped">작업 스레드가 밀려 건너뛴 원본 수</param>
/// <param name="ConvertMs">변환 · 펜스 Signal · Flush 시간 (최근 평균)</param>
/// <param name="LateMs">출력 스레드가 정해진 시각보다 늦게 그린 정도 (최근 평균)</param>
/// <param name="Dropped">출력이 밀려 버린 장면 수 (따라잡으려고)</param>
/// <param name="Multiplier">지금 배수 (실제 장면 60 → 3 · 120 → 2)</param>
/// <param name="BaseFps">실제 장면 FPS (겹친 장면을 뺀 것)</param>
/// <param name="DelayMs">원본이 도착해서 화면에 나가기까지 (보간 여유 + 사이 장면들)</param>
/// <param name="Duplicates">앞 장면과 똑같아 건너뛴 프레임 수 (60fps 게임의 120Hz 신호 등)</param>
public sealed record FrameGenInfo(bool Wanted, bool Active, string? Error, double AverageMs, long Generated, long Repeated, long Skipped,
    double ConvertMs, double LateMs, long Dropped, int Multiplier, double BaseFps, double DelayMs, long Duplicates);

/// <summary>
/// 창 하나에 영상 프레임을 그린다 (D3D11 · Flip 스왑체인 · 기다릴 수 있는 스왑체인).
///
/// <b>경로</b>: YUV(NV12 · YUY2 · UYVY) → 원본 크기 RGBA 텍스처로 변환(<see cref="YuvToRgbaConverter"/> · 색 공식 · 범위 적용)
/// → 창 크기에 맞춰 그리기 → Present.
///
/// <b>프레임 생성(FRUC · 실제 장면 60 → 3배 · 120 → 2배 · <see cref="FrameGeneration"/>)을 끄면</b> 프레임이 도착한 캡처 스레드에서 바로 변환 · 그리기 ·
/// Present 한다 (대기열 없음 — 늦어지지 않게).
///
/// <b>켜면</b> 스레드가 셋이다:
///  - 캡처 스레드: 앞 장면과 똑같으면 버리고(겹친 장면), 아니면 NV12 를 미리 잡아 둔 버퍼로 복사(0.4ms)하고 바로 돌아간다 — FRUC Process 는 6ms 동안 부른 스레드를 붙잡아서,
///    캡처 스레드에서 돌리면 한 장 처리가 120fps 간격(8.33ms)을 넘어 입력이 113fps 로 떨어졌다(11-28).
///  - 작업 스레드: <see cref="FrameGenPipeline"/>(별도 D3D 장치 B)에서 변환 → FRUC 보간(FRUC 마다 전용 스레드 · 동시에).
///    밀리면 기다리던 원본을 최신으로 바꿔치운다(건너뜀).
///  - 출력 스레드: [사이 장면들 → 원본 N] 을 도착 시각 기준의 고른 칸에 내보낸다 — 실제 장면 60 이면 5.56ms 마다(180fps).
///    원본 N 은 보간 여유 + 사이 장면 수만큼 늦게 보인다. 장치 B 가 쓴 텍스처는 공유 펜스를 GPU 에서 기다린 뒤 그린다.
///
/// 화면용 장치(A)의 호출은 전부 <see cref="_gate"/> 안. Present 전에 스왑체인의 대기 객체를 lock 밖에서 기다린다 —
/// lock 을 쥔 채 Present 가 화면을 기다리면 다른 스레드가 막혔다.
///
/// VSync 는 끈다(Present(0)). 테어링을 허용하면 테두리 없는 전체 화면에서 DWM 을 건너뛴(independent flip) 출력이 된다.
///
/// 크기 맞추기 (11-27 · RECentral 과 나란히 비교 — 쌍선형 축소는 잔무늬가 반짝이는 점처럼 남았다):
/// 축소 = 화면 픽셀 하나가 덮는 영역을 n×n 쌍선형으로 집어 평균 · 확대 = Catmull-Rom · 1:1 = 쌍선형 한 번.
/// </summary>
public sealed class VideoRenderer : IDisposable
{
    private const Format BackBufferFormat = Format.B8G8R8A8_UNorm;
    private const uint BufferCount = 2;
    private const int DirectSlots = 2;   // 프레임 생성을 끈 경로의 RGBA 텍스처
    private const int CopyBuffers = 3;   // 캡처 → 작업 스레드로 넘기는 NV12 버퍼

    private readonly object _gate = new();
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11DeviceContext4 _context4;
    private readonly IDXGISwapChain1 _swapChain;
    private readonly IntPtr _frameWaitable;
    private readonly bool _tearing;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Buffer _params;
    private readonly OverlayRenderer _overlay;

    private ID3D11RenderTargetView? _rtv;
    private uint _width, _height;
    private uint _pendingWidth, _pendingHeight;

    // 프레임 생성을 끈 경로 (장치 A)
    private YuvToRgbaConverter? _converter;
    private (ID3D11Texture2D Texture, ID3D11RenderTargetView Rtv, ID3D11ShaderResourceView Srv)[] _direct = [];
    private int _directWidth, _directHeight;
    private long _directIndex;

    private ID3D11ShaderResourceView? _shown;   // 마지막으로 그린 것 (다시 그리기용)
    private int _shownWidth, _shownHeight;
    private bool _disposed;

    private long _presented;
    private long _workTicks;
    private long _lastSubmit;

    // ── 프레임 생성 ──
    private volatile bool _fgWanted;
    private volatile string? _fgError;
    private FrucFrameGenerator? _fruc;          // 작업 스레드만
    private string? _fgLoadError;
    private bool _fgLoadTried;
    private FrameGenPipeline? _pipeline;        // 작업 스레드만 만들고 없앤다
    private int _fgGeneration;                  // 파이프라인을 바꿀 때마다 올린다 — 옛 파이프라인 텍스처를 그리지 않게
    private double _fgAverageMs, _fgConvertMs;
    private long _fgGenerated, _fgRepeated, _fgSkipped;
    private readonly ManualResetEventSlim _fgReleased = new(true);
    private readonly FramePresenter _presenter;
    private readonly FrucWorker _worker;

    /// <summary>지금까지 Present 한 횟수 (표시 FPS 계산용).</summary>
    public long PresentedFrames => Interlocked.Read(ref _presented);

    /// <summary>앞 장면과 똑같은 프레임은 그리지 않는다 (기본 켬 · 프레임 생성을 끈 경로).</summary>
    public bool SkipDuplicates { get; set; } = true;

    /// <summary>
    /// 시험용: 8초마다 3초씩 Present 를 멈춘다 — 화면이 멈췄다가 다시 움직일 때 DWM 이 독립 플립으로 돌아오기까지 처음 몇 장이
    /// 합성으로 나가는지 재려고(게임에서 완전히 멈춘 화면을 만들기 어렵다). 평소엔 꺼짐.
    /// </summary>
    public bool PauseTest { get; set; }
    private readonly long _pauseTestOrigin = Stopwatch.GetTimestamp();

    /// <summary>앞 장면과 똑같아 그리지 않은 프레임 수 (입력 - 이것 = 실제 장면).</summary>
    public long DuplicateFrames => Interlocked.Read(ref _duplicates);

    // 겹친 장면 거르기 (캡처 스레드만)
    private long _duplicates;
    private IntPtr _prevFrame;
    private int _prevCapacity, _prevLength;
    private bool _prevValid;

    /// <summary>원본 한 장 처리(끄면 변환 · 그리기, 켜면 변환 · 보간)에 걸린 시간 누계 (Stopwatch 틱).</summary>
    public long WorkTicks => Interlocked.Read(ref _workTicks);

    public bool TearingSupported => _tearing;

    // 작업 스레드도 읽으므로 통째로 바꿔 끼우는 상자에 담는다 (record struct 는 volatile 로 둘 수 없다)
    private sealed record ColorBox(ColorOptions Value);
    private ColorBox _color = new(new ColorOptions());
    private ColorOptions CurrentColor => Volatile.Read(ref _color).Value;

    /// <summary>색 변환 공식 · 범위 (다음 프레임부터).</summary>
    public ColorOptions Color
    {
        get => CurrentColor;
        set
        {
            Volatile.Write(ref _color, new ColorBox(value));
            lock (_gate)
            {
                if (_converter is not null) _converter.Color = value;
            }
        }
    }

    /// <summary>프레임 생성 켜기 · 끄기 (FRUC · 배수는 실제 장면 FPS 로 정한다). 실제로 만들고 없애는 일은 작업 스레드가 한다.</summary>
    public bool FrameGeneration
    {
        get => _fgWanted;
        set
        {
            if (value == _fgWanted) return;
            if (value) _fgError = null;
            _fgWanted = value;
            if (!value)
            {
                _presenter.Clear();
                _worker.RequestRelease();
            }
        }
    }

    public FrameGenInfo FrameGenStatus =>
        new(_fgWanted, _pipeline is not null && _fgWanted, _fgError ?? (_fgWanted ? _fgLoadError : null),
            _fgAverageMs, Interlocked.Read(ref _fgGenerated), Interlocked.Read(ref _fgRepeated), Interlocked.Read(ref _fgSkipped), _fgConvertMs,
            _fgLateMs, Interlocked.Read(ref _fgDropped), _fgMultiplier,
            _uniqueIntervalTicks > 0 ? Stopwatch.Frequency / _uniqueIntervalTicks : 0, _fgDelayMs, Interlocked.Read(ref _duplicates));

    private double _fgLateMs;
    private long _fgDropped;
    private volatile int _fgMultiplier = 2;
    private double _fgDelayMs;
    private double _uniqueIntervalTicks;        // 실제 장면 간격 (지수 평균 · 캡처 스레드가 쓴다)
    private long _lastUniqueArrival;
    private long _lastProcessedArrival;          // 작업 스레드
    private readonly double[] _readyLagMs = new double[120];   // 도착 → 보간 끝 (작업 스레드 · 출력 여유를 정한다)
    private int _readyLagCount;

    private static double Ema(double avg, double x) => avg == 0 ? x : avg * 0.95 + x * 0.05;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderParams
    {
        public System.Numerics.Vector2 TexSize;   // 원본 크기
        public System.Numerics.Vector2 Scale;     // 화면 픽셀 하나 = 텍셀 몇 개 (가로 · 세로)
        public int Mode;                          // 0 = 1:1 · 1 = 축소 · 2 = 확대
        public int Pad0, Pad1, Pad2;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint ms);

    /// <param name="fontFile">OSD 글꼴 파일 (null · 없음이면 시스템 글꼴)</param>
    public VideoRenderer(IntPtr hwnd, int width, int height, string? fontFile = null)
    {
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        factory.EnumAdapters1(0, out var adapter).CheckError();
        using (adapter)
        {
            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out _device!, out _context!).CheckError();
        }
        _context4 = _context.QueryInterface<ID3D11DeviceContext4>();
        using (var factory5 = factory.QueryInterfaceOrNull<IDXGIFactory5>())
        {
            _tearing = factory5 is not null && factory5.PresentAllowTearing;
        }

        _width = (uint)Math.Max(1, width);
        _height = (uint)Math.Max(1, height);
        var desc = new SwapChainDescription1
        {
            Width = _width,
            Height = _height,
            Format = BackBufferFormat,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = BufferCount,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapFlags,
        };
        _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, desc, null, null);
        using (var swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>())
        {
            swapChain2.MaximumFrameLatency = 1;   // 화면에 나가기를 기다리는 프레임은 하나만
            _frameWaitable = swapChain2.FrameLatencyWaitableObject;
        }
        // Alt+Enter 는 창이 직접 처리한다 (DXGI 의 배타적 전체 화면은 쓰지 않는다)
        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter).CheckError();

        _vs = _device.CreateVertexShader(Compile("VS", "vs_5_0"));
        _ps = _device.CreatePixelShader(Compile("PS", "ps_5_0"));
        _sampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        });
        _params = _device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<ShaderParams>(), BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0));

        _overlay = new OverlayRenderer(_device, fontFile);
        CreateTarget();
        _presenter = new FramePresenter(this);
        _worker = new FrucWorker(this);
    }

    // ══════════════════ OSD ══════════════════

    /// <summary>상태 패널 (null = 끔). 자주 바꾸지 않는다 — 바꿀 때마다 글자 배치를 새로 만든다(1초에 한 번 정도).</summary>
    public void SetOverlayRows(IReadOnlyList<OverlayRow>? rows)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _overlay.SetRows(rows);
            RedrawIfIdleLocked();
        }
    }

    /// <summary>화면 위쪽 가운데에 잠깐 뜨는 알림 (색 설정 · 프레임 생성 등).</summary>
    public void ShowToast(string text, double seconds = 1.5)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _overlay.ShowToast(text, seconds);
            RedrawIfIdleLocked();
        }
    }

    /// <summary>아래쪽 가운데 볼륨 게이지 (TV 처럼).</summary>
    public void ShowVolume(int percent, bool muted, double seconds = 2.0)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _overlay.ShowVolume(percent, muted, seconds);
            RedrawIfIdleLocked();
        }
    }

    /// <summary>오른쪽 위 녹화 표시 (null = 숨김).</summary>
    public void SetBadge(string? text)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _overlay.SetBadge(text);
            RedrawIfIdleLocked();
        }
    }

    /// <summary>오른쪽 위 창 버튼 (null = 숨김 · UI 스레드).</summary>
    public void SetCaption(CaptionButtons? caption)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _overlay.SetCaption(caption);
            RedrawIfIdleLocked();
        }
    }

    /// <summary>OSD 가 실제로 쓰는 글꼴.</summary>
    public string OverlayFont
    {
        get { lock (_gate) return _overlay.FontFamilyName; }
    }

    /// <summary>글자 배율 = 모니터 DPI / 96.</summary>
    public float UiScale
    {
        set
        {
            lock (_gate)
            {
                if (_disposed) return;
                _overlay.Scale = value;
                RedrawIfIdleLocked();
            }
        }
    }

    /// <summary>
    /// 프레임이 안 오고 있을 때만 다시 그린다 (신호 없음 · 일시 정지). 프레임이 오는 중이면 다음 프레임이 어차피 그린다 —
    /// 그 사이에 Present 를 끼워 넣으면 화면 갱신 간격이 흐트러진다. UI 타이머가 불러 알림이 사라지게도 한다.
    /// </summary>
    public void RedrawIfIdle()
    {
        lock (_gate)
        {
            if (!_disposed) RedrawIfIdleLocked();
        }
    }

    private void RedrawIfIdleLocked()
    {
        if (Stopwatch.GetTimestamp() - _lastSubmit > Stopwatch.Frequency / 10) DrawAndPresent(_shown, _shownWidth, _shownHeight);
    }

    // ══════════════════ 창 ══════════════════

    private SwapChainFlags SwapFlags =>
        SwapChainFlags.FrameLatencyWaitableObject | (_tearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None);

    private static byte[] Compile(string entry, string profile) =>
        Compiler.Compile(Shaders.Display, entry, "display.hlsl", profile, ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();

    /// <summary>창 크기가 바뀌었다 (UI 스레드). 실제 ResizeBuffers 는 다음 그리기에서 한다.</summary>
    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;   // 최소화
        lock (_gate)
        {
            _pendingWidth = (uint)width;
            _pendingHeight = (uint)height;
        }
    }

    /// <summary>마지막 프레임으로 다시 그린다 (UI 스레드 · 크기 변경 · 신호 없음).</summary>
    public void Redraw()
    {
        lock (_gate)
        {
            if (!_disposed) DrawAndPresent(_shown, _shownWidth, _shownHeight);
        }
    }

    /// <summary>스왑체인이 새 프레임을 받을 수 있을 때까지 (lock 밖에서) 기다린다.</summary>
    private void WaitForFrameSlot(uint timeoutMs) => WaitForSingleObject(_frameWaitable, timeoutMs);

    // ══════════════════ 프레임 ══════════════════

    /// <summary>
    /// 프레임 하나 (캡처 스레드). data 는 이 호출 안에서만 읽는다.
    /// 프레임 생성(FRUC)은 NV12 만 받는다 — 다른 배치면 켜 있어도 원래 경로로 그린다.
    /// </summary>
    public void SubmitFrame(IntPtr data, int length, int width, int height, YuvLayout layout)
    {
        var start = Stopwatch.GetTimestamp();

        var stride = YuvLayouts.Stride(layout, length, width, height);
        if (stride == 0 || _disposed) return;

        if (_fgWanted && _fgError is null && layout == YuvLayout.Nv12)
        {
            _prevValid = false;   // 끄고 돌아왔을 때 첫 장면은 무조건 그린다
            _worker.Submit(data, length, stride, width, height, start);
            return;   // 작업 시간 · 겹친 장면은 작업 스레드 쪽이 센다
        }

        if (PauseTest && (start - _pauseTestOrigin) % (Stopwatch.Frequency * 8) < Stopwatch.Frequency * 3)
            return;   // 시험: 화면이 멈춘 것처럼 3초 동안 그리지 않는다
        if (SkipDuplicates && IsSameAsPrevious(data, length, stride, height))
        {
            Interlocked.Increment(ref _duplicates);
            return;
        }
        _lastSubmit = start;

        WaitForFrameSlot(10);
        lock (_gate)
        {
            if (_disposed) return;
            EnsureDirectTextures(width, height, layout);
            var slot = _direct[_directIndex++ % DirectSlots];
            _converter!.Convert(_context, data, stride, slot.Rtv);
            DrawAndPresent(slot.Srv, width, height);
        }
        Interlocked.Add(ref _workTicks, Stopwatch.GetTimestamp() - start);
        RememberFrame(data, length);   // Present 뒤에 — 복사(5.5MB · 약 0.3ms)가 화면에 나가는 시각을 늦추지 않게
    }

    /// <summary>
    /// 바로 앞에 그린 장면과 바이트까지 같은가 (캡처 스레드). 60fps 게임도 HDMI 신호가 120 이면 같은 장면이 두 번씩 온다 —
    /// 그것까지 Present 하면 우리 창에 Lossless Scaling 을 걸었을 때 LS 가 기준을 120 으로 잡고(표시 "120 / 225") 같은 장면 사이까지
    /// 보간해 RECentral + LS("60 / 225")보다 덜 부드러웠다(11-29). 같은 그림을 한 번 덜 그릴 뿐이라 지연은 늘지 않는다.
    /// 먼저 화면 전체에 고르게 퍼진 밝기 줄 64개만 본다 — 다른 장면은 거의 여기서 바로 갈린다(위쪽 하늘 · HUD 처럼 안 바뀌는 곳부터
    /// 차례로 비교하면 한참 걸릴 수 있다). 64줄이 다 같을 때만 전체(1440p NV12 5.5MB)를 끝까지 비교한다 — 같은 장면은 어차피 그리지 않으니
    /// 오래 걸려도 화면이 늦어지지 않는다.
    /// </summary>
    private unsafe bool IsSameAsPrevious(IntPtr data, int length, int stride, int height)
    {
        if (!_prevValid || _prevLength != length) return false;
        var a = (byte*)data;
        var b = (byte*)_prevFrame;
        const int Probes = 64;
        for (var k = 0; k < Probes; k++)
        {
            var y = (2 * k + 1) * height / (2 * Probes);
            if (!new ReadOnlySpan<byte>(a + (long)y * stride, stride).SequenceEqual(new ReadOnlySpan<byte>(b + (long)y * stride, stride)))
                return false;
        }
        return new ReadOnlySpan<byte>(a, length).SequenceEqual(new ReadOnlySpan<byte>(b, length));
    }

    private unsafe void RememberFrame(IntPtr data, int length)
    {
        if (_prevCapacity < length)
        {
            if (_prevFrame != IntPtr.Zero) NativeMemory.Free((void*)_prevFrame);
            _prevFrame = (IntPtr)NativeMemory.Alloc((nuint)length);
            _prevCapacity = length;
        }
        System.Buffer.MemoryCopy((void*)data, (void*)_prevFrame, _prevCapacity, length);
        _prevLength = length;
        _prevValid = true;
    }

    private void EnsureDirectTextures(int width, int height, YuvLayout layout)
    {
        if (_converter is not null && width == _directWidth && height == _directHeight && _converter.Layout == layout) return;
        if (_direct.Any(d => ReferenceEquals(d.Srv, _shown))) _shown = null;
        ReleaseDirectTextures();
        var desc = new Texture2DDescription(Format.R8G8B8A8_UNorm, (uint)width, (uint)height, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource);
        _direct = Enumerable.Range(0, DirectSlots).Select(_ =>
        {
            var t = _device.CreateTexture2D(desc);
            return (t, _device.CreateRenderTargetView(t), _device.CreateShaderResourceView(t));
        }).ToArray();
        _converter = new YuvToRgbaConverter(_device, width, height, layout) { Color = CurrentColor };
        _directWidth = width;
        _directHeight = height;
    }

    private void ReleaseDirectTextures()
    {
        foreach (var (t, rtv, srv) in _direct)
        {
            srv.Dispose();
            rtv.Dispose();
            t.Dispose();
        }
        _direct = [];
        _converter?.Dispose();
        _converter = null;
    }

    /// <summary>캡처 스레드: 겹치지 않은 장면이 왔다 — 실제 장면 간격을 잰다 (긴 정지는 빼고).</summary>
    private void NoteUniqueArrival(long arrival)
    {
        if (_lastUniqueArrival != 0)
        {
            var dt = arrival - _lastUniqueArrival;
            if (dt < Stopwatch.Frequency / 20)   // 50ms 넘는 틈은 정지 · 로딩 — 간격 평균에 넣지 않는다
                _uniqueIntervalTicks = _uniqueIntervalTicks == 0 ? dt : _uniqueIntervalTicks * 0.95 + dt * 0.05;
        }
        _lastUniqueArrival = arrival;
    }

    /// <summary>
    /// 작업 스레드: 장치 B 에서 변환 → FRUC 보간 → 출력 대기열. 버퍼는 이 호출 안에서만 읽는다.
    ///
    /// <b>출력 시각은 도착 시각 기준</b>: 도착 A 의 장면이면 사이 장면들을 A + 여유, A + 여유 + 칸, … 에, 원본을 그 다음 칸에 낸다
    /// (칸 = 실제 장면 간격 / 배수). 도착 간격은 고르므로(60fps 면 16.67ms) 출력 간격도 고르다 — 보간이 끝난 시각 기준이면
    /// 보간 시간의 흔들림(6 ~ 7ms)이 그대로 화면 간격이 됐다. 여유 = 최근 120장 (도착 → 보간 끝)의 97% 값 + 0.5ms.
    /// </summary>
    private void ProcessOnWorker(IntPtr data, int stride, int width, int height, long arrival)
    {
        var start = Stopwatch.GetTimestamp();
        if (!EnsurePipeline(width, height)) return;
        var pipe = _pipeline!;
        pipe.Color = CurrentColor;

        // 배수: 실제 장면이 60 근처면 3배(180 · 225 제한 안), 120 근처면 2배 — 경계에서 오락가락하지 않게 틈을 둔다
        var interval = _uniqueIntervalTicks > 0 ? _uniqueIntervalTicks : Stopwatch.Frequency / 120.0;
        var intervalMs = interval * 1000.0 / Stopwatch.Frequency;
        var mult = _fgMultiplier;
        if (mult == 2 && intervalMs > 13.5) mult = 3;
        else if (mult == 3 && intervalMs < 11.5) mult = 2;
        _fgMultiplier = mult;

        // 앞 장면과의 틈이 실제 간격보다 한참 길면(정지 뒤 · 건너뜀) 사이를 만들지 않는다 — 1초 떨어진 두 장의 중간은 엉뚱하다
        var gap = _lastProcessedArrival == 0 ? long.MaxValue : arrival - _lastProcessedArrival;
        _lastProcessedArrival = arrival;
        var interpolate = gap < interval * 1.5;

        var r = pipe.Process(data, stride, mult, interpolate);
        var now = Stopwatch.GetTimestamp();
        Interlocked.Add(ref _workTicks, now - start);
        _fgConvertMs = Ema(_fgConvertMs, r.ConvertMs);
        var gen = Volatile.Read(ref _fgGeneration);

        if (r.Error is not null)
        {
            _fgError = r.Error;
            _presenter.Enqueue(new PresentJob(r.Input.Srv, r.Input.FenceA, r.Input.FenceValue, now, width, height, gen));
            return;
        }
        if (r.Interpolated.Count == 0)
        {
            _presenter.Enqueue(new PresentJob(r.Input.Srv, r.Input.FenceA, r.Input.FenceValue, now, width, height, gen));   // 원본만
            return;
        }
        _fgAverageMs = Ema(_fgAverageMs, r.InterpolateMs);
        if (r.Repeated) Interlocked.Increment(ref _fgRepeated);
        else Interlocked.Increment(ref _fgGenerated);

        // 여유: 도착 → 보간 끝의 최근 97% 값 + 0.5ms (실제 간격을 넘지 않게)
        _readyLagMs[_readyLagCount++ % _readyLagMs.Length] = (now - arrival) * 1000.0 / Stopwatch.Frequency;
        var lags = _readyLagMs.Take(Math.Min(_readyLagCount, _readyLagMs.Length)).Order().ToArray();
        var budgetMs = Math.Min(lags[(int)(lags.Length * 0.97)] + 0.5, intervalMs);
        var step = interval / mult;
        var first = arrival + (long)(budgetMs * Stopwatch.Frequency / 1000.0);
        for (var k = 0; k < r.Interpolated.Count; k++)
        {
            var f = r.Interpolated[k];
            _presenter.Enqueue(new PresentJob(f.Srv, f.FenceA, f.FenceValue, first + (long)(k * step), width, height, gen));
        }
        var originalDue = first + (long)(r.Interpolated.Count * step);
        _presenter.Enqueue(new PresentJob(r.Input.Srv, r.Input.FenceA, r.Input.FenceValue, originalDue, width, height, gen));
        _fgDelayMs = Ema(_fgDelayMs, (originalDue - arrival) * 1000.0 / Stopwatch.Frequency);
    }

    /// <summary>파이프라인을 쓸 수 있게 한다 (작업 스레드). 크기가 바뀌었으면 다시 만든다.</summary>
    private bool EnsurePipeline(int width, int height)
    {
        if (_pipeline is not null && _pipeline.Width == width && _pipeline.Height == height) return true;
        ReleasePipelineOnWorker();
        if (!_fgWanted || _fgError is not null) return false;

        if (_fruc is null)
        {
            if (_fgLoadTried) return false;
            _fgLoadTried = true;
            _fruc = FrucFrameGenerator.TryLoad(AppContext.BaseDirectory, out _fgLoadError);
            if (_fruc is null) return false;
        }
        _pipeline = FrameGenPipeline.Create(_device, _fruc, width, height, CurrentColor, out var error);
        if (_pipeline is null)
        {
            _fgError = error;
            return false;
        }
        _fgReleased.Reset();
        return true;
    }

    /// <summary>파이프라인 · FRUC 를 없앤다 (작업 스레드에서만). 출력 스레드가 옛 텍스처를 그리지 않게 세대를 올린다.</summary>
    private void ReleasePipelineOnWorker()
    {
        var pipe = _pipeline;
        if (pipe is not null)
        {
            lock (_gate)
            {
                Interlocked.Increment(ref _fgGeneration);
                _presenter.Clear();
                if (pipe.AllSrvA.Any(s => ReferenceEquals(s, _shown)))
                    _shown = null;
            }
            pipe.Dispose();
            _pipeline = null;
        }
        _fgReleased.Set();
    }

    /// <summary>출력 스레드가 부른다 — 정해진 시각에 한 장 그리기 (화면 자리는 출력 스레드가 먼저 받아 둔다).</summary>
    private void PresentQueued(PresentJob job)
    {
        lock (_gate)
        {
            if (_disposed || job.Generation != Volatile.Read(ref _fgGeneration)) return;   // 이미 없앤 파이프라인의 장면
            _context4.Wait(job.Fence, job.FenceValue);   // 장치 B(변환 · CUDA)가 다 쓴 뒤에 그린다
            DrawAndPresent(job.Source, job.Width, job.Height);
        }
    }

    /// <summary>프레임 생성을 내려놓는다 — 닫기 전에 부른다(UI 스레드). 작업 스레드가 FRUC 를 없앨 때까지 기다린다.</summary>
    public void ShutdownFrameGeneration(TimeSpan timeout)
    {
        FrameGeneration = false;
        _fgReleased.Wait(timeout);
        _worker.Stop();
        _presenter.Stop();
    }

    // ══════════════════ 그리기 ══════════════════

    /// <summary>source(원본 크기 RGBA)를 창에 맞춰 그리고 OSD 를 얹어 Present 한다. lock 안에서만.</summary>
    private void DrawAndPresent(ID3D11ShaderResourceView? source, int videoWidth, int videoHeight)
    {
        if (_pendingWidth != 0 && (_pendingWidth != _width || _pendingHeight != _height))
        {
            _context.OMSetRenderTargets((ID3D11RenderTargetView?)null!, null);
            _overlay.DetachTarget();   // 버퍼를 쥔 쪽이 하나라도 남으면 ResizeBuffers 가 실패한다
            _rtv?.Dispose();
            _rtv = null;
            _context.Flush();
            _swapChain.ResizeBuffers(BufferCount, _pendingWidth, _pendingHeight, BackBufferFormat, SwapFlags).CheckError();
            _width = _pendingWidth;
            _height = _pendingHeight;
            CreateTarget();
        }

        // Direct2D · 변환기가 같은 장치에서 상태를 바꿔 두므로 매번 처음부터 건다
        _context.ClearState();
        _context.OMSetRenderTargets(_rtv!, null);
        _context.ClearRenderTargetView(_rtv!, new Color4(0f, 0f, 0f, 1f));

        if (source is not null && videoWidth > 0 && videoHeight > 0)
        {
            var viewport = FitViewport(videoWidth, videoHeight);
            var p = BuildParams(viewport, videoWidth, videoHeight);
            _context.UpdateSubresource(in p, _params);
            _context.RSSetViewport(viewport);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vs);
            _context.PSSetShader(_ps);
            _context.PSSetConstantBuffer(0, _params);
            _context.PSSetShaderResource(0, source);
            _context.PSSetSampler(0, _sampler);
            _context.Draw(3, 0);
        }
        (_shown, _shownWidth, _shownHeight) = (source, videoWidth, videoHeight);

        _overlay.Draw(_width, _height);

        var result = _swapChain.Present(0, _tearing ? PresentFlags.AllowTearing : PresentFlags.None);
        if (result.Success) Interlocked.Increment(ref _presented);
    }

    private static ShaderParams BuildParams(Viewport viewport, int videoWidth, int videoHeight)
    {
        var sx = videoWidth / Math.Max(1f, viewport.Width);
        var sy = videoHeight / Math.Max(1f, viewport.Height);
        // 1% 안쪽은 1:1 로 본다 (반올림으로 한두 픽셀 어긋난 것까지 다시 거르지 않게)
        var mode = sx > 1.01f || sy > 1.01f ? 1 : sx < 0.99f || sy < 0.99f ? 2 : 0;
        return new ShaderParams
        {
            TexSize = new(videoWidth, videoHeight),
            Scale = new(sx, sy),
            Mode = mode,
        };
    }

    /// <summary>영상 비율을 지키며 창 안에 맞춘다 (남는 곳은 검게).</summary>
    private Viewport FitViewport(int videoWidth, int videoHeight)
    {
        float w = _width, h = _height;
        var videoAspect = (float)videoWidth / videoHeight;
        if (w / h > videoAspect)
        {
            var vw = h * videoAspect;
            return new Viewport(MathF.Round((w - vw) / 2), 0, MathF.Round(vw), h);
        }
        var vh = w / videoAspect;
        return new Viewport(0, MathF.Round((h - vh) / 2), w, MathF.Round(vh));
    }

    private void CreateTarget()
    {
        using (var back = _swapChain.GetBuffer<ID3D11Texture2D>(0))
        {
            _rtv = _device.CreateRenderTargetView(back);
        }
        _overlay.AttachTarget(_swapChain);
    }

    public void Dispose()
    {
        _worker.Stop();     // 작업 스레드가 끝나며 파이프라인 · FRUC 를 정리한다
        _presenter.Stop();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _context.ClearState();
            _overlay.Dispose();
            ReleaseDirectTextures();
            _rtv?.Dispose();
            _sampler.Dispose();
            _params.Dispose();
            _ps.Dispose();
            _vs.Dispose();
            _swapChain.Dispose();
            _context4.Dispose();
            _context.Dispose();
            _device.Dispose();
        }
        _worker.Dispose();
        _presenter.Dispose();
        FreePreviousFrame();   // 캡처가 먼저 멈춘 뒤라 캡처 스레드와 겹치지 않는다
    }

    private unsafe void FreePreviousFrame()
    {
        if (_prevFrame == IntPtr.Zero) return;
        NativeMemory.Free((void*)_prevFrame);
        _prevFrame = IntPtr.Zero;
        _prevValid = false;
    }

    // ══════════════════ 작업 스레드 · 출력 스레드 ══════════════════

    /// <param name="Source">그릴 RGBA (장치 A 에서 연 공유 텍스처)</param>
    /// <param name="Fence">장치 A 에서 연 공유 펜스 — GPU 가 <paramref name="FenceValue"/> 까지 기다린 뒤 그린다</param>
    /// <param name="Due">이 Stopwatch 시각에 그린다</param>
    /// <param name="Generation">만든 파이프라인 세대 (바뀌었으면 버린다)</param>
    private sealed record PresentJob(ID3D11ShaderResourceView Source, ID3D11Fence Fence, ulong FenceValue, long Due,
        int Width, int Height, int Generation);

    /// <summary>
    /// 프레임 생성 작업 스레드. 캡처 스레드가 넘긴 NV12 를 미리 잡아 둔 버퍼(<see cref="CopyBuffers"/>개)에 복사해 두고,
    /// 이 스레드가 하나씩 변환 · 보간한다. 대기는 한 칸 — 밀리면 기다리던 원본을 최신으로 바꿔치운다(건너뜀).
    /// 파이프라인(장치 B · FRUC)을 만들고 · 쓰고 · 없애는 일은 모두 이 스레드에서만 한다.
    /// </summary>
    private sealed unsafe class FrucWorker : IDisposable
    {
        private sealed class Buffer
        {
            public IntPtr Data;
            public int Capacity, Length, Stride, Width, Height;
            public long Arrival;
        }

        private readonly VideoRenderer _owner;
        private readonly ConcurrentQueue<Buffer> _free = new();
        private readonly object _pendingGate = new();
        private Buffer? _pending;
        private Buffer? _lastSubmitted;   // 캡처 스레드만
        private volatile bool _releaseRequested;
        private readonly AutoResetEvent _wake = new(false);
        private readonly Thread _thread;
        private volatile bool _stop;
        private readonly List<Buffer> _all = [];

        public FrucWorker(VideoRenderer owner)
        {
            _owner = owner;
            for (var i = 0; i < CopyBuffers; i++)
            {
                var b = new Buffer();
                _all.Add(b);
                _free.Enqueue(b);
            }
            _thread = new Thread(Run) { IsBackground = true, Name = "프레임 생성", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        /// <summary>
        /// 캡처 스레드: 복사해 두고 바로 돌아간다. 바로 앞에 넘긴 것과 바이트까지 같으면 넘기지 않는다 —
        /// 60fps 게임도 HDMI 신호가 120Hz 면 같은 장면이 두 번씩 온다(11-28 실측: 실제 장면 마다 정확히 2번).
        /// 겹친 장면끼리 보간하면 아무것도 안 움직이는 장면이 끼어 움직임이 고르지 않고, FRUC 가이드도 같은 프레임을 넣지 말라고 한다.
        /// (비교 대상 버퍼는 이 스레드만 쓰므로 그대로 읽어도 된다 — 작업 스레드는 읽기만 한다)
        /// </summary>
        public void Submit(IntPtr data, int length, int stride, int width, int height, long arrival)
        {
            if (_stop) return;
            var last = _lastSubmitted;
            if (last is not null && last.Length == length && last.Width == width &&
                new ReadOnlySpan<byte>((void*)data, length).SequenceEqual(new ReadOnlySpan<byte>((void*)last.Data, length)))
            {
                Interlocked.Increment(ref _owner._duplicates);
                return;
            }
            _owner.NoteUniqueArrival(arrival);
            _owner._lastSubmit = arrival;   // 화면이 멈춰 겹친 장면만 오면 OSD 를 따로 다시 그리게
            if (!_free.TryDequeue(out var b))
            {
                Interlocked.Increment(ref _owner._fgSkipped);
                _lastSubmitted = null;   // 비교할 사본이 없다 — 다음 것은 그냥 넘긴다
                return;
            }
            if (b.Capacity < length)
            {
                if (b.Data != IntPtr.Zero) NativeMemory.Free((void*)b.Data);
                b.Data = (IntPtr)NativeMemory.Alloc((nuint)length);
                b.Capacity = length;
            }
            System.Buffer.MemoryCopy((void*)data, (void*)b.Data, b.Capacity, length);
            (b.Length, b.Stride, b.Width, b.Height, b.Arrival) = (length, stride, width, height, arrival);
            _lastSubmitted = b;

            Buffer? dropped;
            lock (_pendingGate)
            {
                dropped = _pending;
                _pending = b;
            }
            if (dropped is not null)
            {
                Interlocked.Increment(ref _owner._fgSkipped);
                _free.Enqueue(dropped);
            }
            _wake.Set();
        }

        /// <summary>파이프라인을 내려놓아 달라 (끄기 · 닫기).</summary>
        public void RequestRelease()
        {
            _releaseRequested = true;
            _wake.Set();
        }

        private void Run()
        {
            while (!_stop)
            {
                _wake.WaitOne(100);
                if (_releaseRequested)
                {
                    _releaseRequested = false;
                    _owner.ReleasePipelineOnWorker();
                }
                Buffer? b;
                lock (_pendingGate)
                {
                    b = _pending;
                    _pending = null;
                }
                if (b is null) continue;
                try
                {
                    if (_owner._fgWanted) _owner.ProcessOnWorker(b.Data, b.Stride, b.Width, b.Height, b.Arrival);
                }
                catch (Exception ex)
                {
                    _owner._fgError = ex.Message;
                }
                finally
                {
                    _free.Enqueue(b);
                }
            }
            _owner.ReleasePipelineOnWorker();   // 스레드가 끝나기 전에 FRUC 를 이 스레드에서 정리
        }

        public void Stop()
        {
            if (_stop) return;
            _stop = true;
            _wake.Set();
            if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(1000);
        }

        public void Dispose()
        {
            Stop();
            foreach (var b in _all)
                if (b.Data != IntPtr.Zero) NativeMemory.Free((void*)b.Data);
            _wake.Dispose();
        }
    }

    /// <summary>
    /// 프레임 생성 중에만 쓰는 출력 스레드 — 대기열의 장면을 정해진 시각에 그린다.
    /// 작업 스레드가 원본 N 을 반 간격 뒤에 내려고 기다리면 다음 원본의 보간을 제때 시작할 수 없어서 따로 둔다.
    ///
    /// <b>밀리면 버린다</b>: 239Hz 모니터에 240fps 를 내면 Present 가 화면 주기에 걸려 초당 225장 정도만 나갔다(11-28 ·
    /// 창 · 전체 화면 모두). 그대로 두면 대기열이 쌓여 지연이 끝없이 는다 — 다음 장면이 이미 기다리는데 지금 장면의 시각이
    /// 지났으면 지금 장면을 버리고 따라잡는다.
    /// </summary>
    private sealed class FramePresenter : IDisposable
    {
        private readonly VideoRenderer _owner;
        private readonly ConcurrentQueue<PresentJob> _queue = new();   // 다음 장면을 들여다봐야 해서(TryPeek) 직접 깨운다
        private readonly AutoResetEvent _wake = new(false);
        private readonly PreciseTimer _timer = new();
        private readonly Thread _thread;
        private volatile bool _stop;

        public FramePresenter(VideoRenderer owner)
        {
            _owner = owner;
            _thread = new Thread(Run) { IsBackground = true, Name = "프레임 출력", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public void Enqueue(PresentJob job)
        {
            if (_stop) return;
            _queue.Enqueue(job);
            _wake.Set();
        }

        public void Clear()
        {
            while (_queue.TryDequeue(out _)) { }
        }

        private void Run()
        {
            var haveSlot = false;   // 화면 자리(대기 가능한 스왑체인 신호)는 한 번 받으면 Present 할 때까지 들고 있는다 — 다시 기다리면 한 주기를 잃는다
            while (!_stop)
            {
                if (!_queue.TryDequeue(out var job))
                {
                    _wake.WaitOne(100);
                    continue;
                }
                _timer.WaitUntil(job.Due);
                if (!haveSlot)
                {
                    _owner.WaitForFrameSlot(20);
                    haveSlot = true;
                }
                // 자리를 기다리는 사이 다음 장면의 시각이 왔으면 이 장면은 늦었다 — 버리고 새 장면을 낸다
                if (_queue.TryPeek(out var next) && Stopwatch.GetTimestamp() >= next.Due)
                {
                    Interlocked.Increment(ref _owner._fgDropped);
                    continue;
                }
                _owner.PresentQueued(job);
                haveSlot = false;
                var late = (Stopwatch.GetTimestamp() - job.Due) * 1000.0 / Stopwatch.Frequency;
                _owner._fgLateMs = Ema(_owner._fgLateMs, late);
            }
        }

        public void Stop()
        {
            if (_stop) return;
            _stop = true;
            _wake.Set();
            if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(500);
        }

        public void Dispose()
        {
            Stop();
            _timer.Dispose();
            _wake.Dispose();
        }
    }
}

/// <summary>
/// HLSL 소스. <b>ASCII 만 쓴다</b> — Compiler.Compile(string) 이 글자 수만큼만 넘겨서 한글(UTF-8 다바이트)이 있으면
/// 소스 끝이 잘려 "unexpected end of file" 이 난다 (11-27).
/// </summary>
internal static class Shaders
{
    public const string Display = """
        Texture2D<float4> tex  : register(t0);
        SamplerState      samp : register(s0);

        cbuffer Params : register(b0)
        {
            float2 texSize;   // source size in texels
            float2 scale;     // texels per screen pixel (x, y)
            int    mode;      // 0 = 1:1, 1 = downscale, 2 = upscale
        };

        struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        // one full-screen triangle, no vertex buffer
        VSOut VS(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.uv = uv;
            o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        // Catmull-Rom with 9 bilinear taps (used when upscaling)
        float3 CatmullRom(float2 uv)
        {
            float2 p  = uv * texSize;
            float2 t1 = floor(p - 0.5) + 0.5;
            float2 f  = p - t1;
            float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
            float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
            float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
            float2 w3 = f * f * (-0.5 + 0.5 * f);
            float2 w12 = w1 + w2;
            float2 t0  = (t1 - 1.0) / texSize;
            float2 t3  = (t1 + 2.0) / texSize;
            float2 t12 = (t1 + w2 / w12) / texSize;
            float3 r = 0;
            r += tex.SampleLevel(samp, float2(t0.x,  t0.y),  0).rgb * w0.x  * w0.y;
            r += tex.SampleLevel(samp, float2(t12.x, t0.y),  0).rgb * w12.x * w0.y;
            r += tex.SampleLevel(samp, float2(t3.x,  t0.y),  0).rgb * w3.x  * w0.y;
            r += tex.SampleLevel(samp, float2(t0.x,  t12.y), 0).rgb * w0.x  * w12.y;
            r += tex.SampleLevel(samp, float2(t12.x, t12.y), 0).rgb * w12.x * w12.y;
            r += tex.SampleLevel(samp, float2(t3.x,  t12.y), 0).rgb * w3.x  * w12.y;
            r += tex.SampleLevel(samp, float2(t0.x,  t3.y),  0).rgb * w0.x  * w3.y;
            r += tex.SampleLevel(samp, float2(t12.x, t3.y),  0).rgb * w12.x * w3.y;
            r += tex.SampleLevel(samp, float2(t3.x,  t3.y),  0).rgb * w3.x  * w3.y;
            return r;
        }

        float4 PS(VSOut i) : SV_Target
        {
            float3 c;
            if (mode == 1)
            {
                // downscale: average n x n bilinear taps spread over the pixel footprint
                int2   n = clamp((int2)ceil(scale), 1, 8);
                float2 footprint = scale / texSize;
                c = 0;
                for (int ty = 0; ty < n.y; ty++)
                for (int tx = 0; tx < n.x; tx++)
                {
                    float2 o = ((float2(tx, ty) + 0.5) / n - 0.5) * footprint;
                    c += tex.SampleLevel(samp, i.uv + o, 0).rgb;
                }
                c /= (n.x * n.y);
            }
            else if (mode == 2) c = CatmullRom(i.uv);
            else c = tex.SampleLevel(samp, i.uv, 0).rgb;
            return float4(saturate(c), 1.0);
        }
        """;
}
