using System.IO.Compression;
using CaptureViewer.Core.Render;

namespace CaptureViewer.Core.Record;

/// <summary>
/// 스크린샷 (12-14) — 캡처 원본 한 장(OSD 없음)을 RGB 로 바꿔 PNG 로 저장한다.
/// 캡처 스레드는 바이트를 복사만 하고(<see cref="Copy"/>), 변환 · 압축은 <see cref="Render"/> 를 부른 쪽(작업 스레드)이 한다.
/// 색은 화면과 같은 공식 · 범위(<see cref="ColorOptions"/>). 색차는 4:2:0 · 4:2:2 모두 가까운 것을 쓴다(사진 한 장이라 충분).
/// 외부 라이브러리 없이 PNG 를 직접 쓴다(zlib 은 .NET 기본 ZLibStream).
/// </summary>
public static class Screenshot
{
    public sealed record Frame(byte[] Data, int Width, int Height, int Stride, YuvLayout Layout);

    /// <summary>다 만든 그림 — Rgb 는 위에서 아래로 · 줄 사이 빈칸 없음, Png 는 파일 내용 그대로 (파일 · 클립보드가 함께 쓴다).</summary>
    public sealed record Picture(int Width, int Height, byte[] Rgb, byte[] Png);

    /// <summary>캡처 스레드 — 버퍼를 복사해 둔다 (콜백이 끝나면 드라이버 버퍼는 못 쓴다).</summary>
    public static Frame? Copy(IntPtr data, int length, int width, int height, YuvLayout layout)
    {
        var stride = YuvLayouts.Stride(layout, length, width, height);
        if (stride == 0) return null;
        var copy = new byte[length];
        System.Runtime.InteropServices.Marshal.Copy(data, copy, 0, length);
        return new Frame(copy, width, height, stride, layout);
    }

    public static Picture Render(Frame f, ColorOptions color)
    {
        var rgb = new byte[f.Width * f.Height * 3];
        var bt709 = color.Matrix == ColorMatrix.Bt709;
        Parallel.For(0, f.Height, y => ConvertRow(f, y, rgb, bt709, color.FullRange));
        using var ms = new MemoryStream();
        WritePng(ms, rgb, f.Width, f.Height);
        return new Picture(f.Width, f.Height, rgb, ms.ToArray());
    }

    public static void Save(Picture picture, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, picture.Png);
    }

    private static void ConvertRow(Frame f, int y, byte[] rgb, bool bt709, bool full)
    {
        var d = f.Data;
        var o = y * f.Width * 3;
        for (var x = 0; x < f.Width; x++)
        {
            int Y, U, V;
            if (f.Layout == YuvLayout.Nv12)
            {
                Y = d[y * f.Stride + x];
                var c = f.Stride * f.Height + (y / 2) * f.Stride + (x & ~1);
                U = d[c];
                V = d[c + 1];
            }
            else
            {
                var p = y * f.Stride + (x & ~1) * 2;
                var uyvy = f.Layout == YuvLayout.Uyvy;
                Y = d[p + (uyvy ? 1 : 0) + ((x & 1) != 0 ? 2 : 0)];
                U = d[p + (uyvy ? 0 : 1)];
                V = d[p + (uyvy ? 2 : 3)];
            }
            double yy, cb, cr;
            if (full) { yy = Y / 255.0; cb = (U - 128) / 255.0; cr = (V - 128) / 255.0; }
            else { yy = (Y - 16) / 219.0; cb = (U - 128) / 224.0; cr = (V - 128) / 224.0; }
            double r, g, b;
            if (bt709) { r = yy + 1.5748 * cr; g = yy - 0.1873 * cb - 0.4681 * cr; b = yy + 1.8556 * cb; }
            else { r = yy + 1.4020 * cr; g = yy - 0.3441 * cb - 0.7141 * cr; b = yy + 1.7720 * cb; }
            rgb[o++] = ToByte(r);
            rgb[o++] = ToByte(g);
            rgb[o++] = ToByte(b);
        }
    }

    private static byte ToByte(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);

    // ══════════════════ PNG ══════════════════

    private static void WritePng(Stream s, byte[] rgb, int w, int h)
    {
        s.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BigEndian(ihdr, 0, (uint)w);
        BigEndian(ihdr, 4, (uint)h);
        ihdr[8] = 8;    // 8비트
        ihdr[9] = 2;    // RGB
        Chunk(s, "IHDR", ihdr);

        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = w * 3;
            for (var y = 0; y < h; y++)
            {
                z.WriteByte(0);   // 필터 없음
                z.Write(rgb, y * row, row);
            }
        }
        Chunk(s, "IDAT", ms.ToArray());
        Chunk(s, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        BigEndian(len, 0, (uint)data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, t), data) ^ 0xFFFFFFFF;
        var c = new byte[4];
        BigEndian(c, 0, crc);
        s.Write(c);
    }

    private static void BigEndian(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24);
        b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8);
        b[o + 3] = (byte)v;
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(uint crc, byte[] data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
