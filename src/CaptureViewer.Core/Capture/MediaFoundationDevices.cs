using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Capture;

/// <summary>Media Foundation 영상 캡처 장치 목록 · 열기.</summary>
public static class MediaFoundationDevices
{
    public sealed record Device(int Index, string Name, string SymbolicLink);

    /// <summary>MFStartup · MFShutdown 은 짝을 맞춰 부른다 (MF 가 횟수를 센다).</summary>
    public static void Startup() => Com.Check(Mf.MFStartup(Mf.Version, 0), "MFStartup");

    public static void Shutdown() => Mf.MFShutdown();

    public static List<Device> Enumerate()
    {
        var activates = EnumerateActivates();
        try
        {
            return activates.Select((a, i) => new Device(i,
                GetString(a, MfGuids.DevSourceFriendlyName) ?? "(이름 없음)",
                GetString(a, MfGuids.DevSourceVidcapSymbolicLink) ?? "")).ToList();
        }
        finally { foreach (var a in activates) Com.Release(a); }
    }

    /// <summary>영상 캡처 장치의 IMFActivate 들. 받은 쪽이 놓는다.</summary>
    public static List<IMFActivate> EnumerateActivates()
    {
        Com.Check(Mf.MFCreateAttributes(out var attrs, 1), "MFCreateAttributes");
        try
        {
            var key = MfGuids.DevSourceType;
            var vidcap = MfGuids.DevSourceTypeVidcap;
            Com.Check(attrs.SetGUID(ref key, ref vidcap), "SetGUID(SOURCE_TYPE)");
            Com.Check(Mf.MFEnumDeviceSources(attrs, out var array, out var count), "MFEnumDeviceSources");

            var list = new List<IMFActivate>((int)count);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var p = Marshal.ReadIntPtr(array, i * IntPtr.Size);
                    list.Add((IMFActivate)Marshal.GetObjectForIUnknown(p));
                    Marshal.Release(p);   // GetObjectForIUnknown 이 따로 AddRef 한다
                }
            }
            finally { Marshal.FreeCoTaskMem(array); }
            return list;
        }
        finally { Com.Release(attrs); }
    }

    private static string? GetString(IMFActivate a, Guid key)
    {
        if (a.GetAllocatedString(ref key, out var p, out _) != Com.S_OK) return null;
        return Com.TakeString(p);
    }

    /// <summary>미디어 타입 포인터(IMFMediaType*)에서 영상 포맷을 읽는다.</summary>
    public static VideoFormat? ReadVideoType(IntPtr mediaType, int index)
    {
        var attrs = (IMFAttributes)Marshal.GetObjectForIUnknown(mediaType);
        try
        {
            var kMajor = MfGuids.MtMajorType;
            if (attrs.GetGUID(ref kMajor, out var major) != Com.S_OK || major != MfGuids.MediaTypeVideo) return null;
            var kSub = MfGuids.MtSubtype;
            attrs.GetGUID(ref kSub, out var subtype);
            var kSize = MfGuids.MtFrameSize;
            attrs.GetUINT64(ref kSize, out var size);
            var kRate = MfGuids.MtFrameRate;
            attrs.GetUINT64(ref kRate, out var rate);

            var (w, h) = Mf.Split(size);
            var (num, den) = Mf.Split(rate);
            return new VideoFormat(index, subtype, (int)w, (int)h, den == 0 ? 0 : (double)num / den);
        }
        finally { Com.Release(attrs); }
    }
}

/// <summary>
/// 열린 MF 캡처 장치 하나 (소스 + 소스 리더). 변환기를 끄고(네이티브 포맷 그대로) 저지연 모드로 연다.
/// </summary>
public sealed class MfCaptureSession : IDisposable
{
    private IMFActivate? _activate;
    private object? _source;

    public IMFSourceReader Reader { get; }
    public string Name { get; }

    private MfCaptureSession(IMFActivate activate, object source, IMFSourceReader reader, string name)
    {
        _activate = activate;
        _source = source;
        Reader = reader;
        Name = name;
    }

    /// <summary>장치 번호(<see cref="MediaFoundationDevices.Enumerate"/> 순서)로 연다.</summary>
    public static MfCaptureSession Open(int deviceIndex)
    {
        var activates = MediaFoundationDevices.EnumerateActivates();
        if (deviceIndex < 0 || deviceIndex >= activates.Count)
        {
            foreach (var a in activates) Com.Release(a);
            throw new ArgumentOutOfRangeException(nameof(deviceIndex), $"MF 장치 {deviceIndex} 번이 없다 (모두 {activates.Count}개)");
        }
        for (var i = 0; i < activates.Count; i++) if (i != deviceIndex) Com.Release(activates[i]);

        var activate = activates[deviceIndex];
        var nameKey = MfGuids.DevSourceFriendlyName;
        var name = activate.GetAllocatedString(ref nameKey, out var np, out _) == Com.S_OK ? Com.TakeString(np) ?? "" : "";

        var iid = MfGuids.IidMediaSource;
        var hr = activate.ActivateObject(ref iid, out var source);
        if (hr < 0)
        {
            Com.Release(activate);
            Com.Check(hr, "ActivateObject(장치 열기)");
        }

        Com.Check(Mf.MFCreateAttributes(out var attrs, 2), "MFCreateAttributes");
        try
        {
            var kConv = MfGuids.ReadWriteDisableConverters;
            attrs.SetUINT32(ref kConv, 1);
            var kLow = MfGuids.LowLatency;
            attrs.SetUINT32(ref kLow, 1);
            hr = Mf.MFCreateSourceReaderFromMediaSource(source, attrs, out var reader);
            if (hr < 0)
            {
                activate.ShutdownObject();
                Com.Release(source);
                Com.Release(activate);
                Com.Check(hr, "MFCreateSourceReaderFromMediaSource");
            }
            return new MfCaptureSession(activate, source, reader, name);
        }
        finally { Com.Release(attrs); }
    }

    /// <summary>첫 영상 스트림의 네이티브 포맷 전부.</summary>
    public List<VideoFormat> NativeVideoFormats()
    {
        var list = new List<VideoFormat>();
        for (uint i = 0; ; i++)
        {
            var hr = Reader.GetNativeMediaType(Mf.FirstVideoStream, i, out var mt);
            if (hr == Mf.NoMoreTypes) break;
            Com.Check(hr, "GetNativeMediaType");
            try
            {
                if (MediaFoundationDevices.ReadVideoType(mt, (int)i) is { } f) list.Add(f);
            }
            finally { Com.Release(mt); }
        }
        return list;
    }

    /// <summary>네이티브 포맷 번호로 고른다.</summary>
    public void SelectNativeFormat(int index)
    {
        Com.Check(Reader.GetNativeMediaType(Mf.FirstVideoStream, (uint)index, out var mt), "GetNativeMediaType");
        try
        {
            Com.Check(Reader.SetCurrentMediaType(Mf.FirstVideoStream, IntPtr.Zero, mt), "SetCurrentMediaType");
        }
        finally { Com.Release(mt); }
        Com.Check(Reader.SetStreamSelection(Mf.AllStreams, false), "SetStreamSelection(전체 끄기)");
        Com.Check(Reader.SetStreamSelection(Mf.FirstVideoStream, true), "SetStreamSelection(영상)");
    }

    public void Dispose()
    {
        Com.Release(Reader);
        if (_activate is not null)
        {
            _activate.ShutdownObject();   // 소스를 내려야 장치가 풀린다
            Com.Release(_source);
            Com.Release(_activate);
            _activate = null;
            _source = null;
        }
    }
}
