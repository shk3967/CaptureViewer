using System.Runtime.InteropServices;

namespace CaptureViewer.Core.Interop;

// 녹화(인코더 MFT · MP4 싱크 라이터)에 쓰는 Media Foundation 선언 — 필요한 것만 직접 옮긴다(12-14).
// 미디어 타입 · 샘플은 다른 인터페이스에 넘길 때 포인터(IntPtr)로 다룬다 — 기존 소스 리더 선언과 같은 방식.
// 인터페이스 상속은 C# ComImport 로 표현되지 않아 IMFAttributes 메서드를 파생 인터페이스마다 다시 적는다(vtable 순서).

public static class MfEnc
{
    // 미디어 타입 키
    public static readonly Guid MtInterlaceMode = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    public static readonly Guid MtAvgBitrate = new("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
    public static readonly Guid MtMpegSequenceHeader = new("3C036DE7-3AD0-4C9E-9216-EE6D6AC21CB3");
    public static readonly Guid MtPixelAspectRatio = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");
    public static readonly Guid MtMaxKeyframeSpacing = new("C16EB52B-73A1-476F-8D62-839D6A020652");
    public static readonly Guid MtAudioNumChannels = new("37E48BF5-645E-4C5B-89DE-ADA9E29B696A");
    public static readonly Guid MtAudioSamplesPerSecond = new("5FAEEAE7-0290-4C31-9E8A-C534F68D9DBA");
    public static readonly Guid MtAudioBitsPerSample = new("F2DEB57F-40FA-4764-AA33-ED4F2D1FF669");
    public static readonly Guid MtAudioBlockAlignment = new("322DE230-9EEB-43BD-AB7A-FF412251541D");
    public static readonly Guid MtAudioAvgBytesPerSecond = new("1AAB75C8-CFEF-451C-AB95-AC034B8E1731");
    public static readonly Guid MtAacPayloadType = new("BFBABE79-7434-4D1C-94F0-72A3B9E17188");
    public static readonly Guid MtAacProfileLevel = new("7632F0E6-9538-4D61-ACDA-EA29C8C14456");

    // 타입 값
    public static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    public static readonly Guid VideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    public static readonly Guid VideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    public static readonly Guid VideoFormatHevc = new("43564548-0000-0010-8000-00AA00389B71");
    public static readonly Guid AudioFormatPcm = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid AudioFormatAac = new("00001610-0000-0010-8000-00AA00389B71");

    // MFT
    public static readonly Guid CategoryVideoEncoder = new("F79EAC7D-E545-4387-BDEE-D647D7BDE42A");
    public static readonly Guid CategoryAudioEncoder = new("91C64BD0-F91E-4D8C-9276-DB248279D975");
    public static readonly Guid TransformAsyncUnlock = new("E5666D6B-3422-4EB6-A421-DA7DB1F8E207");
    public static readonly Guid SampleCleanPoint = new("9CDF01D8-A0F0-43BA-B077-EAA06CBD728A");
    public static readonly Guid IidTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");
    public static readonly Guid IidMediaType = new("44AE0FA8-EA31-4109-8D2E-4CAE4997C555");
    public static readonly Guid IidCodecApi = new("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA");

    // 싱크 라이터
    public static readonly Guid SinkWriterDisableThrottling = new("08B845D8-2B74-4AFE-9D53-BE16D2D5AE4F");
    public static readonly Guid ReadWriteDisableConverters = new("98D5B065-1374-4847-8D5D-31520FEE7156");
    public static readonly Guid TranscodeContainerType = new("150FF23F-4ABC-478B-AC4F-E1916FBA1CCA");
    public static readonly Guid ContainerTypeMpeg4 = new("DC6CD05D-B9D0-40EF-BD35-FA622C1AB28A");

    // 코덱 API (ICodecAPI.SetValue)
    public static readonly Guid CodecGopSize = new("95F31B26-95A4-41AA-9303-246A7FC6EEF1");
    public static readonly Guid CodecBPictureCount = new("8D390AAC-DC5C-4200-B57F-814D04BABAB2");
    public static readonly Guid CodecLowLatency = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    public static readonly Guid CodecRateControlMode = new("1C0608E9-370C-4710-8A58-CB6181C42423");
    public static readonly Guid CodecMeanBitRate = new("F7222374-2144-4815-B550-A37F8E12EE52");
    public static readonly Guid CodecForceKeyFrame = new("398C1B98-8353-475A-9EF2-8F265D260345");

    public const uint EnumSyncMft = 0x1, EnumAsyncMft = 0x2, EnumHardware = 0x4, EnumSortAndFilter = 0x40;
    public const int MessageCommandFlush = 0, MessageCommandDrain = 1;
    public const int MessageBeginStreaming = 0x10000000, MessageEndStreaming = 0x10000001,
        MessageEndOfStream = 0x10000002, MessageStartOfStream = 0x10000003;
    public const uint EventNeedInput = 601, EventHaveOutput = 602, EventDrainComplete = 603;
    public const uint EventFlagNoWait = 1;
    public const uint OutputProvidesSamples = 0x100, OutputCanProvideSamples = 0x200;

    public const int ENeedMoreInput = unchecked((int)0xC00D6D72);
    public const int EStreamChange = unchecked((int)0xC00D6D61);
    public const int ENoEventsAvailable = unchecked((int)0xC00D3E80);

    [StructLayout(LayoutKind.Sequential)]
    public struct RegisterTypeInfo(Guid major, Guid sub)
    {
        public Guid Major = major;
        public Guid Subtype = sub;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OutputStreamInfo
    {
        public uint Flags, Size, Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OutputDataBuffer
    {
        public uint StreamId;
        public IntPtr Sample;   // IMFSample*
        public uint Status;
        public IntPtr Events;   // IMFCollection*
    }

    /// <summary>VARIANT (ICodecAPI 값) — UI4 · BOOL 만 쓴다.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint UInt;
        [FieldOffset(8)] public short Bool;

        public static Variant UI4(uint v) => new() { Type = 19 /* VT_UI4 */, UInt = v };
        public static Variant Boolean(bool v) => new() { Type = 11 /* VT_BOOL */, Bool = (short)(v ? -1 : 0) };
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFTEnumEx(Guid category, uint flags, ref RegisterTypeInfo input, ref RegisterTypeInfo output,
        out IntPtr activates, out uint count);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out IntPtr mediaType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateSample(out IMFSample sample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMemoryBuffer(uint maxLength, out IMFMediaBuffer buffer);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int MFCreateSinkWriterFromURL(string url, IntPtr byteStream, IMFAttributes? attributes, out IMFSinkWriter writer);

    /// <summary>객체의 iid 인터페이스 포인터 (AddRef 됨 — Marshal.Release 로 놓는다).</summary>
    public static IntPtr Query(object o, Guid iid)
    {
        var unk = Marshal.GetIUnknownForObject(o);
        try
        {
            Com.Check(Marshal.QueryInterface(unk, in iid, out var p), "QueryInterface");
            return p;
        }
        finally { Marshal.Release(unk); }
    }

    /// <summary>IMFMediaType* 를 IMFAttributes 로 (RCW — 포인터의 참조는 그대로 둔다).</summary>
    public static IMFAttributes Attributes(IntPtr mediaType) => (IMFAttributes)Marshal.GetObjectForIUnknown(mediaType);

    /// <summary>새 미디어 타입 (IMFMediaType* · IMFAttributes 로 값을 채운다).</summary>
    public static (IntPtr Ptr, IMFAttributes Attrs) NewMediaType()
    {
        Com.Check(MFCreateMediaType(out var p), "MFCreateMediaType");
        return (p, Attributes(p));
    }

    public static void Set(IMFAttributes a, Guid key, uint value) => Com.Check(a.SetUINT32(ref key, value), "SetUINT32");
    public static void Set(IMFAttributes a, Guid key, Guid value) => Com.Check(a.SetGUID(ref key, ref value), "SetGUID");
    public static void Set(IMFAttributes a, Guid key, uint hi, uint lo) => Com.Check(a.SetUINT64(ref key, ((ulong)hi << 32) | lo), "SetUINT64");
}

[ComImport, Guid("BF94C121-5B05-4E6F-8000-BA598961414D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFTransform
{
    [PreserveSig] int GetStreamLimits(out uint inMin, out uint inMax, out uint outMin, out uint outMax);
    [PreserveSig] int GetStreamCount(out uint inputs, out uint outputs);
    [PreserveSig] int GetStreamIDs(uint inSize, IntPtr inIds, uint outSize, IntPtr outIds);
    [PreserveSig] int GetInputStreamInfo(uint stream, IntPtr info);
    [PreserveSig] int GetOutputStreamInfo(uint stream, out MfEnc.OutputStreamInfo info);
    [PreserveSig] int GetAttributes(out IMFAttributes attributes);
    [PreserveSig] int GetInputStreamAttributes(uint stream, out IMFAttributes attributes);
    [PreserveSig] int GetOutputStreamAttributes(uint stream, out IMFAttributes attributes);
    [PreserveSig] int DeleteInputStream(uint stream);
    [PreserveSig] int AddInputStreams(uint count, IntPtr ids);
    [PreserveSig] int GetInputAvailableType(uint stream, uint index, out IntPtr type);
    [PreserveSig] int GetOutputAvailableType(uint stream, uint index, out IntPtr type);
    [PreserveSig] int SetInputType(uint stream, IntPtr type, uint flags);
    [PreserveSig] int SetOutputType(uint stream, IntPtr type, uint flags);
    [PreserveSig] int GetInputCurrentType(uint stream, out IntPtr type);
    [PreserveSig] int GetOutputCurrentType(uint stream, out IntPtr type);
    [PreserveSig] int GetInputStatus(uint stream, out uint flags);
    [PreserveSig] int GetOutputStatus(out uint flags);
    [PreserveSig] int SetOutputBounds(long lower, long upper);
    [PreserveSig] int ProcessEvent(uint stream, IntPtr mediaEvent);
    [PreserveSig] int ProcessMessage(int message, IntPtr param);
    [PreserveSig] int ProcessInput(uint stream, IntPtr sample, uint flags);
    [PreserveSig] int ProcessOutput(uint flags, uint count, ref MfEnc.OutputDataBuffer buffers, out uint status);
}

[ComImport, Guid("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFMediaEventGenerator
{
    [PreserveSig] int GetEvent(uint flags, out IMFMediaEvent mediaEvent);
    [PreserveSig] int BeginGetEvent(IntPtr callback, IntPtr state);
    [PreserveSig] int EndGetEvent(IntPtr result, out IMFMediaEvent mediaEvent);
    [PreserveSig] int QueueEvent(uint type, ref Guid extended, int status, IntPtr value);
}

[ComImport, Guid("DF598932-F10C-4E39-BBA2-C308F101DAA3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFMediaEvent
{
    [PreserveSig] int GetItem(ref Guid key, IntPtr value);
    [PreserveSig] int GetItemType(ref Guid key, out int type);
    [PreserveSig] int CompareItem(ref Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [PreserveSig] int Compare(IntPtr theirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [PreserveSig] int GetUINT32(ref Guid key, out uint value);
    [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
    [PreserveSig] int GetDouble(ref Guid key, out double value);
    [PreserveSig] int GetGUID(ref Guid key, out Guid value);
    [PreserveSig] int GetStringLength(ref Guid key, out uint length);
    [PreserveSig] int GetString(ref Guid key, IntPtr buffer, uint size, out uint length);
    [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
    [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
    [PreserveSig] int GetBlob(ref Guid key, IntPtr buffer, uint size, out uint written);
    [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr buffer, out uint size);
    [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr value);
    [PreserveSig] int SetItem(ref Guid key, IntPtr value);
    [PreserveSig] int DeleteItem(ref Guid key);
    [PreserveSig] int DeleteAllItems();
    [PreserveSig] int SetUINT32(ref Guid key, uint value);
    [PreserveSig] int SetUINT64(ref Guid key, ulong value);
    [PreserveSig] int SetDouble(ref Guid key, double value);
    [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
    [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [PreserveSig] int SetBlob(ref Guid key, IntPtr buffer, uint size);
    [PreserveSig] int SetUnknown(ref Guid key, IntPtr value);
    [PreserveSig] int LockStore();
    [PreserveSig] int UnlockStore();
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
    [PreserveSig] int CopyAllItems(IntPtr destination);
    // IMFMediaEvent
    [PreserveSig] int GetEventType(out uint type);   // GetType (object.GetType 와 겹쳐 이름만 바꿈)
    [PreserveSig] int GetExtendedType(out Guid type);
    [PreserveSig] int GetStatus(out int status);
    [PreserveSig] int GetValue(IntPtr value);
}

[ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFSample
{
    [PreserveSig] int GetItem(ref Guid key, IntPtr value);
    [PreserveSig] int GetItemType(ref Guid key, out int type);
    [PreserveSig] int CompareItem(ref Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [PreserveSig] int Compare(IntPtr theirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [PreserveSig] int GetUINT32(ref Guid key, out uint value);
    [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
    [PreserveSig] int GetDouble(ref Guid key, out double value);
    [PreserveSig] int GetGUID(ref Guid key, out Guid value);
    [PreserveSig] int GetStringLength(ref Guid key, out uint length);
    [PreserveSig] int GetString(ref Guid key, IntPtr buffer, uint size, out uint length);
    [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
    [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
    [PreserveSig] int GetBlob(ref Guid key, IntPtr buffer, uint size, out uint written);
    [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr buffer, out uint size);
    [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr value);
    [PreserveSig] int SetItem(ref Guid key, IntPtr value);
    [PreserveSig] int DeleteItem(ref Guid key);
    [PreserveSig] int DeleteAllItems();
    [PreserveSig] int SetUINT32(ref Guid key, uint value);
    [PreserveSig] int SetUINT64(ref Guid key, ulong value);
    [PreserveSig] int SetDouble(ref Guid key, double value);
    [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
    [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [PreserveSig] int SetBlob(ref Guid key, IntPtr buffer, uint size);
    [PreserveSig] int SetUnknown(ref Guid key, IntPtr value);
    [PreserveSig] int LockStore();
    [PreserveSig] int UnlockStore();
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
    [PreserveSig] int CopyAllItems(IntPtr destination);
    // IMFSample
    [PreserveSig] int GetSampleFlags(out uint flags);
    [PreserveSig] int SetSampleFlags(uint flags);
    [PreserveSig] int GetSampleTime(out long time);
    [PreserveSig] int SetSampleTime(long time);
    [PreserveSig] int GetSampleDuration(out long duration);
    [PreserveSig] int SetSampleDuration(long duration);
    [PreserveSig] int GetBufferCount(out uint count);
    [PreserveSig] int GetBufferByIndex(uint index, out IMFMediaBuffer buffer);
    [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
    [PreserveSig] int RemoveBufferByIndex(uint index);
    [PreserveSig] int RemoveAllBuffers();
    [PreserveSig] int GetTotalLength(out uint length);
    [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
}

[ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFMediaBuffer
{
    [PreserveSig] int Lock(out IntPtr buffer, out uint maxLength, out uint currentLength);
    [PreserveSig] int Unlock();
    [PreserveSig] int GetCurrentLength(out uint length);
    [PreserveSig] int SetCurrentLength(uint length);
    [PreserveSig] int GetMaxLength(out uint length);
}

[ComImport, Guid("3137F1CD-FE5E-4805-A5D8-FB477448CB3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFSinkWriter
{
    [PreserveSig] int AddStream(IntPtr targetType, out uint streamIndex);
    [PreserveSig] int SetInputMediaType(uint streamIndex, IntPtr inputType, IMFAttributes? encodingParameters);
    [PreserveSig] int BeginWriting();
    [PreserveSig] int WriteSample(uint streamIndex, IMFSample sample);
    [PreserveSig] int SendStreamTick(uint streamIndex, long timestamp);
    [PreserveSig] int PlaceMarker(uint streamIndex, IntPtr context);
    [PreserveSig] int NotifyEndOfSegment(uint streamIndex);
    [PreserveSig] int Flush(uint streamIndex);
    [PreserveSig] int Finalize();
    [PreserveSig] int GetServiceForStream(uint streamIndex, ref Guid service, ref Guid riid, out IntPtr obj);
    [PreserveSig] int GetStatistics(uint streamIndex, IntPtr stats);
}

/// <summary>인코더 설정 (SetValue 까지만 — 그 뒤 메서드는 쓰지 않아 선언하지 않는다).</summary>
[ComImport, Guid("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICodecAPI
{
    [PreserveSig] int IsSupported(ref Guid api);
    [PreserveSig] int IsModifiable(ref Guid api);
    [PreserveSig] int GetParameterRange(ref Guid api, IntPtr min, IntPtr max, IntPtr step);
    [PreserveSig] int GetParameterValues(ref Guid api, out IntPtr values, out uint count);
    [PreserveSig] int GetDefaultValue(ref Guid api, IntPtr value);
    [PreserveSig] int GetValue(ref Guid api, IntPtr value);
    [PreserveSig] int SetValue(ref Guid api, ref MfEnc.Variant value);
}
