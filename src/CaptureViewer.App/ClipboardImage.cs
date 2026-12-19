using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CaptureViewer.Core.Record;

namespace CaptureViewer.App;

/// <summary>
/// 스크린샷을 클립보드에 (12-20) — "PNG"(디스코드 · 브라우저 · 오피스)와 CF_DIB(그림판 · 카톡 등 나머지 · CF_BITMAP 은 Windows 가 만들어 준다)를 함께 넣는다.
/// 작업 스레드에서 부른다. WPF · WinForms 의 Clipboard 는 STA 스레드가 필요해 Win32 를 직접 쓴다.
/// </summary>
internal static class ClipboardImage
{
    private const uint CF_DIB = 8;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int HeaderSize = 40;   // BITMAPINFOHEADER

    /// <summary>넣었으면 true. 다른 앱이 클립보드를 잡고 있으면 0.5초까지 다시 해 본다.</summary>
    /// <param name="owner">클립보드 주인 창 — null 이면 EmptyClipboard 뒤 SetClipboardData 가 실패할 수 있다.</param>
    public static bool Set(IntPtr owner, Screenshot.Picture picture)
    {
        var png = RegisterClipboardFormat("PNG");
        var dib = ToDib(picture);
        for (var i = 0; !OpenClipboard(owner); i++)
        {
            if (i == 10) return false;
            Thread.Sleep(50);
        }
        try
        {
            if (!EmptyClipboard()) return false;
            var any = png != 0 && Put(png, picture.Png);
            return Put(CF_DIB, dib) || any;
        }
        finally { CloseClipboard(); }
    }

    private static bool Put(uint format, byte[] data)
    {
        var memory = GlobalAlloc(GMEM_MOVEABLE, (nuint)data.Length);
        if (memory == IntPtr.Zero) return false;
        var p = GlobalLock(memory);
        if (p != IntPtr.Zero)
        {
            Marshal.Copy(data, 0, p, data.Length);
            GlobalUnlock(memory);
            if (SetClipboardData(format, memory) != IntPtr.Zero) return true;   // 이제 메모리는 Windows 것
        }
        GlobalFree(memory);
        return false;
    }

    /// <summary>24비트 DIB — 아래 줄부터 · BGR · 줄마다 4바이트 맞춤.</summary>
    private static byte[] ToDib(Screenshot.Picture p)
    {
        var stride = (p.Width * 3 + 3) & ~3;
        var dib = new byte[HeaderSize + stride * p.Height];
        BinaryPrimitives.WriteInt32LittleEndian(dib, HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), p.Width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), p.Height);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 24);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20), stride * p.Height);
        for (var y = 0; y < p.Height; y++)
        {
            var s = y * p.Width * 3;
            var d = HeaderSize + (p.Height - 1 - y) * stride;
            for (var x = 0; x < p.Width; x++, s += 3, d += 3)
            {
                dib[d] = p.Rgb[s + 2];
                dib[d + 1] = p.Rgb[s + 1];
                dib[d + 2] = p.Rgb[s];
            }
        }
        return dib;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClipboardFormatW")]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
}