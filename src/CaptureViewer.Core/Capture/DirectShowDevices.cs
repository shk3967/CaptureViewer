using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Capture;

/// <summary>DirectShow 장치 목록 · 핀 · 포맷 조회.</summary>
public static class DirectShowDevices
{
    public sealed record Device(string Name, string DisplayName, string? DevicePath);

    public sealed record Pin(string Name, PinDirection Direction, string? Category,
        IReadOnlyList<VideoFormat> Video, IReadOnlyList<AudioFormat> Audio, string? Note);

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(int reserved, out IBindCtx context);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int MkParseDisplayName(IBindCtx context, string name, out int eaten, out IMoniker moniker);

    /// <summary>범주(<see cref="DsGuids"/>)에 등록된 장치들.</summary>
    public static List<Device> Enumerate(Guid category)
    {
        var list = new List<Device>();
        var type = Type.GetTypeFromCLSID(DsGuids.SystemDeviceEnum, throwOnError: true)!;
        var devEnum = (ICreateDevEnum)Activator.CreateInstance(type)!;
        IEnumMoniker? monikers = null;
        try
        {
            // S_FALSE = 그 범주에 장치가 없다 (열거자도 null)
            if (devEnum.CreateClassEnumerator(ref category, out monikers, 0) != Com.S_OK || monikers is null) return list;

            var one = new IMoniker[1];
            while (monikers.Next(1, one, IntPtr.Zero) == Com.S_OK)
            {
                var moniker = one[0];
                try
                {
                    moniker.GetDisplayName(null!, null, out var display);
                    var iid = typeof(IPropertyBag).GUID;
                    moniker.BindToStorage(null!, null, ref iid, out var bagObj);
                    var bag = (IPropertyBag)bagObj;
                    try
                    {
                        list.Add(new Device(ReadString(bag, "FriendlyName") ?? "(이름 없음)", display, ReadString(bag, "DevicePath")));
                    }
                    finally { Com.Release(bag); }
                }
                finally { Com.Release(moniker); }
            }
        }
        finally
        {
            Com.Release(monikers);
            Com.Release(devEnum);
        }
        return list;
    }

    private static string? ReadString(IPropertyBag bag, string name) =>
        bag.Read(name, out var value, IntPtr.Zero) == Com.S_OK ? value as string : null;

    /// <summary>모니커 표시 이름으로 필터를 만든다. 쓴 뒤 <see cref="Com.Release(object?)"/>.</summary>
    public static IBaseFilter BindFilter(string displayName)
    {
        Com.Check(CreateBindCtx(0, out var context), "CreateBindCtx");
        try
        {
            Com.Check(MkParseDisplayName(context, displayName, out _, out var moniker), "MkParseDisplayName");
            try
            {
                var iid = typeof(IBaseFilter).GUID;
                moniker.BindToObject(context, null, ref iid, out var filter);
                return (IBaseFilter)filter;
            }
            finally { Com.Release(moniker); }
        }
        finally { Com.Release(context); }
    }

    /// <summary>필터의 핀을 모두 꺼낸다. 받은 핀은 부른 쪽이 놓는다.</summary>
    public static List<IPin> GetPins(IBaseFilter filter)
    {
        var pins = new List<IPin>();
        Com.Check(filter.EnumPins(out var e), "EnumPins");
        try
        {
            var one = new IPin[1];
            while (e.Next(1, one, IntPtr.Zero) == Com.S_OK) pins.Add(one[0]);
        }
        finally { Com.Release(e); }
        return pins;
    }

    public static (string Name, PinDirection Direction) GetPinInfo(IPin pin)
    {
        Com.Check(pin.QueryPinInfo(out var info), "QueryPinInfo");
        Com.Release(info.Filter);
        return (info.Name, info.Direction);
    }

    /// <summary>핀 범주 (캡처 · 미리보기 등). 드라이버가 안 알려 주면 null.</summary>
    public static Guid? GetPinCategory(IPin pin)
    {
        if (pin is not IKsPropertySet props) return null;
        var set = DsGuids.PropSetPin;
        var buf = Marshal.AllocCoTaskMem(16);
        try
        {
            return props.Get(ref set, 0, IntPtr.Zero, 0, buf, 16, out var got) == Com.S_OK && got == 16
                ? Marshal.PtrToStructure<Guid>(buf)
                : null;
        }
        finally { Marshal.FreeCoTaskMem(buf); }
    }

    public static string CategoryName(Guid? category) => category switch
    {
        null => "?",
        var g when g == DsGuids.PinCategoryCapture => "캡처",
        var g when g == DsGuids.PinCategoryPreview => "미리보기",
        var g when g == DsGuids.PinCategoryAnalogVideoIn => "아날로그 입력",
        var g => g.Value.ToString("B"),
    };

