using System.Diagnostics;
using System.Runtime.InteropServices;
using CaptureViewer.Core.Capture;
using CaptureViewer.Core.Interop;
using CaptureViewer.Core.Render;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace DeviceProbe;

/// <summary>
/// NVIDIA FRUC(Optical Flow SDK 의 프레임 보간)를 실제 캡처 프레임에 걸어 처리 시간 · 품질을 본다.
///
/// 흐름 (프레임마다 · 캡처 스레드 하나에서 — FRUC 의 CUDA 컨텍스트가 만든 스레드에 붙기 때문):
///   입력 텍스처 2장을 번갈아 채움 → 펜스 Signal(a) → FRUC Process(a 까지 기다려 읽고, 다 쓰면 b 로 Signal)
///   → CPU 가 펜스 b 를 기다린 시간 = 보간 시간.
/// 입력 포맷: rgba(기본 · GPU 셰이더로 NV12 → RGBA) 또는 nv12(스테이징으로 그대로 — 보간 결과 색이 깨졌다, 11-28).
/// --dedup: 앞 프레임과 바이트까지 같은 프레임(60fps 게임을 120Hz 로 내보낼 때 생긴다)은 FRUC 에 넣지 않는다.
///   가이드: "같은 프레임으로 Process 를 여러 번 부르지 말 것".
/// --mult N: 실제 장면 사이에 N-1 장. 한 쌍에서 여러 시각을 얻는 방법이 가이드에 없어(같은 프레임 금지) FRUC 를 N-1 개 만들고
///   각자 같은 입력을 받아 k/N 시각 하나씩을 만든다.
/// --snap 이면 2초쯤 뒤 한 번 [앞 · 보간들 · 지금] 을 BMP 로 남긴다.
/// </summary>
public static unsafe class FrucCommand
{
    private const int InputCount = 2;

