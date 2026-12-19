using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Capture;

/// <summary>DirectShow 그래프를 짜는 데 쓰는 공용 조각.</summary>
public static class DsGraph
{
    public static object Create(Guid clsid) =>
        Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, throwOnError: true)!)!;

    /// <summary>
    /// 영상 입력 범주 → WDM 캡처 범주 순서로 이름 일부가 맞는 장치를 찾는다.
    /// orFirst 면 없을 때 영상 입력 범주의 첫 장치 — 설정의 기본값("AVerMedia")이 맞지 않는 PC 에서도 무언가는 띄운다.
    /// </summary>
    public static DirectShowDevices.Device FindDevice(string namePart, bool orFirst = false)
    {
        foreach (var cat in new[] { DsGuids.VideoInputDeviceCategory, DsGuids.KsCategoryCapture })
        {
            var d = DirectShowDevices.Enumerate(cat).FirstOrDefault(x => x.Name.Contains(namePart, StringComparison.OrdinalIgnoreCase));
            if (d is not null) return d;
        }
        if (orFirst && DirectShowDevices.Enumerate(DsGuids.VideoInputDeviceCategory).FirstOrDefault() is { } first) return first;
        throw new InvalidOperationException($"캡처 장치 \"{namePart}\" 를 찾지 못했어요");
    }

    /// <summary>GetStreamCaps 의 capsIndex 번 포맷을 fps 로 바꿔 핀에 건다 (연결 전에 불러야 한다).</summary>
    public static void SetVideoFormat(IAMStreamConfig config, int capsIndex, double fps)
    {
        Com.Check(config.GetNumberOfCapabilities(out _, out var size), "GetNumberOfCapabilities");
        var caps = Marshal.AllocCoTaskMem(Math.Max(size, 128));
        try
        {
            Com.Check(config.GetStreamCaps(capsIndex, out var pmt, caps), "GetStreamCaps");
            try
            {
                DirectShowDevices.SetAvgTimePerFrame(DsMediaType.Read(pmt), fps);
                Com.Check(config.SetFormat(pmt), "SetFormat");
            }
            finally { DsMediaType.Free(pmt); }
        }
        finally { Marshal.FreeCoTaskMem(caps); }
    }

    /// <summary>GetStreamCaps 의 capsIndex 번 포맷을 그대로 핀에 건다 (소리 등 · 연결 전에 불러야 한다).</summary>
    public static void SetCapsFormat(IAMStreamConfig config, int capsIndex)
    {
        Com.Check(config.GetNumberOfCapabilities(out _, out var size), "GetNumberOfCapabilities");
        var caps = Marshal.AllocCoTaskMem(Math.Max(size, 128));
        try
        {
            Com.Check(config.GetStreamCaps(capsIndex, out var pmt, caps), "GetStreamCaps");
            try { Com.Check(config.SetFormat(pmt), "SetFormat"); }
            finally { DsMediaType.Free(pmt); }
        }
        finally { Marshal.FreeCoTaskMem(caps); }
    }

    public static IPin FindPin(IBaseFilter filter, PinDirection direction, List<object> keepAlive)
    {
        IPin? found = null;
        foreach (var pin in DirectShowDevices.GetPins(filter))
        {
            keepAlive.Add(pin);
            if (found is null && DirectShowDevices.GetPinInfo(pin).Direction == direction) found = pin;
        }
        return found ?? throw new InvalidOperationException($"{direction} 핀이 없어요");
    }

    /// <summary>SampleGrabber 가 실제로 연결된 미디어 타입 (연결 뒤에 부른다).</summary>
    public static T? ReadConnected<T>(ISampleGrabber grabber, Func<AMMediaType, T?> read)
    {
        var pmt = Marshal.AllocCoTaskMem(Marshal.SizeOf<AMMediaType>());
        try
        {
            if (grabber.GetConnectedMediaType(pmt) != Com.S_OK) return default;
            try { return read(DsMediaType.Read(pmt)); }
            finally { DsMediaType.Free(pmt, freeStruct: false); }
        }
        finally { Marshal.FreeCoTaskMem(pmt); }
    }
}
