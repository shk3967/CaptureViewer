using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace CaptureViewer.Core.Interop;

// DirectShow 에서 쓰는 것만 옮겨 둔 선언.
// GC573 의 오디오는 Windows 오디오 장치(엔드포인트)로 잡히지 않고 캡처 필터의 핀으로만 나온다 (11-27 확인).
// 그래서 Media Foundation 만으로는 소리를 못 받고 DirectShow 가 필요하다.
// ComImport 인터페이스는 상속이 vtable 에 반영되지 않으므로 부모 메서드까지 순서대로 다 적는다.

public static class DsGuids
{
    // 클래스
    public static readonly Guid SystemDeviceEnum = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    public static readonly Guid FilterGraph = new("E436EBB3-524F-11CE-9F53-0020AF0BA770");
    public static readonly Guid SampleGrabber = new("C1F400A0-3F08-11D3-9F0B-006008039E37");
    public static readonly Guid NullRenderer = new("C1F400A4-3F08-11D3-9F0B-006008039E37");

    // 장치 범주
    public static readonly Guid VideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
    public static readonly Guid AudioInputDeviceCategory = new("33D9A762-90C8-11D0-BD43-00A0C911CE86");
    public static readonly Guid KsCategoryCapture = new("65E8773D-8F56-11D0-A3B9-00A0C9223196");
    public static readonly Guid KsCategoryCrossbar = new("A799A801-A46D-11D0-A18C-00A02401DCD4");

    // 미디어 타입
    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    public static readonly Guid FormatVideoInfo = new("05589F80-C356-11CE-BF01-00AA0055595A");
    public static readonly Guid FormatVideoInfo2 = new("F72A76A0-EB0A-11D0-ACE4-0000C0CC16BA");
    public static readonly Guid FormatWaveFormatEx = new("05589F81-C356-11CE-BF01-00AA0055595A");

    // 핀 범주
    public static readonly Guid PropSetPin = new("9B00F101-1567-11D1-B3F1-00AA003761C5");
    public static readonly Guid PinCategoryCapture = new("FB6C4281-0353-11D1-905F-0000C0CC16BA");
    public static readonly Guid PinCategoryPreview = new("FB6C4282-0353-11D1-905F-0000C0CC16BA");
    public static readonly Guid PinCategoryAnalogVideoIn = new("FB6C4283-0353-11D1-905F-0000C0CC16BA");
}

public enum PinDirection
{
    Input = 0,
    Output = 1,
}

