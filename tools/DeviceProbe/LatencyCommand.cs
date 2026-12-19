using System.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DeviceProbe;

/// <summary>
/// 같은 영상을 띄운 두 창(A · B)에서 같은 장면이 언제 나타나는지 비교해 <b>두 앱 사이의 지연 차이</b>를 잰다.
/// 캡처보드는 두 앱이 동시에 열 수 있어 원본이 같다 — 조작 → 화면 절대 지연은 못 재도 앱 사이 차이는 공정하게 잴 수 있다.
///
/// 흐름: DXGI 데스크톱 복제로 화면이 바뀔 때마다 받아(시각 = LastPresentTime) → 두 영역을 각각 GPU 에서 작은 밉으로 줄여
/// 32×18 밝기 지문을 만든다 → 영역마다 지문이 바뀐 순간 = 새 장면 → A 의 장면마다 B 에서 가장 닮은 장면(±150ms)을 찾아 시각 차이.
/// 색 공식이 달라도 맞도록 지문은 평균 0 · 표준편차 1 로 맞춰 비교한다. 가장 닮은 것이 두 번째보다 확실히 닮았을 때만 센다.
/// 주의: 데스크톱 복제가 켜져 있으면 DWM 이 화면을 합성해야 해서 두 창 모두 독립 플립이 풀릴 수 있다(둘에 똑같이 걸린다).
/// 시각의 눈금은 화면 갱신 한 번(239Hz 면 4.2ms)이라 한 장 한 장은 거칠고, 많이 모아 평균 · 중앙값을 본다.
/// </summary>
public static unsafe class LatencyCommand
{
    private const int SigW = 32, SigH = 18;

    private sealed class Region : IDisposable
    {
        public required string Name;
        public required (int Left, int Top, int Right, int Bottom) Rect;   // 모니터 안 좌표
        public required ID3D11Texture2D Full;
        public required ID3D11ShaderResourceView Srv;
        public required ID3D11Texture2D Staging;
        public required uint Mip;
        public required int MipW, MipH;
        public float[]? LastRaw;
        public readonly List<(long Time, float[] Sig)> Events = [];

        public void Dispose()
        {
            Staging.Dispose();
            Srv.Dispose();
            Full.Dispose();
        }
    }

