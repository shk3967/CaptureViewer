using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace CaptureViewer.Core.Render;

/// <summary>
/// 프레임 생성 전용 D3D11 장치(장치 B)와 그 위의 자원 — 변환기 · 공유 RGBA 텍스처 · 공유 펜스 · FRUC 여러 개.
///
/// <b>화면용 장치(장치 A)와 나눈 이유</b>: 한 장치를 같이 쓰면 출력 스레드가 그리는 동안 작업 스레드가 장치 lock 을 기다리고(평균 2.1ms),
/// FRUC 안의 CUDA–D3D 연동도 같은 장치를 두고 다퉈 보간이 6.0 → 7.3ms 로 늘어 240fps 가 안 나왔다(11-28).
/// 텍스처 · 펜스는 NT 핸들로 공유해 장치 A 가 같은 메모리를 연다(복사 없음).
///
/// <b>FRUC 가 여럿인 이유</b>: 실제 장면 60fps 를 3배로 하려면 한 쌍 사이에 1/3 · 2/3 두 장이 필요한데, 가이드가
/// "같은 프레임으로 Process 를 여러 번 부르지 말 것"이라 FRUC 하나가 시각 하나를 맡는다. 같은 입력을 받아 동시에 돈다
/// (1440p · 두 장 동시 약 10.3ms — 실제 장면 간격 16.7ms 안 · 프로브 11-28).
/// FRUC 마다 전용 스레드(CUDA 컨텍스트)와 펜스를 따로 둔다 — 펜스 하나를 같이 쓰면 신호 값이 엇갈려 InvalidParam 으로 실패했다.
///
/// 펜스 값: 입력 준비 값 v 를 모든 펜스에 Signal → FRUC k 는 자기 펜스에서 v 를 기다려 읽고 v + 1 + k 로 Signal.
/// 다음 장면은 그보다 큰 값에서 시작하므로 펜스마다 값이 늘기만 한다.
///
/// 이 객체는 작업 스레드 하나에서 만들고 쓰고 없앤다(FRUC 호출은 각자 스레드로 넘긴다).
/// 장치 A 쪽 핸들(SrvA · FenceA)은 화면 쪽이 읽기만 한다.
/// </summary>
internal sealed class FrameGenPipeline : IDisposable
{
    public const int InputSlots = 4;          // 변환 중 · FRUC 가 앞 장면으로 캐시 · 출력 대기 · 여유
    public const int OutputSlotsEach = 2;     // FRUC 마다 — 출력 스레드가 그리는 동안 다음 보간이 덮지 않게
    public const int MaxMultiplier = 3;

    public sealed record SharedSlot(ID3D11Texture2D TextureB, ID3D11RenderTargetView? RtvB,
        ID3D11Texture2D TextureA, ID3D11ShaderResourceView SrvA) : IDisposable
    {
        public void Dispose()
        {
            SrvA.Dispose();
            TextureA.Dispose();
            RtvB?.Dispose();
            TextureB.Dispose();
        }
    }

    /// <summary>FRUC 하나와 그 스레드 · 펜스 · 출력 텍스처.</summary>
    private sealed class Interpolator(FrucFrameGenerator fruc, DedicatedThread thread, ID3D11Fence fenceB, ID3D11Fence fenceA,
        SharedSlot[] outputs, AutoResetEvent done)
    {
        public FrucFrameGenerator Fruc { get; } = fruc;
        public DedicatedThread Thread { get; } = thread;
        public ID3D11Fence FenceB { get; } = fenceB;
        public ID3D11Fence FenceA { get; } = fenceA;
        public SharedSlot[] Outputs { get; } = outputs;
        public AutoResetEvent Done { get; } = done;
        public long LastFed = -2;   // 마지막으로 넣은 장면 번호 — 바로 앞 장면이 아니면(처음 · 쉬었음) 캐시가 낡아 결과를 버린다
    }

    private readonly ID3D11Device _deviceB;
    private readonly ID3D11DeviceContext _contextB;
    private readonly ID3D11DeviceContext4 _contextB4;
    private readonly YuvToRgbaConverter _converter;
    private readonly Interpolator[] _interps;
    private ulong _fenceValue;
    private long _frame;

    public int Width { get; }
    public int Height { get; }
    public SharedSlot[] Inputs { get; }

    /// <summary>장치 A 에서 그릴 수 있는 모든 텍스처 (지울 때 화면이 쥐고 있는지 보려고).</summary>
    public IEnumerable<ID3D11ShaderResourceView> AllSrvA =>
        Inputs.Select(s => s.SrvA).Concat(_interps.SelectMany(i => i.Outputs).Select(s => s.SrvA));