    public static void Run(Options o)
    {
        var rgba = !string.Equals(o.FrucFormat, "nv12", StringComparison.OrdinalIgnoreCase);
        var mult = Math.Clamp(o.Mult, 2, 4);
        var instances = mult - 1;
        var sdk = NvFrucLibrary.FindSdkDir(AppContext.BaseDirectory)
            ?? throw new DirectoryNotFoundException("external/OpticalFlowSDK 를 찾지 못했어요");
        Console.WriteLine($"SDK: {sdk} · 입력 포맷 {(rgba ? "RGBA" : "NV12")} · {mult}배 (FRUC {instances}개) · 겹친 장면 {(o.Dedup ? "건너뜀" : "그대로")}");
        var lib = new NvFrucLibrary(sdk);

        // ── D3D11 장치 · 펜스 ──
        D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1], out ID3D11Device? baseDevice, out ID3D11DeviceContext? baseContext).CheckError();
        using var device = baseDevice!.QueryInterface<ID3D11Device5>();
        using var context = baseContext!.QueryInterface<ID3D11DeviceContext4>();
        baseDevice.Dispose();
        baseContext.Dispose();
        // 펜스는 FRUC 마다 따로 — 하나를 같이 쓰면 신호 값이 엇갈려(뒤 FRUC 가 더 큰 값을 먼저 냄) 앞 FRUC 가 InvalidParam 으로 실패했다
        var fences = Enumerable.Range(0, instances).Select(_ => device.CreateFence(0, FenceFlags.Shared)).ToArray();

        var w = (uint)o.Width;
        var h = (uint)o.Height;
        var shared = new Texture2DDescription
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1,
            Format = rgba ? Format.R8G8B8A8_UNorm : Format.NV12,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = rgba ? BindFlags.RenderTarget | BindFlags.ShaderResource : BindFlags.None,
            MiscFlags = ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle,
        };
        var inputs = Enumerable.Range(0, InputCount).Select(_ => device.CreateTexture2D(shared)).ToArray();
        var inputRtvs = rgba ? inputs.Select(t => device.CreateRenderTargetView(t)).ToArray() : [];
        var outputs = Enumerable.Range(0, instances).Select(_ => device.CreateTexture2D(shared)).ToArray();
        var stagingDesc = shared with
        {
            Usage = ResourceUsage.Staging, MiscFlags = ResourceOptionFlags.None, BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read | CpuAccessFlags.Write,
        };
        using var upload = device.CreateTexture2D(stagingDesc);
        using var readback = device.CreateTexture2D(stagingDesc);
        using var converter = rgba ? new YuvToRgbaConverter(device, o.Width, o.Height) : null;

        // FRUC 마다 입력 2장 + 자기 출력 1장을 등록한다
        ulong[] ResourcesOf(int k) => inputs.Select(t => (ulong)t.NativePointer).Append((ulong)outputs[k].NativePointer).ToArray();

        // FRUC 는 안에서 CUDA 를 쓰고 CUDA 컨텍스트는 만든 스레드에 붙는다 — 만들기 · 등록 · 처리를 모두
        // 캡처 스레드(첫 프레임에서)에서 한다. 메인 스레드에서 만들고 캡처 스레드에서 부르면 Process 가 Generic 으로 실패했다.
        // FRUC 하나에 스레드 하나 — 만들기 · 처리 · 없애기를 모두 그 스레드에서. 여러 개면 동시에 돌린다.
        var frucs = new IntPtr[instances];
        var threads = Enumerable.Range(0, instances).Select(k => new DedicatedThread($"FRUC {k + 1}")).ToArray();
        var events = Enumerable.Range(0, instances).Select(_ => new AutoResetEvent(false)).ToArray();
        var ready = false;
        string? initError = null;
        bool EnsureFruc()
        {
            if (ready) return true;
            if (initError is not null) return false;
            for (var k = 0; k < instances; k++)
            {
                var kk = k;
                var err = threads[k].Run(() =>
                {
                    var create = new FrucCreateParams
                    {
                        Width = w, Height = h, Device = device.NativePointer, ResourceType = FrucResourceType.Direct3D11,
                        SurfaceFormat = rgba ? FrucSurfaceFormat.Argb : FrucSurfaceFormat.Nv12, CudaResourceType = -1,
                    };
                    IntPtr created;
                    var st = lib.Create(&create, &created);
                    if (st != FrucStatus.Success) return $"FRUC {kk + 1} 만들기 실패: {st}";
                    var res = ResourcesOf(kk);
                    var r = new FrucRegisterParams { Fence = fences[kk].NativePointer, Count = (uint)res.Length };
                    for (var i = 0; i < res.Length; i++) r.Resources[i] = res[i];
                    st = lib.RegisterResource(created, &r);
                    if (st != FrucStatus.Success) { lib.Destroy(created); return $"FRUC {kk + 1} 텍스처 등록 실패: {st}"; }
                    frucs[kk] = created;
                    return (string?)null;
                }).Result;
                if (err is not null) { initError = err; return false; }
            }
            ready = true;
            Console.WriteLine($"FRUC {instances}개 준비 (각자 스레드) · {w}x{h}");
            return true;
        }

        // ── 캡처 ──
        ulong fenceValue = 0;
        long arrived = 0, unique = 0;
        var uploadMs = new List<double>(4096);
        var totalMs = new List<double>(4096);       // 한 쌍의 보간 전부 (FRUC N-1 개)
        var perCallMs = new List<double>(4096);     // FRUC 한 번
        var uniqueGapMs = new List<double>(4096);   // 실제 장면 사이 간격
        var runs = new Dictionary<int, int>();      // 같은 장면이 몇 번 이어졌나 → 횟수
        var repeated = 0;
        var failures = 0;
        const long snapAt = 120;   // 실제 장면 기준 (시작 직후는 화면이 안정되지 않는다)
        SnapTools? snap = null;
        byte[]? lastFrame = null;
        var run = 0;
        long lastUniqueTicks = 0;
        string? snapNote = null;
        var gate = new object();

        using var capture = DsCapture.Open(o.Device, o.Width, o.Height, o.Fps, "NV12", onVideo: (data, length) =>
        {
            lock (gate)
            {
                var now = Stopwatch.GetTimestamp();
                arrived++;
                var span = new ReadOnlySpan<byte>((void*)data, length);
                var same = lastFrame is not null && lastFrame.Length == length && span.SequenceEqual(lastFrame);
                if (same)
                {
                    run++;
                    if (o.Dedup) return;
                }
                else
                {
                    if (lastFrame is not null) runs[run] = runs.GetValueOrDefault(run) + 1;
                    run = 1;
                    if (lastFrame is null || lastFrame.Length != length) lastFrame = new byte[length];
                    span.CopyTo(lastFrame);
                    if (lastUniqueTicks != 0) uniqueGapMs.Add((now - lastUniqueTicks) * 1000.0 / Stopwatch.Frequency);
                    lastUniqueTicks = now;
                }

                if (!EnsureFruc()) return;
                var n = unique++;
                var stride = length * 2 / (o.Height * 3);
                var slot = (int)(n % InputCount);
                var input = inputs[slot];

                // 1) 입력 텍스처 채우기 → 펜스 a
                var tu = Stopwatch.GetTimestamp();
                if (rgba) converter!.Convert(context, data, stride, inputRtvs[slot]);
                else UploadNv12(context, upload, input, data, stride, o.Width, o.Height);
                var inputReady = ++fenceValue;
                foreach (var f in fences) context.Signal(f, inputReady);
                context.Flush();

                // 2) 보간 — FRUC k 가 시각 n + (k+1)/mult 를 만든다 (입력은 n+1, 앞은 n)
                var t0 = Stopwatch.GetTimestamp();
                var anyRep = false;
                var inputPtr = input.NativePointer;
                var doneValues = new ulong[instances];
                var jobs = new Task<(FrucStatus Status, bool Rep, double Ms)>[instances];
                for (var k = 0; k < instances; k++)
                {
                    var kk = k;
                    var done = ++fenceValue;
                    doneValues[k] = done;
                    var outTime = n + (k + 1) / (double)mult;
                    jobs[k] = threads[k].Run(() =>
                    {
                        var tk = Stopwatch.GetTimestamp();
                        byte rep = 0;
                        var pin = new FrucProcessIn();
                        pin.Input.Frame = inputPtr;
                        pin.Input.TimeStamp = n + 1;   // 샘플처럼 1, 2, 3 … — 0 · 음수 시각은 피한다
                        pin.FenceWaitValue = inputReady;
                        var pout = new FrucProcessOut();
                        pout.Output.Frame = outputs[kk].NativePointer;
                        pout.Output.TimeStamp = outTime;
                        pout.Output.RepeatedFrame = &rep;
                        pout.FenceSignalValue = done;
                        var status = lib.Process(frucs[kk], &pin, &pout);
                        if (status != FrucStatus.Success) return (status, false, 0.0);
                        fences[kk].SetEventOnCompletion(done, events[kk]);
                        if (!events[kk].WaitOne(1000)) return (FrucStatus.Generic, false, 0.0);
                        return (status, rep != 0, (Stopwatch.GetTimestamp() - tk) * 1000.0 / Stopwatch.Frequency);
                    });
                }
                Task.WaitAll(jobs);
                for (var k = 0; k < instances; k++)
                {
                    var (status, rep, ms) = jobs[k].Result;
                    if (status != FrucStatus.Success)
                    {
                        if (failures++ < 3) Console.WriteLine($"Process 실패 ({status}) · FRUC {k + 1} · 장면 {n}");
                        return;
                    }
                    if (n > 0) perCallMs.Add(ms);
                    anyRep |= rep;
                }
                var t2 = Stopwatch.GetTimestamp();

                if (n == 0) return;   // 첫 호출은 보간할 짝이 없어 그대로 돌려준다 — 시간에서 뺀다
                uploadMs.Add((t0 - tu) * 1000.0 / Stopwatch.Frequency);
                totalMs.Add((t2 - t0) * 1000.0 / Stopwatch.Frequency);
                if (anyRep) repeated++;

                // 3) 스냅샷 (RGBA 만): 앞 · [보간 · HUD 고정 보정] × FRUC 수 · 지금 — 120 장면부터 40 장면마다 --snaps 번
                var si = n - snapAt;
                if (o.SnapPath is { } basePath && rgba && si >= 0 && si % 40 == 0 && si / 40 < o.SnapCount)
                {
                    var idx = si / 40;
                    for (var k = 0; k < instances; k++) context.Wait(fences[k], doneValues[k]);   // CUDA 가 쓴 공유 텍스처를 D3D 가 넘겨받는 순서
                    snap ??= new SnapTools(device, o.Width, o.Height, inputs, outputs, shared);
                    var stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(basePath))!, Path.GetFileNameWithoutExtension(basePath)) + $"_s{idx}";
                    void Save(ID3D11Texture2D tex, string file)
                    {
                        var (pixels, pitch) = ReadBack(context, readback, tex, o.Height);
                        RgbaBitmap.Save(pixels, o.Width, o.Height, pitch, file);
                    }
                    var prevSlot = (int)((n - 1) % InputCount);
                    Save(inputs[prevSlot], stem + "_0_prev.bmp");
                    for (var k = 0; k < instances; k++)
                    {
                        Save(outputs[k], $"{stem}_{k + 1}_raw.bmp");
                        snap.Fix.Debug = false;
                        snap.Fix.Apply(context, snap.InputSrvs[prevSlot], snap.InputSrvs[slot], snap.OutputSrvs[k], snap.FixedRtv, o.Width, o.Height);
                        Save(snap.Fixed, $"{stem}_{k + 1}_fix.bmp");
                        if (k == 0)
                        {
                            snap.Fix.Debug = true;
                            snap.Fix.Apply(context, snap.InputSrvs[prevSlot], snap.InputSrvs[slot], snap.OutputSrvs[k], snap.FixedRtv, o.Width, o.Height);
                            Save(snap.Fixed, $"{stem}_{k + 1}_mask.bmp");
                        }
                    }
                    Save(input, $"{stem}_{mult}_next.bmp");
                    snapNote = $"스냅샷 {idx + 1}장: {stem} … (prev · raw · fix · mask · next)";
                }
            }
        }, onAudio: null);

        Console.WriteLine($"캡처: {capture.Format}");
        capture.Start();
        Thread.Sleep(TimeSpan.FromSeconds(o.Seconds));
        capture.Stop();

        lock (gate)
        {
            for (var k = 0; k < instances; k++)
            {
                if (frucs[k] == IntPtr.Zero) continue;
                var kk = k;
                threads[k].Run(() =>
                {
                    var res = ResourcesOf(kk);
                    var unreg = new FrucUnregisterParams { Count = (uint)res.Length };
                    for (var i = 0; i < res.Length; i++) unreg.Resources[i] = res[i];
                    lib.UnregisterResource(frucs[kk], &unreg);
                    lib.Destroy(frucs[kk]);
                    return 0;
                }).Wait();
            }
        }
        foreach (var t in threads) t.Dispose();
        foreach (var e in events) e.Dispose();
        foreach (var f in fences) f.Dispose();
        snap?.Dispose();
        foreach (var v in inputRtvs) v.Dispose();
        foreach (var t in inputs) t.Dispose();
        foreach (var t in outputs) t.Dispose();

        if (initError is not null) Console.WriteLine(initError);
        Console.WriteLine($"── FRUC {o.Width}x{o.Height} · {(rgba ? "RGBA" : "NV12")} · {mult}배 ──");
        var dupes = arrived - (uniqueGapMs.Count + 1);
        Console.WriteLine($"받은 프레임 {arrived} · 실제 장면 {uniqueGapMs.Count + 1} ({(uniqueGapMs.Count + 1) / o.Seconds:0.0}/초) · 겹친 장면 {dupes} ({100.0 * dupes / Math.Max(1, arrived):0.0}%)");
        if (uniqueGapMs.Count > 0) Console.WriteLine($"실제 장면 간격     {Stat(uniqueGapMs)}");
        Console.WriteLine("같은 장면 연속 횟수: " + string.Join(" · ", runs.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}번 {kv.Value}회")));
        Console.WriteLine($"보간한 쌍 {totalMs.Count}개 (실패 {failures})");
        if (totalMs.Count > 0)
        {
            Console.WriteLine($"입력 채우기(CPU)   {Stat(uploadMs)}");
            Console.WriteLine($"FRUC 한 번        {Stat(perCallMs)}");
            Console.WriteLine($"한 쌍 전부({instances}번)  {Stat(totalMs)}");
            Console.WriteLine($"앞 장면 반복(품질 미달) {repeated}쌍 ({100.0 * repeated / totalMs.Count:0.0}%)");
            var budget = uniqueGapMs.Count > 0 ? uniqueGapMs.OrderBy(x => x).ElementAt(uniqueGapMs.Count / 2) : 1000.0 / Math.Max(1, capture.Format.Fps);
            var whole = totalMs.Zip(uploadMs, (a, b) => a + b).ToList();
            Console.WriteLine($"실제 장면 간격(중앙 {budget:0.00} ms) 안에 끝난 비율 {100.0 * whole.Count(x => x < budget) / whole.Count:0.0}% (채우기 + 보간)");
        }
        if (snapNote is not null) Console.WriteLine(snapNote);
    }

    /// <summary>NV12 버퍼를 스테이징에 줄 단위로 쓰고 텍스처로 복사한다 (스테이징의 UV 면은 RowPitch × 높이 위치).</summary>
    private static void UploadNv12(ID3D11DeviceContext context, ID3D11Texture2D staging, ID3D11Texture2D target,
        IntPtr data, int stride, int width, int height)
    {
        var map = context.Map(staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
        var dst = (byte*)map.DataPointer;
        var src = (byte*)data;
        for (var y = 0; y < height; y++)
            Buffer.MemoryCopy(src + y * stride, dst + y * map.RowPitch, map.RowPitch, width);
        var uvDst = dst + map.RowPitch * height;
        var uvSrc = src + stride * height;
        for (var y = 0; y < height / 2; y++)
            Buffer.MemoryCopy(uvSrc + y * stride, uvDst + y * map.RowPitch, map.RowPitch, width);
        context.Unmap(staging, 0);
        context.CopyResource(target, staging);
    }

    /// <summary>텍스처를 스테이징으로 복사해 CPU 로 읽는다. rows = 읽을 줄 수 (NV12 는 높이 × 1.5).</summary>
    private static (byte[] Data, int Pitch) ReadBack(ID3D11DeviceContext context, ID3D11Texture2D staging, ID3D11Texture2D source, int rows)
    {
        context.CopyResource(staging, source);
        var m = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            return (new ReadOnlySpan<byte>((void*)m.DataPointer, (int)(m.RowPitch * rows)).ToArray(), (int)m.RowPitch);
        }
        finally { context.Unmap(staging, 0); }
    }

    private static byte[] Copy(IntPtr data, int length)
    {
        var a = new byte[length];
        Marshal.Copy(data, a, 0, length);
        return a;
    }

    private static string Stat(List<double> xs)
    {
        var s = xs.OrderBy(x => x).ToArray();
        return $"평균 {s.Average():0.00} · 중앙 {s[s.Length / 2]:0.00} · 99% {s[(int)(s.Length * 0.99)]:0.00} · 최대 {s[^1]:0.00} ms";
    }
}

