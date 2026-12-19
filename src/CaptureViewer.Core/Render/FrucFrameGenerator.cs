using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Render;

/// <summary>
/// NVIDIA FRUC 로 두 프레임 사이의 중간 프레임을 만든다 (D3D11 공유 RGBA 텍스처 · 공유 펜스).
///
/// <b>만들기 · 처리 · 없애기는 모두 같은 스레드에서</b> — FRUC 는 안에서 CUDA 를 쓰고 CUDA 컨텍스트는 만든 스레드에 붙는다.
/// 다른 스레드에서 부르면 Process 가 Generic 으로 실패했다(11-28). 하나에 <see cref="DedicatedThread"/> 하나씩 붙여 쓴다.
///
/// 시각: 입력은 1, 2, 3 … , 보간은 그 사이 아무 값(가이드: 1.25 · 1.5 · 1.75 등). 0 · 음수 시각은 피한다.
/// 같은 입력으로 Process 를 두 번 부르지 말라고 해서(가이드), 한 쌍에서 여러 시각이 필요하면 FRUC 를 그만큼 만든다.
/// </summary>
public sealed unsafe class FrucFrameGenerator
{
    private readonly NvFrucLibrary _lib;
    private IntPtr _handle;
    private ulong[] _resources = [];

    public bool IsCreated => _handle != IntPtr.Zero;

    private FrucFrameGenerator(NvFrucLibrary lib) => _lib = lib;

    /// <summary>같은 DLL 로 FRUC 하나를 더 (아직 만들지 않은 상태).</summary>
    public FrucFrameGenerator NewInstance() => new(_lib);

    /// <summary>SDK 폴더를 찾아 DLL 을 읽는다. 없으면 null 과 이유.</summary>
    public static FrucFrameGenerator? TryLoad(string startDir, out string? error)
    {
        error = null;
        var dir = NvFrucLibrary.FindSdkDir(startDir);
        if (dir is null)
        {
            error = "external/OpticalFlowSDK 가 없어요";
            return null;
        }
        try
        {
            return new FrucFrameGenerator(new NvFrucLibrary(dir));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or FileNotFoundException or BadImageFormatException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>FRUC 를 만들고 텍스처(입력 · 출력 모두)와 펜스를 등록한다. 실패하면 이유.</summary>
    public string? Create(IntPtr d3dDevice, int width, int height, IReadOnlyList<IntPtr> textures, IntPtr fence)
    {
        if (_handle != IntPtr.Zero) return null;
        var create = new FrucCreateParams
        {
            Width = (uint)width,
            Height = (uint)height,
            Device = d3dDevice,
            ResourceType = FrucResourceType.Direct3D11,
            SurfaceFormat = FrucSurfaceFormat.Argb,
            CudaResourceType = -1,
        };
        IntPtr handle;
        var st = _lib.Create(&create, &handle);
        if (st != FrucStatus.Success) return $"만들기 실패 ({st})";

        var reg = new FrucRegisterParams { Fence = fence, Count = (uint)textures.Count };
        for (var i = 0; i < textures.Count; i++) reg.Resources[i] = (ulong)textures[i];
        st = _lib.RegisterResource(handle, &reg);
        if (st != FrucStatus.Success)
        {
            _lib.Destroy(handle);
            return $"텍스처 등록 실패 ({st})";
        }
        _resources = textures.Select(t => (ulong)t).ToArray();
        _handle = handle;
        return null;
    }

    /// <param name="waitValue">이 값까지 펜스가 오르면 입력을 읽는다</param>
    /// <param name="signalValue">보간 프레임을 다 쓰면 펜스를 이 값으로 올린다</param>
    /// <param name="repeated">품질이 모자라 앞 프레임을 그대로 줬다</param>
    public FrucStatus Process(IntPtr input, double inputTime, ulong waitValue, IntPtr output, double outputTime, ulong signalValue, out bool repeated)
    {
        byte rep = 0;
        var pin = new FrucProcessIn();
        pin.Input.Frame = input;
        pin.Input.TimeStamp = inputTime;
        pin.FenceWaitValue = waitValue;
        var pout = new FrucProcessOut();
        pout.Output.Frame = output;
        pout.Output.TimeStamp = outputTime;
        pout.Output.RepeatedFrame = &rep;
        pout.FenceSignalValue = signalValue;
        var st = _lib.Process(_handle, &pin, &pout);
        repeated = rep != 0;
        return st;
    }

    public void Destroy()
    {
        if (_handle == IntPtr.Zero) return;
        var unreg = new FrucUnregisterParams { Count = (uint)_resources.Length };
        for (var i = 0; i < _resources.Length; i++) unreg.Resources[i] = _resources[i];
        _lib.UnregisterResource(_handle, &unreg);
        _lib.Destroy(_handle);
        _handle = IntPtr.Zero;
    }
}