    /// <summary>장치의 핀 · 포맷을 한 번에 훑는다 (프로브 출력용).</summary>
    public static List<Pin> Describe(IBaseFilter filter)
    {
        var result = new List<Pin>();
        foreach (var pin in GetPins(filter))
        {
            try
            {
                var (name, dir) = GetPinInfo(pin);
                var category = dir == PinDirection.Output ? CategoryName(GetPinCategory(pin)) : null;
                var video = new List<VideoFormat>();
                var audio = new List<AudioFormat>();
                string? note = null;
                if (dir == PinDirection.Output)
                {
                    if (pin is IAMStreamConfig config) ReadCaps(config, video, audio);
                    else note = "IAMStreamConfig 없음";
                }
                result.Add(new Pin(name, dir, category, video, audio, note));
            }
            finally { Com.Release(pin); }
        }
        return result;
    }

    // VIDEO_STREAM_CONFIG_CAPS 의 MinFrameInterval 위치 (LONGLONG 정렬로 100 → 104)
    private const int CapsMinFrameIntervalOffset = 104;
    private const int VideoCapsSize = 128;

    public static void ReadCaps(IAMStreamConfig config, List<VideoFormat> video, List<AudioFormat> audio)
    {
        Com.Check(config.GetNumberOfCapabilities(out var count, out var size), "GetNumberOfCapabilities");
        var caps = Marshal.AllocCoTaskMem(Math.Max(size, VideoCapsSize));
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (config.GetStreamCaps(i, out var pmt, caps) != Com.S_OK) continue;
                try
                {
                    var mt = DsMediaType.Read(pmt);
                    if (mt.MajorType == DsGuids.MediaTypeVideo && TryReadVideo(mt, i, out var vf))
                    {
                        double? max = null;
                        if (size >= VideoCapsSize)
                        {
                            var minInterval = Marshal.ReadInt64(caps, CapsMinFrameIntervalOffset);
                            if (minInterval > 0) max = 10_000_000.0 / minInterval;
                        }
                        video.Add(vf with { MaxFps = max });
                    }
                    else if (mt.MajorType == DsGuids.MediaTypeAudio && TryReadAudio(mt, i, out var af))
                    {
                        audio.Add(af);
                    }
                }
                finally { DsMediaType.Free(pmt); }
            }
        }
        finally { Marshal.FreeCoTaskMem(caps); }
    }

    // VIDEOINFOHEADER: AvgTimePerFrame @40, BITMAPINFOHEADER @48 · VIDEOINFOHEADER2: BITMAPINFOHEADER @72
    private const int AvgTimePerFrameOffset = 40;

    public static bool TryReadVideo(AMMediaType mt, int index, out VideoFormat format)
    {
        format = null!;
        int bmi;
        if (mt.FormatType == DsGuids.FormatVideoInfo) bmi = 48;
        else if (mt.FormatType == DsGuids.FormatVideoInfo2) bmi = 72;
        else return false;
        if (mt.Format == IntPtr.Zero || mt.FormatSize < bmi + 12) return false;

        var avg = Marshal.ReadInt64(mt.Format, AvgTimePerFrameOffset);
        var width = Marshal.ReadInt32(mt.Format, bmi + 4);
        var height = Math.Abs(Marshal.ReadInt32(mt.Format, bmi + 8));
        format = new VideoFormat(index, mt.SubType, width, height, avg > 0 ? 10_000_000.0 / avg : 0);
        return true;
    }

    /// <summary>포맷 블록의 AvgTimePerFrame 을 바꾼다 (SetFormat 전에 원하는 FPS 로).</summary>
    public static void SetAvgTimePerFrame(AMMediaType mt, double fps)
    {
        if (mt.FormatType != DsGuids.FormatVideoInfo && mt.FormatType != DsGuids.FormatVideoInfo2) return;
        Marshal.WriteInt64(mt.Format, AvgTimePerFrameOffset, (long)Math.Round(10_000_000.0 / fps));
    }

    public static bool TryReadAudio(AMMediaType mt, int index, out AudioFormat format)
    {
        format = null!;
        if (mt.FormatType != DsGuids.FormatWaveFormatEx || mt.Format == IntPtr.Zero || mt.FormatSize < 16) return false;
        format = new AudioFormat(index,
            FormatTag: (ushort)Marshal.ReadInt16(mt.Format, 0),
            Channels: (ushort)Marshal.ReadInt16(mt.Format, 2),
            SampleRate: Marshal.ReadInt32(mt.Format, 4),
            BitsPerSample: (ushort)Marshal.ReadInt16(mt.Format, 14));
        return true;
    }
}
