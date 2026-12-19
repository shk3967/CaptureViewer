namespace CaptureViewer.Core.Capture;

/// <summary>장치가 내주는 영상 포맷 하나.</summary>
/// <param name="Index">DirectShow 는 GetStreamCaps 번호, Media Foundation 은 네이티브 타입 번호.</param>
/// <param name="MaxFps">DirectShow 의 VIDEO_STREAM_CONFIG_CAPS 최소 프레임 간격에서 구한 값(없으면 null).</param>
public sealed record VideoFormat(int Index, Guid Subtype, int Width, int Height, double Fps, double? MaxFps = null)
{
    public string SubtypeName => MediaSubtype.Name(Subtype);

    public override string ToString()
    {
        var max = MaxFps is { } m && Math.Abs(m - Fps) > 0.01 ? $" (최대 {m:0.##})" : "";
        return $"{SubtypeName,-6} {Width}x{Height} @ {Fps:0.##}{max}";
    }
}

/// <summary>장치가 내주는 오디오 포맷 하나.</summary>
public sealed record AudioFormat(int Index, int FormatTag, int Channels, int SampleRate, int BitsPerSample)
{
    public string TagName => FormatTag switch
    {
        1 => "PCM",
        3 => "Float",
        0xFFFE => "Ext",
        _ => $"0x{FormatTag:X}",
    };

    public override string ToString() => $"{TagName,-5} {SampleRate} Hz · {Channels}ch · {BitsPerSample}bit";
}

/// <summary>미디어 서브타입 GUID 를 사람이 읽는 이름으로.</summary>
public static class MediaSubtype
{
    // FOURCC 서브타입의 공통 꼬리 {xxxxxxxx-0000-0010-8000-00AA00389B71}
    private static readonly byte[] FourCcTail = new Guid("00000000-0000-0010-8000-00AA00389B71").ToByteArray()[4..];

    private static readonly Dictionary<Guid, string> Known = new()
    {
        [new Guid("E436EB7D-524F-11CE-9F53-0020AF0BA770")] = "RGB24",
        [new Guid("E436EB7E-524F-11CE-9F53-0020AF0BA770")] = "RGB32",
        [new Guid("773C9AC0-3274-11D0-B724-00AA006C1A01")] = "ARGB32",
        [new Guid("00000014-0000-0010-8000-00AA00389B71")] = "RGB24",   // MF (D3DFMT_R8G8B8)
        [new Guid("00000015-0000-0010-8000-00AA00389B71")] = "ARGB32",  // MF (D3DFMT_A8R8G8B8)
        [new Guid("00000016-0000-0010-8000-00AA00389B71")] = "RGB32",   // MF (D3DFMT_X8R8G8B8)
    };

    public static string Name(Guid subtype)
    {
        if (Known.TryGetValue(subtype, out var name)) return name;

        var bytes = subtype.ToByteArray();
        if (bytes.AsSpan(4).SequenceEqual(FourCcTail))
        {
            var cc = bytes.AsSpan(0, 4);
            var printable = true;
            foreach (var b in cc) printable &= b is >= 0x20 and < 0x7F;
            if (printable) return System.Text.Encoding.ASCII.GetString(cc).TrimEnd();
            return $"0x{BitConverter.ToUInt32(bytes, 0):X}";
        }
        return subtype.ToString("B");
    }

    public static Guid FromFourCc(string fourCc)
    {
        if (fourCc.Length != 4) throw new ArgumentException("FOURCC 는 네 글자다", nameof(fourCc));
        var bytes = new Guid("00000000-0000-0010-8000-00AA00389B71").ToByteArray();
        System.Text.Encoding.ASCII.GetBytes(fourCc.ToUpperInvariant(), 0, 4, bytes, 0);
        return new Guid(bytes);
    }
}