/// <summary>AM_MEDIA_TYPE. 포맷 블록(Format)은 CoTaskMem 이라 <see cref="DsMediaType.Free"/> 로 놓는다.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct AMMediaType
{
    public Guid MajorType;
    public Guid SubType;
    public int FixedSizeSamples;
    public int TemporalCompression;
    public uint SampleSize;
    public Guid FormatType;
    public IntPtr Unk;
    public uint FormatSize;
    public IntPtr Format;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct PinInfo
{
    public IntPtr Filter;   // AddRef 된 채로 온다 — 받은 쪽이 Release
    public PinDirection Direction;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string Name;
}

[ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICreateDevEnum
{
    [PreserveSig] int CreateClassEnumerator(ref Guid deviceClass, out IEnumMoniker? enumMoniker, int flags);
}

[ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPropertyBag
{
    [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] out object? value, IntPtr errorLog);
    [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] ref object value);
}

[ComImport, Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IBaseFilter
{
    // IPersist
    [PreserveSig] int GetClassID(out Guid classId);
    // IMediaFilter
    [PreserveSig] int Stop();
    [PreserveSig] int Pause();
    [PreserveSig] int Run(long start);
    [PreserveSig] int GetState(int msTimeout, out int state);
    [PreserveSig] int SetSyncSource(IntPtr clock);
    [PreserveSig] int GetSyncSource(out IntPtr clock);
    // IBaseFilter
    [PreserveSig] int EnumPins(out IEnumPins enumPins);
    [PreserveSig] int FindPin([MarshalAs(UnmanagedType.LPWStr)] string id, out IPin pin);
    [PreserveSig] int QueryFilterInfo(IntPtr info);
    [PreserveSig] int JoinFilterGraph(IntPtr graph, [MarshalAs(UnmanagedType.LPWStr)] string name);
    [PreserveSig] int QueryVendorInfo(out IntPtr vendorInfo);
}

/// <summary>필터 그래프 관리자의 IMediaFilter — 기준 시계를 떼어 내는 데만 쓴다.</summary>
[ComImport, Guid("56A86899-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMediaFilter
{
    [PreserveSig] int GetClassID(out Guid classId);
    [PreserveSig] int Stop();
    [PreserveSig] int Pause();
    [PreserveSig] int Run(long start);
    [PreserveSig] int GetState(int msTimeout, out int state);
    [PreserveSig] int SetSyncSource(IntPtr clock);
    [PreserveSig] int GetSyncSource(out IntPtr clock);
}

[ComImport, Guid("56A86892-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEnumPins
{
    [PreserveSig] int Next(int count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IPin[] pins, IntPtr fetched);
    [PreserveSig] int Skip(int count);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IEnumPins clone);
}

[ComImport, Guid("56A86891-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPin
{
    [PreserveSig] int Connect(IPin receivePin, IntPtr mediaType);
    [PreserveSig] int ReceiveConnection(IPin connector, IntPtr mediaType);
    [PreserveSig] int Disconnect();
    [PreserveSig] int ConnectedTo(out IPin pin);
    [PreserveSig] int ConnectionMediaType(IntPtr mediaType);
    [PreserveSig] int QueryPinInfo(out PinInfo info);
    [PreserveSig] int QueryDirection(out PinDirection direction);
    [PreserveSig] int QueryId(out IntPtr id);
    [PreserveSig] int QueryAccept(IntPtr mediaType);
    [PreserveSig] int EnumMediaTypes(out IntPtr enumMediaTypes);
    [PreserveSig] int QueryInternalConnections(IntPtr pins, ref int count);
    [PreserveSig] int EndOfStream();
    [PreserveSig] int BeginFlush();
    [PreserveSig] int EndFlush();
    [PreserveSig] int NewSegment(long start, long stop, double rate);
}

[ComImport, Guid("31EFAC30-515C-11D0-A9AA-00AA0061BE93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IKsPropertySet
{
    [PreserveSig] int Set(ref Guid propSet, int id, IntPtr instance, int instanceLength, IntPtr data, int dataLength);
    [PreserveSig] int Get(ref Guid propSet, int id, IntPtr instance, int instanceLength, IntPtr data, int dataLength, out int returned);
    [PreserveSig] int QuerySupported(ref Guid propSet, int id, out int support);
}

[ComImport, Guid("C6E13340-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAMStreamConfig
{
    [PreserveSig] int SetFormat(IntPtr mediaType);
    [PreserveSig] int GetFormat(out IntPtr mediaType);
    [PreserveSig] int GetNumberOfCapabilities(out int count, out int size);
    [PreserveSig] int GetStreamCaps(int index, out IntPtr mediaType, IntPtr streamConfigCaps);
}

[ComImport, Guid("56A868A9-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IGraphBuilder
{
    // IFilterGraph
    [PreserveSig] int AddFilter(IBaseFilter filter, [MarshalAs(UnmanagedType.LPWStr)] string name);
    [PreserveSig] int RemoveFilter(IBaseFilter filter);
    [PreserveSig] int EnumFilters(out IntPtr enumFilters);
    [PreserveSig] int FindFilterByName([MarshalAs(UnmanagedType.LPWStr)] string name, out IBaseFilter filter);
    [PreserveSig] int ConnectDirect(IPin output, IPin input, IntPtr mediaType);
    [PreserveSig] int Reconnect(IPin pin);
    [PreserveSig] int Disconnect(IPin pin);
    [PreserveSig] int SetDefaultSyncSource();
    // IGraphBuilder
    [PreserveSig] int Connect(IPin output, IPin input);
    [PreserveSig] int Render(IPin output);
    [PreserveSig] int RenderFile([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.LPWStr)] string? playList);
    [PreserveSig] int AddSourceFilter([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.LPWStr)] string name, out IBaseFilter filter);
    [PreserveSig] int SetLogFile(IntPtr file);
    [PreserveSig] int Abort();
    [PreserveSig] int ShouldOperationContinue();
}

/// <summary>
/// IMediaControl 은 IDispatch 파생이다. 늦은 바인딩을 피하려고 IUnknown 으로 선언하고
/// IDispatch 의 네 자리를 앞에 채워 vtable 순서를 맞춘다.
/// </summary>
[ComImport, Guid("56A868B1-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMediaControl
{
    [PreserveSig] int GetTypeInfoCount(out int count);
    [PreserveSig] int GetTypeInfo(int index, int lcid, out IntPtr typeInfo);
    [PreserveSig] int GetIDsOfNames(IntPtr riid, IntPtr names, int count, int lcid, IntPtr dispIds);
    [PreserveSig] int Invoke(int dispId, IntPtr riid, int lcid, short flags, IntPtr parameters, IntPtr result, IntPtr exceptionInfo, IntPtr argError);
    [PreserveSig] int Run();
    [PreserveSig] int Pause();
    [PreserveSig] int Stop();
    [PreserveSig] int GetState(int msTimeout, out int state);
}

[ComImport, Guid("6B652FFF-11FE-4FCE-92AD-0266B5D7C78F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISampleGrabber
{
    [PreserveSig] int SetOneShot([MarshalAs(UnmanagedType.Bool)] bool oneShot);
    [PreserveSig] int SetMediaType(IntPtr mediaType);
    [PreserveSig] int GetConnectedMediaType(IntPtr mediaType);
    [PreserveSig] int SetBufferSamples([MarshalAs(UnmanagedType.Bool)] bool buffer);
    [PreserveSig] int GetCurrentBuffer(ref int size, IntPtr buffer);
    [PreserveSig] int GetCurrentSample(out IntPtr sample);
    [PreserveSig] int SetCallback(ISampleGrabberCB? callback, int whichMethod);
}

[ComImport, Guid("0579154A-2B53-4994-B0D0-E773148EFF85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISampleGrabberCB
{
    /// <summary>pSample 은 IMediaSample* — 콜백 안에서만 유효하고 Release 하지 않는다.</summary>
    [PreserveSig] int SampleCB(double sampleTime, IntPtr sample);
    [PreserveSig] int BufferCB(double sampleTime, IntPtr buffer, int length);
}

/// <summary>AM_MEDIA_TYPE 포인터 다루기.</summary>
public static class DsMediaType
{
    public static AMMediaType Read(IntPtr pmt) => Marshal.PtrToStructure<AMMediaType>(pmt);

    /// <summary>포맷 블록과 pUnk 를 놓고, freeStruct 면 구조체 자체도 놓는다 (DeleteMediaType).</summary>
    public static void Free(IntPtr pmt, bool freeStruct = true)
    {
        if (pmt == IntPtr.Zero) return;
        var mt = Read(pmt);
        if (mt.Format != IntPtr.Zero) Marshal.FreeCoTaskMem(mt.Format);
        if (mt.Unk != IntPtr.Zero) Marshal.Release(mt.Unk);
        if (freeStruct) Marshal.FreeCoTaskMem(pmt);
    }
}