    public static void Run(Options o)
    {
        if (o.RectA is null || o.RectB is null) throw new ArgumentException("--a x,y,w,h 와 --b x,y,w,h (화면 좌표) 가 필요해요");
        var (ax, ay, aw, ah) = o.RectA.Value;
        var (bx, by, bw, bh) = o.RectB.Value;

        // 두 영역이 들어 있는 모니터 찾기
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? adapter = null;
        IDXGIOutput? output = null;
        for (uint i = 0; adapter is null && factory.EnumAdapters1(i, out var a).Success; i++)
        {
            for (uint j = 0; a.EnumOutputs(j, out var outp).Success; j++)
            {
                var d = outp.Description.DesktopCoordinates;
                if (ax >= d.Left && ay >= d.Top && ax + aw <= d.Right && ay + ah <= d.Bottom &&
                    bx >= d.Left && by >= d.Top && bx + bw <= d.Right && by + bh <= d.Bottom)
                {
                    adapter = a;
                    output = outp;
                    break;
                }
                outp.Dispose();
            }
            if (adapter is null) a.Dispose();
        }
        if (adapter is null || output is null) throw new InvalidOperationException("두 영역이 한 모니터 안에 다 들어 있지 않아요");
        var desk = output.Description.DesktopCoordinates;
        Console.WriteLine($"모니터: {output.Description.DeviceName} ({desk.Left},{desk.Top} - {desk.Right},{desk.Bottom})");

        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1], out ID3D11Device? device, out ID3D11DeviceContext? context).CheckError();
        using var _d = device!;
        using var _c = context!;
        using var output1 = output.QueryInterface<IDXGIOutput1>();
        using var dup = output1.DuplicateOutput(device);
        output.Dispose();
        adapter.Dispose();

        Region Make(string name, int x, int y, int w, int h)
        {
            var mip = (uint)Math.Max(0, (int)Math.Floor(Math.Log2(Math.Min(w / (double)SigW, h / (double)SigH))));
            var full = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 0, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource, MiscFlags = ResourceOptionFlags.GenerateMips,
            });
            var mw = Math.Max(1, w >> (int)mip);
            var mh = Math.Max(1, h >> (int)mip);
            var staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)mw, Height = (uint)mh, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
            });
            return new Region
            {
                Name = name, Rect = (x - desk.Left, y - desk.Top, x - desk.Left + w, y - desk.Top + h),
                Full = full, Srv = device.CreateShaderResourceView(full), Staging = staging, Mip = mip, MipW = mw, MipH = mh,
            };
        }

        using var ra = Make("A", ax, ay, aw, ah);
        using var rb = Make("B", bx, by, bw, bh);
        Console.WriteLine($"A {ax},{ay} {aw}x{ah} (밉 {ra.Mip} · {ra.MipW}x{ra.MipH}) · B {bx},{by} {bw}x{bh} (밉 {rb.Mip} · {rb.MipW}x{rb.MipH})");

        var frames = 0L;
        var missed = 0L;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < o.Seconds)
        {
            var hr = dup.AcquireNextFrame(100, out var info, out var resource);
            if (hr.Code == unchecked((int)0x887A0027)) continue;   // DXGI_ERROR_WAIT_TIMEOUT
            hr.CheckError();
            try
            {
                if (info.LastPresentTime == 0) continue;   // 마우스 포인터만 바뀜
                frames++;
                if (info.AccumulatedFrames > 1) missed += info.AccumulatedFrames - 1;
                using var tex = resource!.QueryInterface<ID3D11Texture2D>();
                foreach (var r in new[] { ra, rb })
                {
                    context.CopySubresourceRegion(r.Full, 0, 0, 0, 0, tex, 0, new Box(r.Rect.Left, r.Rect.Top, 0, r.Rect.Right, r.Rect.Bottom, 1));
                    context.GenerateMips(r.Srv);
                    context.CopySubresourceRegion(r.Staging, 0, 0, 0, 0, r.Full, r.Mip, null);
                }
                foreach (var r in new[] { ra, rb })
                {
                    var raw = ReadSignature(context, r);
                    if (r.LastRaw is null || MeanAbsDiff(raw, r.LastRaw) > 0.6f)
                    {
                        r.Events.Add((info.LastPresentTime, Normalize(raw)));
                        r.LastRaw = raw;
                    }
                }
            }
            finally
            {
                resource?.Dispose();
                dup.ReleaseFrame();
            }
        }

        Console.WriteLine($"── 지연 비교 · {o.Seconds:0}초 ──");
        Console.WriteLine($"화면 갱신 받은 수 {frames} · 놓친 갱신 {missed} · A 장면 {ra.Events.Count} ({ra.Events.Count / o.Seconds:0.0}/초) · B 장면 {rb.Events.Count} ({rb.Events.Count / o.Seconds:0.0}/초)");

        // 짝짓기: 한 장씩 고르면 이웃 장면끼리 너무 닮아 애매했다(20초에 1202 중 20). 두 앱은 같은 장면을 같은 순서로 보이므로
        // 60 장 묶음마다 "B 의 몇 번째 뒤가 A 의 이 장면인가"(장면 번호 차이 d)를 묶음 전체의 닮음 합으로 정하고, 그 d 로 짝지은 시각 차이를 쓴다.
        var delays = new List<double>();
        var bestDists = new List<double>();
        var margins = new List<double>();
        const int Block = 60, MaxShift = 8;
        int Nearest(long t)
        {
            var lo = 0;
            var hi = rb.Events.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (rb.Events[mid].Time < t) lo = mid + 1; else hi = mid;
            }
            if (lo > 0 && Math.Abs(rb.Events[lo - 1].Time - t) < Math.Abs(rb.Events[lo].Time - t)) lo--;
            return lo;
        }
        for (var i0 = 0; i0 + Block <= ra.Events.Count; i0 += Block)
        {
            var scores = new double[2 * MaxShift + 1];
            for (var d = -MaxShift; d <= MaxShift; d++)
            {
                double sum = 0;
                var n = 0;
                for (var i = i0; i < i0 + Block; i++)
                {
                    var j = Nearest(ra.Events[i].Time) + d;
                    if (j < 0 || j >= rb.Events.Count) continue;
                    sum += Distance(ra.Events[i].Sig, rb.Events[j].Sig);
                    n++;
                }
                scores[d + MaxShift] = n > Block / 2 ? sum / n : double.MaxValue;
            }
            var order = Enumerable.Range(0, scores.Length).OrderBy(k => scores[k]).ToArray();
            var bestD = order[0] - MaxShift;
            bestDists.Add(scores[order[0]]);
            margins.Add(scores[order[1]] - scores[order[0]]);
            if (scores[order[0]] > 0.3) continue;   // 이 묶음은 두 창이 다른 걸 보였다 (가림 · 메뉴 등)
            for (var i = i0; i < i0 + Block; i++)
            {
                var j = Nearest(ra.Events[i].Time) + bestD;
                if (j < 0 || j >= rb.Events.Count) continue;
                if (Distance(ra.Events[i].Sig, rb.Events[j].Sig) > 0.3) continue;
                delays.Add((rb.Events[j].Time - ra.Events[i].Time) * 1000.0 / Stopwatch.Frequency);
            }
        }
        Console.WriteLine($"짝지은 장면 {delays.Count} / {ra.Events.Count} · 묶음 {bestDists.Count}개 · " +
                          $"묶음 닮음(0 = 같음) 평균 {(bestDists.Count > 0 ? bestDists.Average() : 0):0.000} · 두 번째 후보와 차이 평균 {(margins.Count > 0 ? margins.Average() : 0):0.000}");
        if (delays.Count > 0)
        {
            var s = delays.Order().ToArray();
            Console.WriteLine($"B 가 A 보다 늦은 시간 (ms · + 면 B 가 늦음): 평균 {s.Average():0.00} · 중앙 {s[s.Length / 2]:0.00} · " +
                              $"10% {s[(int)(s.Length * 0.1)]:0.00} · 90% {s[(int)(s.Length * 0.9)]:0.00}");
            var hist = s.GroupBy(x => Math.Round(x / 4.17)).OrderBy(g => g.Key)
                .Select(g => $"{g.Key * 4.17:+0;-0;0}ms {g.Count()}");
            Console.WriteLine("분포 (화면 갱신 단위): " + string.Join(" · ", hist));
        }
    }

    private static float[] ReadSignature(ID3D11DeviceContext context, Region r)
    {
        var map = context.Map(r.Staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var sig = new float[SigW * SigH];
            var cnt = new int[SigW * SigH];
            var p = (byte*)map.DataPointer;
            for (var y = 0; y < r.MipH; y++)
            {
                var sy = Math.Min(SigH - 1, y * SigH / r.MipH);
                var row = p + y * map.RowPitch;
                for (var x = 0; x < r.MipW; x++)
                {
                    var sx = Math.Min(SigW - 1, x * SigW / r.MipW);
                    var px = row + x * 4;   // B G R A
                    sig[sy * SigW + sx] += 0.0722f * px[0] + 0.7152f * px[1] + 0.2126f * px[2];
                    cnt[sy * SigW + sx]++;
                }
            }
            for (var i = 0; i < sig.Length; i++) sig[i] /= Math.Max(1, cnt[i]);
            return sig;
        }
        finally { context.Unmap(r.Staging, 0); }
    }

    private static float MeanAbsDiff(float[] a, float[] b)
    {
        var s = 0f;
        for (var i = 0; i < a.Length; i++) s += Math.Abs(a[i] - b[i]);
        return s / a.Length;
    }

    private static float[] Normalize(float[] raw)
    {
        var m = raw.Average();
        var sd = MathF.Sqrt(raw.Select(v => (v - m) * (v - m)).Average());
        if (sd < 1e-3f) sd = 1e-3f;
        return raw.Select(v => (v - m) / sd).ToArray();
    }

    private static double Distance(float[] a, float[] b)
    {
        double s = 0;
        for (var i = 0; i < a.Length; i++) s += (a[i] - b[i]) * (a[i] - b[i]);
        return s / a.Length / 2;   // 0 = 같음 · 1 = 상관 없음 · 2 = 반대
    }
}
