namespace CaptureViewer.Core.Record;

/// <summary>
/// NV12 줄이기 (녹화 해상도 · 12-14) — 쌍선형 · 줄마다 나눠 여러 코어로. 인코더 스레드에서 부른다(캡처 스레드는 복사만).
/// 1440p → 1080p 한 장에 1ms 남짓. 정확히 절반(1440p → 720p)이면 쌍선형이 2×2 평균과 같아 잔무늬도 덜 반짝인다.
/// 색차 면(UV 가 번갈아 든 절반 크기)도 같은 방법으로 — 두 값을 따로 섞는다.
/// </summary>
internal static class Scaler
{
    public static unsafe void Nv12(IntPtr src, int sw, int sh, int sstride, IntPtr dst, int dw, int dh)
    {
        Plane(src, sw, sh, sstride, 1, dst, dw, dh, dw);
        Plane(src + sstride * sh, sw / 2, sh / 2, sstride, 2, dst + dw * dh, dw / 2, dh / 2, dw);
    }

    /// <summary>한 면 (channels = 1: 밝기 · 2: UV 쌍). 가중치는 8비트 고정소수.</summary>
    private static unsafe void Plane(IntPtr src, int sw, int sh, int sstride, int channels, IntPtr dst, int dw, int dh, int dstride)
    {
        var x0 = new int[dw];
        var x1 = new int[dw];
        var wx = new int[dw];
        for (var x = 0; x < dw; x++)
        {
            var fx = Math.Max(0, (x + 0.5) * sw / dw - 0.5);
            var i = Math.Min((int)fx, sw - 1);
            x0[x] = i * channels;
            x1[x] = Math.Min(i + 1, sw - 1) * channels;
            wx[x] = (int)Math.Round((fx - i) * 256);
        }
        Parallel.For(0, dh, y =>
        {
            var fy = Math.Max(0, (y + 0.5) * sh / dh - 0.5);
            var j = Math.Min((int)fy, sh - 1);
            var wy = (int)Math.Round((fy - j) * 256);
            var r0 = (byte*)src + (long)j * sstride;
            var r1 = (byte*)src + (long)Math.Min(j + 1, sh - 1) * sstride;
            var d = (byte*)dst + (long)y * dstride;
            for (var x = 0; x < dw; x++)
            {
                int a = x0[x], b = x1[x], w = wx[x];
                for (var c = 0; c < channels; c++)
                {
                    var top = r0[a + c] * (256 - w) + r0[b + c] * w;
                    var bottom = r1[a + c] * (256 - w) + r1[b + c] * w;
                    d[x * channels + c] = (byte)((top * (256 - wy) + bottom * wy + 32768) >> 16);
                }
            }
        });
    }
}
