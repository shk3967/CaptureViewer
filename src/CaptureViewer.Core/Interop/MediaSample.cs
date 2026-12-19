namespace CaptureViewer.Core.Interop;

/// <summary>
/// IMediaSample 의 두 메서드만 vtable 로 부른다. SampleGrabber 콜백(초당 120번)에서
/// RCW 를 만들고 놓는 비용 · GC 압박을 피하려는 것이다. 포인터는 콜백 안에서만 유효하다.
/// </summary>
public static unsafe class MediaSample
{
    // IUnknown(0 ~ 2) 다음: GetPointer = 3, GetActualDataLength = 11
    private const int SlotGetPointer = 3;
    private const int SlotGetActualDataLength = 11;

    public static IntPtr GetPointer(IntPtr sample)
    {
        var vtbl = *(IntPtr**)sample;
        var fn = (delegate* unmanaged<IntPtr, IntPtr*, int>)vtbl[SlotGetPointer];
        IntPtr data;
        return fn(sample, &data) >= 0 ? data : IntPtr.Zero;
    }

    public static int GetActualDataLength(IntPtr sample)
    {
        var vtbl = *(IntPtr**)sample;
        var fn = (delegate* unmanaged<IntPtr, int>)vtbl[SlotGetActualDataLength];
        return fn(sample);
    }
}
