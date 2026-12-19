using System.Runtime.InteropServices;

namespace CaptureViewer.Core.Interop;

// NVIDIA Optical Flow SDK 의 FRUC(프레임 보간) 라이브러리를 부르는 선언.
//
// 라이선스(NVIDIA DesignWorks SDK License) 때문에 지키는 것:
//  - SDK 헤더를 옮기지 않고 필요한 구조체 배치만 이 프로젝트에서 직접 적었다 (NVIDIA 주석 · 문구 없음).
//  - DLL(NvOFFRUC.dll · cudart64_110.dll)은 리포 · 배포본에 넣지 않는다 — external/OpticalFlowSDK 에서 읽는다.
//  - DLL 을 분석 · 수정하지 않는다. 문서에 있는 호출 순서대로만 쓴다.
//
// 구조체 크기는 x64 기준 (포인터 8바이트 · double 8바이트 정렬).

public enum FrucStatus
{
    Success = 0,
    NotSupported,
    InvalidPtr,
    InvalidParam,
    InvalidHandle,
    OutOfSystemMemory,
    OutOfVideoMemory,
    OpenCvNotAvailable,
    Unimplemented,
    OpticalFlowFailure,
    DuplicateResource,
    UnregisteredResource,
    IncorrectApiSequence,
    WriteToDiskFailed,
    PipelineExecutionFailure,
    SyncWriteFailed,
    Generic,
}

public enum FrucResourceType
{
    Cuda = 0,
    Direct3D11 = 1,
}

public enum FrucSurfaceFormat
{
    Nv12 = 0,
    Argb = 1,
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FrucCreateParams
{
    public uint Width;
    public uint Height;
    public IntPtr Device;               // ID3D11Device*
    public FrucResourceType ResourceType;
    public FrucSurfaceFormat SurfaceFormat;
    public int CudaResourceType;         // D3D11 이면 쓰지 않는다
    public fixed uint Reserved[32];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FrucFrameData
{
    public IntPtr Frame;                 // ID3D11Texture2D*
    public double TimeStamp;
    public nuint CudaPitch;
    public byte* RepeatedFrame;          // 출력: 보간 대신 앞 프레임을 그대로 줬나 (C++ bool)
    public fixed uint Reserved[32];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FrucProcessIn
{
    public FrucFrameData Input;
    public uint Flags;                   // 1번 비트 = 보간 없이 상태만 갱신
    public ulong FenceWaitValue;         // 이 값까지 펜스가 오르면 입력을 읽는다
    public ulong SyncWaitUnused;
    public fixed uint Reserved[32];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FrucProcessOut
{
    public FrucFrameData Output;
    public ulong FenceSignalValue;       // 보간 프레임을 다 쓰면 펜스를 이 값으로 올린다
    public ulong SyncSignalUnused;
    public fixed uint Reserved[32];
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FrucRegisterParams
{
    public fixed ulong Resources[10];   // 최대 10개 · 최소 3개
    public IntPtr Fence;                 // ID3D11Fence* (공유 펜스)
    public uint Count;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FrucUnregisterParams
{
    public fixed ulong Resources[10];
    public uint Count;
}

/// <summary>NvOFFRUC.dll 를 경로로 읽어 다섯 함수를 꺼낸다.</summary>
public sealed unsafe class NvFrucLibrary : IDisposable
{
    public const string DllName = "NvOFFRUC.dll";
    public const string CudaRuntimeName = "cudart64_110.dll";

    private readonly IntPtr _fruc;

    public readonly delegate* unmanaged<FrucCreateParams*, IntPtr*, FrucStatus> Create;
    public readonly delegate* unmanaged<IntPtr, FrucRegisterParams*, FrucStatus> RegisterResource;
    public readonly delegate* unmanaged<IntPtr, FrucUnregisterParams*, FrucStatus> UnregisterResource;
    public readonly delegate* unmanaged<IntPtr, FrucProcessIn*, FrucProcessOut*, FrucStatus> Process;
    public readonly delegate* unmanaged<IntPtr, FrucStatus> Destroy;

    /// <param name="sdkDir">NvOFFRUC.dll · cudart64_110.dll 이 있는 폴더</param>
    public NvFrucLibrary(string sdkDir)
    {
        var dll = Path.Combine(sdkDir, DllName);
        var cudart = Path.Combine(sdkDir, CudaRuntimeName);
        if (!File.Exists(dll) || !File.Exists(cudart))
            throw new FileNotFoundException($"{sdkDir} 에 {DllName} · {CudaRuntimeName} 이 없어요");

        // 의존 DLL 을 먼저 경로로 올려 둔다 — 이름으로만 찾게 두면 다른 폴더의 같은 이름 DLL 이 잡힐 수 있다
        NativeLibrary.Load(cudart);
        _fruc = NativeLibrary.Load(dll);
        Create = (delegate* unmanaged<FrucCreateParams*, IntPtr*, FrucStatus>)NativeLibrary.GetExport(_fruc, "NvOFFRUCCreate");
        RegisterResource = (delegate* unmanaged<IntPtr, FrucRegisterParams*, FrucStatus>)NativeLibrary.GetExport(_fruc, "NvOFFRUCRegisterResource");
        UnregisterResource = (delegate* unmanaged<IntPtr, FrucUnregisterParams*, FrucStatus>)NativeLibrary.GetExport(_fruc, "NvOFFRUCUnregisterResource");
        Process = (delegate* unmanaged<IntPtr, FrucProcessIn*, FrucProcessOut*, FrucStatus>)NativeLibrary.GetExport(_fruc, "NvOFFRUCProcess");
        Destroy = (delegate* unmanaged<IntPtr, FrucStatus>)NativeLibrary.GetExport(_fruc, "NvOFFRUCDestroy");
    }

    /// <summary>실행 파일 위쪽으로 올라가며 external/OpticalFlowSDK 를 찾는다 (개발 중 빌드 폴더에서 실행해도 되게).</summary>
    public static string? FindSdkDir(string startDir)
    {
        for (var dir = new DirectoryInfo(startDir); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "external", "OpticalFlowSDK");
            if (File.Exists(Path.Combine(candidate, DllName))) return candidate;
        }
        return null;
    }

    public void Dispose()
    {
        // 프로세스가 끝날 때까지 두는 편이 안전하다 (CUDA 런타임은 내리는 순서를 탄다) — 여기서는 놓지 않는다
    }
}
