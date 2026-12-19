using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Audio;

/// <summary>소리 출력 장치 목록 (설정 창).</summary>
public static class AudioDevices
{
    public sealed record Output(string Id, string Name);

    /// <summary>지금 쓸 수 있는(활성) 출력 장치. 실패하면 빈 목록.</summary>
    public static List<Output> ListOutputs() => List(CoreAudio.EDataFlowRender);

    /// <summary>지금 쓸 수 있는(활성) 녹음 장치. 실패하면 빈 목록.</summary>
    public static List<Output> ListInputs() => List(CoreAudio.EDataFlowCapture);

    // 캡처보드의 녹음 장치 이름에 드는 말 — GC570 은 "디지털 오디오 인터페이스 (… AVerMedia Live Gamer HD 2)" 꼴(AVerMedia 안내)
    // 마이크와 헷갈릴 만한 일반어("Capture" · "Live" 등)는 넣지 않는다
    private static readonly string[] CaptureCardWords = ["AVerMedia", "Live Gamer", "GC5", "Elgato", "Game Capture"];

    /// <summary>
    /// 캡처보드의 녹음 장치를 이름으로 찾는다 (영상 장치에 소리 핀이 없을 때). 영상 장치 이름 전체가 먼저, 그다음 캡처보드 말.
    /// 못 찾으면 null — Windows 기본 녹음 장치는 보통 마이크라 쓰지 않는다(자기 목소리가 귀로 돌아온다).
    /// </summary>
    public static Output? FindCaptureCardInput(string videoDeviceName)
    {
        var inputs = ListInputs();
        foreach (var word in new[] { videoDeviceName }.Concat(CaptureCardWords))
        {
            var hit = inputs.FirstOrDefault(i => i.Name.Contains(word, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }

    // COM 객체는 다 쓰면 바로 놓는다 — UI 스레드(STA)에서 만든 것을 GC 에 맡기면 앱을 닫을 때 정리가 그 스레드를 기다려 꺼지는 데 몇 초 걸렸다
    private static List<Output> List(int dataFlow)
    {
        var list = new List<Output>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? devices = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudioGuids.MMDeviceEnumerator, throwOnError: true)!)!;
            if (enumerator.EnumAudioEndpoints(dataFlow, CoreAudio.DeviceStateActive, out devices) != 0) return list;
            devices.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                if (devices.Item(i, out var device) != 0) continue;
                try
                {
                    if (device.GetId(out var id) == 0) list.Add(new Output(id, FriendlyName(device) ?? id));
                }
                finally { Com.ReleaseShared(device); }
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            // 목록을 못 읽으면 "기본 장치" 만 고를 수 있다
        }
        finally
        {
            Com.ReleaseShared(devices);
            Com.ReleaseShared(enumerator);
        }
        return list;
    }

    /// <summary>지금 Windows 기본 출력 장치 이름 (못 읽으면 null).</summary>
    public static string? DefaultOutputName()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudioGuids.MMDeviceEnumerator, throwOnError: true)!)!;
            return enumerator.GetDefaultAudioEndpoint(CoreAudio.EDataFlowRender, CoreAudio.ERoleConsole, out device) == 0 ? FriendlyName(device) : null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            Com.ReleaseShared(device);
            Com.ReleaseShared(enumerator);
        }
    }

    internal static string? FriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(CoreAudio.StgmRead, out var store) != 0) return null;
        try
        {
            var key = PropertyKey.DeviceFriendlyName;
            if (store.GetValue(ref key, out var value) != 0) return null;
            try { return value.AsString(); }
            finally { value.Clear(); }
        }
        finally { Com.ReleaseShared(store); }
    }
}
