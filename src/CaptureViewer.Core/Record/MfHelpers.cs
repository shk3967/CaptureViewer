using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Record;

/// <summary>샘플 · 미디어 타입을 만들고 읽는 공용 조각 (녹화).</summary>
internal static class MfHelpers
{
    /// <summary>바이트로 샘플을 만든다 (시각 · 길이 · 키 프레임 표시).</summary>
    public static unsafe IMFSample SampleFrom(byte[] data, long time, long duration, bool key)
    {
        var buffer = NewBuffer(data.Length, out var dst);
        fixed (byte* src = data) Buffer.MemoryCopy(src, (void*)dst, data.Length, data.Length);
        return Wrap(buffer, data.Length, time, duration, key);
    }

    /// <summary>빈 메모리 버퍼를 잠근 채로 (dst 에 쓰고 <see cref="Wrap"/> 으로 샘플을 만든다).</summary>
    public static IMFMediaBuffer NewBuffer(int length, out IntPtr dst)
    {
        Com.Check(MfEnc.MFCreateMemoryBuffer((uint)length, out var buffer), "MFCreateMemoryBuffer");
        Com.Check(buffer.Lock(out dst, out _, out _), "IMFMediaBuffer.Lock");
        return buffer;
    }

    /// <summary>잠근 버퍼를 풀고 샘플에 싼다.</summary>
    public static IMFSample Wrap(IMFMediaBuffer buffer, int length, long time, long duration, bool key)
    {
        try
        {
            buffer.Unlock();
            Com.Check(buffer.SetCurrentLength((uint)length), "SetCurrentLength");
            Com.Check(MfEnc.MFCreateSample(out var sample), "MFCreateSample");
            Com.Check(sample.AddBuffer(buffer), "AddBuffer");
            sample.SetSampleTime(time);
            sample.SetSampleDuration(duration);
            if (key)
            {
                var k = MfEnc.SampleCleanPoint;
                sample.SetUINT32(ref k, 1);
            }
            return sample;
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }

    /// <summary>샘플 → 바이트 · 시각 · 길이 · 키 프레임 여부.</summary>
    public static (byte[] Data, long Time, long Duration, bool? Key) Read(IMFSample sample)
    {
        sample.GetSampleTime(out var time);
        sample.GetSampleDuration(out var duration);
        var k = MfEnc.SampleCleanPoint;
        bool? key = sample.GetUINT32(ref k, out var clean) == 0 ? clean != 0 : null;
        Com.Check(sample.ConvertToContiguousBuffer(out var buffer), "ConvertToContiguousBuffer");
        try
        {
            Com.Check(buffer.Lock(out var src, out _, out var len), "IMFMediaBuffer.Lock");
            try
            {
                var data = new byte[len];
                Marshal.Copy(src, data, 0, (int)len);
                return (data, time, duration, key);
            }
            finally { buffer.Unlock(); }
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }

    /// <summary>샘플을 IMFSample* 로 넘긴다 (작업이 끝나면 Marshal.Release).</summary>
    public static IntPtr Pointer(IMFSample sample) => Marshal.GetComInterfaceForObject<IMFSample, IMFSample>(sample);

    /// <summary>미디어 타입을 복사한다 (싱크 라이터마다 따로 — 같은 객체를 나눠 쓰지 않게).</summary>
    public static IntPtr Clone(IntPtr type)
    {
        var (copy, _) = MfEnc.NewMediaType();
        var src = MfEnc.Attributes(type);
        try { Com.Check(src.CopyAllItems(copy), "CopyAllItems"); }
        finally { Marshal.ReleaseComObject(src); }
        return copy;
    }

    public static byte[]? GetBlob(IntPtr type, Guid key)
    {
        var a = MfEnc.Attributes(type);
        try
        {
            if (a.GetBlobSize(ref key, out var size) != 0 || size == 0) return null;
            var p = Marshal.AllocHGlobal((int)size);
            try
            {
                if (a.GetBlob(ref key, p, size, out var written) != 0) return null;
                var b = new byte[written];
                Marshal.Copy(p, b, 0, (int)written);
                return b;
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        finally { Marshal.ReleaseComObject(a); }
    }

    public static void SetBlob(IntPtr type, Guid key, byte[] blob)
    {
        var a = MfEnc.Attributes(type);
        var p = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, p, blob.Length);
            Com.Check(a.SetBlob(ref key, p, (uint)blob.Length), "SetBlob");
        }
        finally
        {
            Marshal.FreeHGlobal(p);
            Marshal.ReleaseComObject(a);
        }
    }

    /// <summary>
    /// 인코더 MFT 를 찾아 만든다 (MFTEnumEx · 정렬된 첫 것). flags 에 하드웨어를 주면 GPU 인코더(NVENC 등)만.
    /// </summary>
    public static IMFTransform? Activate(Guid category, uint flags, Guid major, Guid input, Guid output, out string name)
    {
        name = "";
        var inInfo = new MfEnc.RegisterTypeInfo(major, input);
        var outInfo = new MfEnc.RegisterTypeInfo(major, output);
        if (MfEnc.MFTEnumEx(category, flags, ref inInfo, ref outInfo, out var array, out var count) != 0 || count == 0)
        {
            if (array != IntPtr.Zero) Marshal.FreeCoTaskMem(array);
            return null;
        }
        IMFTransform? found = null;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var p = Marshal.ReadIntPtr(array, i * IntPtr.Size);
                if (found is null)
                {
                    var activate = (IMFActivate)Marshal.GetObjectForIUnknown(p);
                    try
                    {
                        name = FriendlyName(activate) ?? "";
                        var iid = MfEnc.IidTransform;
                        if (activate.ActivateObject(ref iid, out var obj) == 0) found = (IMFTransform)obj;
                    }
                    finally { Marshal.ReleaseComObject(activate); }
                }
                Marshal.Release(p);
            }
        }
        finally { Marshal.FreeCoTaskMem(array); }
        return found;
    }

    private static readonly Guid FriendlyNameKey = new("314FFBAE-5B41-4C95-9C19-4E7D586FACE3");   // MFT_FRIENDLY_NAME_Attribute

    private static string? FriendlyName(IMFActivate a)
    {
        var key = FriendlyNameKey;
        if (a.GetAllocatedString(ref key, out var p, out _) != 0) return null;
        return Com.TakeString(p);
    }
}
