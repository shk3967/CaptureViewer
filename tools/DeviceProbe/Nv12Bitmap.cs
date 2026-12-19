namespace DeviceProbe;

/// <summary>NV12 버퍼를 절반 크기 24비트 BMP 로 (눈으로 확인용 · BT.709 제한 범위).</summary>
public static class Nv12Bitmap
{
    /// <param name="stride">한 줄 바이트 수 (Y · UV 같은 간격)</param>
    /// <param name="uvOffset">UV 면이 시작하는 바이트 위치 (보통 stride × height)</param>
    public static void Save(ReadOnlySpan<byte> nv12, int width, int height, int stride, int uvOffset, string path)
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
        for (var y = h - 1; y >= 0; y--)   // BMP 는 아래 줄부터
        {
            var sy = y * 2;
            for (var x = 0; x < w; x++)
            {
                var sx = x * 2;
                var yy = 1.164 * (nv12[sy * stride + sx] - 16);
                var uvi = uvOffset + (sy / 2) * stride + (sx & ~1);
                var u = nv12[uvi] - 128;
                var v = nv12[uvi + 1] - 128;
                line[x * 3 + 2] = Clamp(yy + 1.793 * v);
                line[x * 3 + 1] = Clamp(yy - 0.213 * u - 0.533 * v);
                line[x * 3 + 0] = Clamp(yy + 2.112 * u);
            }
            bw.Write(line);
        }

        static byte Clamp(double d) => (byte)Math.Clamp((int)Math.Round(d), 0, 255);
    }
}