/// <summary>RGBA 8bit 버퍼를 절반 크기 24비트 BMP 로 (눈으로 확인용).</summary>
public static class RgbaBitmap
{
    public static void Save(ReadOnlySpan<byte> rgba, int width, int height, int pitch, string path)
    {
        var w = width / 2;
        var h = height / 2;
        var row = (w * 3 + 3) & ~3;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write((byte)'B'); bw.Write((byte)'M');
        bw.Write(54 + row * h); bw.Write(0); bw.Write(54);
        bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((short)1); bw.Write((short)24);
        bw.Write(0); bw.Write(row * h); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
        var line = new byte[row];
        for (var y = h - 1; y >= 0; y--)
        {
            var src = y * 2 * pitch;
            for (var x = 0; x < w; x++)
            {
                var p = src + x * 2 * 4;
                line[x * 3 + 0] = rgba[p + 2];   // B
                line[x * 3 + 1] = rgba[p + 1];   // G
                line[x * 3 + 2] = rgba[p + 0];   // R
            }
            bw.Write(line);
        }
    }
}

/// <summary>스냅샷용 SRV · 보정 결과 텍스처 (처음 찍을 때 만든다).</summary>
internal sealed class SnapTools : IDisposable
{
    public StaticRegionFix Fix { get; }
    public ID3D11ShaderResourceView[] InputSrvs { get; }
    public ID3D11ShaderResourceView[] OutputSrvs { get; }
    public ID3D11Texture2D Fixed { get; }
    public ID3D11RenderTargetView FixedRtv { get; }

    public SnapTools(ID3D11Device device, int width, int height, ID3D11Texture2D[] inputs, ID3D11Texture2D[] outputs, Texture2DDescription desc)
    {
        Fix = new StaticRegionFix(device);
        InputSrvs = inputs.Select(t => device.CreateShaderResourceView(t)).ToArray();
        OutputSrvs = outputs.Select(t => device.CreateShaderResourceView(t)).ToArray();
        Fixed = device.CreateTexture2D(desc with { MiscFlags = ResourceOptionFlags.None });
        FixedRtv = device.CreateRenderTargetView(Fixed);
    }

    public void Dispose()
    {
        FixedRtv.Dispose();
        Fixed.Dispose();
        foreach (var s in InputSrvs) s.Dispose();
        foreach (var s in OutputSrvs) s.Dispose();
        Fix.Dispose();
    }
}