    private FrameGenPipeline(ID3D11Device deviceB, ID3D11DeviceContext contextB, YuvToRgbaConverter converter,
        SharedSlot[] inputs, Interpolator[] interps, int width, int height)
    {
        _deviceB = deviceB;
        _contextB = contextB;
        _contextB4 = contextB.QueryInterface<ID3D11DeviceContext4>();
        _converter = converter;
        Inputs = inputs;
        _interps = interps;
        Width = width;
        Height = height;
    }

    /// <summary>장치 B 와 자원을 만들고 FRUC 를 <see cref="MaxMultiplier"/> - 1 개 만든다. 실패하면 null 과 이유.</summary>
    /// <param name="deviceA">화면용 장치 (공유 자원을 연다)</param>
    public static FrameGenPipeline? Create(ID3D11Device deviceA, FrucFrameGenerator fruc, int width, int height, ColorOptions color, out string? error)
    {
        error = null;
        var disposables = new List<IDisposable>();
        var created = new List<(FrucFrameGenerator Fruc, DedicatedThread Thread)>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
            factory.EnumAdapters1(0, out var adapter).CheckError();   // 화면용 장치와 같은 GPU
            ID3D11Device deviceB;
            ID3D11DeviceContext contextB;
            using (adapter)
            {
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_1], out deviceB!, out contextB!).CheckError();
            }
            disposables.Add(contextB);
            disposables.Add(deviceB);
            using (var mt = deviceB.QueryInterface<ID3D11Multithread>())
            {
                mt.SetMultithreadProtected(true);   // FRUC 들이 각자 스레드에서 장치를 만진다
            }

            using var deviceB5 = deviceB.QueryInterface<ID3D11Device5>();
            using var deviceA1 = deviceA.QueryInterface<ID3D11Device1>();
            using var deviceA5 = deviceA.QueryInterface<ID3D11Device5>();

            var desc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle,   // FRUC(CUDA) · 장치 A 와 나눠 쓴다
            };
            SharedSlot MakeSlot(bool withRtv)
            {
                var tb = deviceB.CreateTexture2D(desc);
                using var res = tb.QueryInterface<IDXGIResource1>();
                var handle = res.CreateSharedHandle(null, Vortice.DXGI.SharedResourceFlags.Read | Vortice.DXGI.SharedResourceFlags.Write, null!);
                ID3D11Texture2D ta;
                try { ta = deviceA1.OpenSharedResource1<ID3D11Texture2D>(handle); }
                finally { CloseHandle(handle); }
                var slot = new SharedSlot(tb, withRtv ? deviceB.CreateRenderTargetView(tb) : null, ta, deviceA.CreateShaderResourceView(ta));
                disposables.Add(slot);
                return slot;
            }
            (ID3D11Fence B, ID3D11Fence A) MakeFence()
            {
                var fb = deviceB5.CreateFence(0, FenceFlags.Shared);
                disposables.Add(fb);
                var h = fb.CreateSharedHandle(null, null!);
                ID3D11Fence fa;
                try { fa = deviceA5.OpenSharedFence(h); }
                finally { CloseHandle(h); }
                disposables.Add(fa);
                return (fb, fa);
            }

            var inputs = Enumerable.Range(0, InputSlots).Select(_ => MakeSlot(true)).ToArray();
            var converter = new YuvToRgbaConverter(deviceB, width, height) { Color = color };
            disposables.Add(converter);

            var interps = new Interpolator[MaxMultiplier - 1];
            for (var k = 0; k < interps.Length; k++)
            {
                var (fb, fa) = MakeFence();
                var outputs = Enumerable.Range(0, OutputSlotsEach).Select(_ => MakeSlot(false)).ToArray();
                var gen = k == 0 ? fruc : fruc.NewInstance();
                var thread = new DedicatedThread($"FRUC {k + 1}");
                disposables.Add(thread);
                var textures = inputs.Concat(outputs).Select(s => s.TextureB.NativePointer).ToList();
                var deviceBPtr = deviceB.NativePointer;
                var fencePtr = fb.NativePointer;
                var err = thread.Run(() => gen.Create(deviceBPtr, width, height, textures, fencePtr)).Result;
                if (err is not null) throw new InvalidOperationException($"FRUC {k + 1}: {err}");
                created.Add((gen, thread));
                var done = new AutoResetEvent(false);
                disposables.Add(done);
                interps[k] = new Interpolator(gen, thread, fb, fa, outputs, done);
            }

            return new FrameGenPipeline(deviceB, contextB, converter, inputs, interps, width, height);
        }
        catch (Exception ex)
        {
            error ??= ex.Message;
            foreach (var (gen, thread) in created) thread.Run(() => { gen.Destroy(); return 0; }).Wait(1000);
            for (var i = disposables.Count - 1; i >= 0; i--) disposables[i].Dispose();
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public ColorOptions Color
    {
        set => _converter.Color = value;
    }

    /// <summary>보간 한 장 (장치 A 에서 그릴 SRV · GPU 가 기다릴 펜스 · 값).</summary>
    public sealed record Frame(ID3D11ShaderResourceView Srv, ID3D11Fence FenceA, ulong FenceValue);

    /// <summary>한 장면 처리 결과.</summary>
    /// <param name="Input">원본</param>
    /// <param name="Interpolated">앞 장면과 이 장면 사이, 시간 순서. 첫 장면 · 캐시가 낡았거나 실패하면 비어 있다</param>
    /// <param name="Repeated">품질이 모자라 앞 장면을 그대로 준 FRUC 가 있었다</param>
    public sealed record Result(Frame Input, IReadOnlyList<Frame> Interpolated, bool Repeated, double ConvertMs, double InterpolateMs, string? Error);

    /// <summary>
    /// NV12 한 장을 변환하고 앞 장면과의 사이를 <paramref name="multiplier"/> - 1 장 만든다 (작업 스레드 · 끝날 때까지 기다린다).
    /// </summary>
    /// <param name="interpolate">false 면 FRUC 캐시만 이어 가고 결과는 버린다 (긴 정지 뒤 첫 장면 등)</param>
    public Result Process(IntPtr nv12, int stride, int multiplier, bool interpolate)
    {
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        multiplier = Math.Clamp(multiplier, 2, MaxMultiplier);
        var n = _frame++;
        var input = Inputs[n % InputSlots];
        _converter.Convert(_contextB, nv12, stride, input.RtvB!);
        var ready = ++_fenceValue;
        var used = multiplier - 1;
        for (var k = 0; k < used; k++) _contextB4.Signal(_interps[k].FenceB, ready);
        _contextB.Flush();
        var inputFrame = new Frame(input.SrvA, _interps[0].FenceA, ready);
        var t1 = System.Diagnostics.Stopwatch.GetTimestamp();

        // FRUC k 가 시각 n + (k+1)/multiplier 를 만든다 (입력 n+1 · 앞 장면 n) — 모두 동시에
        var jobs = new Task<(Interop.FrucStatus Status, bool Repeated)>[used];
        var done = new ulong[used];
        var stale = new bool[used];
        for (var k = 0; k < used; k++)
        {
            var it = _interps[k];
            var value = done[k] = ++_fenceValue;
            stale[k] = it.LastFed != n - 1;
            it.LastFed = n;
            var output = it.Outputs[n % OutputSlotsEach].TextureB.NativePointer;
            var inputPtr = input.TextureB.NativePointer;
            var outTime = n + (k + 1) / (double)multiplier;
            jobs[k] = it.Thread.Run(() =>
            {
                var st = it.Fruc.Process(inputPtr, n + 1, ready, output, outTime, value, out var rep);
                if (st != Interop.FrucStatus.Success) return (st, false);
                it.FenceB.SetEventOnCompletion(value, it.Done);
                return it.Done.WaitOne(200) ? (st, rep) : (Interop.FrucStatus.Generic, rep);
            });
        }
        Task.WaitAll(jobs);
        var t2 = System.Diagnostics.Stopwatch.GetTimestamp();

        var frames = new List<Frame>(used);
        var repeated = false;
        for (var k = 0; k < used; k++)
        {
            var (st, rep) = jobs[k].Result;
            if (st != Interop.FrucStatus.Success)
                return new Result(inputFrame, [], false, Ms(t1 - t0), Ms(t2 - t1), $"보간 실패 (FRUC {k + 1} · {st})");
            repeated |= rep;
            if (stale[k]) interpolate = false;   // 첫 장면이거나 이 FRUC 를 쉬었다 — 캐시가 낡아 결과가 엉뚱하다
            frames.Add(new Frame(_interps[k].Outputs[n % OutputSlotsEach].SrvA, _interps[k].FenceA, done[k]));
        }
        return new Result(inputFrame, interpolate ? frames : [], repeated, Ms(t1 - t0), Ms(t2 - t1), null);
    }

    private static double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    public void Dispose()
    {
        foreach (var it in _interps)
        {
            it.Thread.Run(() => { it.Fruc.Destroy(); return 0; }).Wait(1000);
            it.Thread.Dispose();
        }
        _converter.Dispose();
        foreach (var s in Inputs) s.Dispose();
        foreach (var it in _interps)
        {
            foreach (var s in it.Outputs) s.Dispose();
            it.FenceA.Dispose();
            it.FenceB.Dispose();
            it.Done.Dispose();
        }
        _contextB4.Dispose();
        _contextB.Dispose();
        _deviceB.Dispose();
    }
}
