using System.Runtime.InteropServices;

namespace CaptureViewer.Core.Interop;

// Media Foundation 에서 쓰는 것만 옮겨 둔 선언.
// 미디어 타입(IMFMediaType)은 IMFAttributes 메서드만 쓰므로 포인터로 받아 IMFAttributes 로 읽는다.

public static class MfGuids
{
    // 장치 열거
    public static readonly Guid DevSourceType = new("C60AC5FE-252A-478F-A0EF-BC8FA5F7CAD3");
    public static readonly Guid DevSourceTypeVidcap = new("8AC3587A-4AE7-42D8-99E0-0A6013EEF90F");
    public static readonly Guid DevSourceFriendlyName = new("60D0E559-52F8-4FA2-BBCE-ACDB34A8EC01");
    public static readonly Guid DevSourceVidcapSymbolicLink = new("58F0AAD8-22BF-4F8A-BB3D-D2C4978C6E2F");

    // 소스 리더
    public static readonly Guid ReadWriteDisableConverters = new("98D5B065-1374-4847-8D5D-31520FEE7156");
    public static readonly Guid LowLatency = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    // 미디어 타입 키
    public static readonly Guid MtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    public static readonly Guid MtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    public static readonly Guid MtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    public static readonly Guid MtFrameRate = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    public static readonly Guid MtVideoNominalRange = new("C21B8EE5-B956-4071-8DAF-325EDF5CAB11");

    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");

    public static readonly Guid IidMediaSource = new("279A808D-AEC7-40C8-9C6B-A6B492C78A66");
}

public static class Mf
{
    public const uint Version = 0x00020070;   // MF_VERSION (SDK 2 · API 0x70)
    public const uint FirstVideoStream = 0xFFFFFFFC;
    public const uint AllStreams = 0xFFFFFFFE;
    public const int NoMoreTypes = unchecked((int)0xC00D36B9);

    // ReadSample 이 돌려주는 흐름 표시
    public const uint StreamFlagError = 0x1;
    public const uint StreamFlagEndOfStream = 0x2;
    public const uint StreamFlagNewStream = 0x4;
    public const uint StreamFlagNativeTypeChanged = 0x10;
    public const uint StreamFlagCurrentTypeChanged = 0x20;
    public const uint StreamFlagStreamTick = 0x100;

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateAttributes(out IMFAttributes attributes, uint initialSize);

    [DllImport("mf.dll", ExactSpelling = true)]
    public static extern int MFEnumDeviceSources(IMFAttributes attributes, out IntPtr activates, out uint count);

    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    public static extern int MFCreateSourceReaderFromMediaSource(
        [MarshalAs(UnmanagedType.IUnknown)] object mediaSource, IMFAttributes? attributes, out IMFSourceReader reader);

    /// <summary>UINT64 를 위 32비트 · 아래 32비트로 (프레임 크기 = 폭 · 높이, 프레임 레이트 = 분자 · 분모).</summary>
    public static (uint Hi, uint Lo) Split(ulong v) => ((uint)(v >> 32), (uint)(v & 0xFFFFFFFF));
}

[ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFAttributes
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
}

[ComImport, Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFActivate
{
    // IMFAttributes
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
    // IMFActivate
    [PreserveSig] int ActivateObject(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object obj);
    [PreserveSig] int ShutdownObject();
    [PreserveSig] int DetachObject();
}

[ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMFSourceReader
{
    [PreserveSig] int GetStreamSelection(uint streamIndex, [MarshalAs(UnmanagedType.Bool)] out bool selected);
    [PreserveSig] int SetStreamSelection(uint streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);
    /// <summary>mediaType = IMFMediaType* (AddRef 됨 — 받은 쪽이 Release).</summary>
    [PreserveSig] int GetNativeMediaType(uint streamIndex, uint typeIndex, out IntPtr mediaType);
    [PreserveSig] int GetCurrentMediaType(uint streamIndex, out IntPtr mediaType);
    [PreserveSig] int SetCurrentMediaType(uint streamIndex, IntPtr reserved, IntPtr mediaType);
    [PreserveSig] int SetCurrentPosition(ref Guid timeFormat, IntPtr position);
    /// <summary>sample = IMFSample* 또는 null (AddRef 됨 — 받은 쪽이 Release).</summary>
    [PreserveSig] int ReadSample(uint streamIndex, uint controlFlags, out uint actualStreamIndex, out uint streamFlags, out long timestamp, out IntPtr sample);
    [PreserveSig] int Flush(uint streamIndex);
    [PreserveSig] int GetServiceForStream(uint streamIndex, ref Guid service, ref Guid riid, out IntPtr obj);
    [PreserveSig] int GetPresentationAttribute(uint streamIndex, ref Guid attribute, IntPtr value);
}
