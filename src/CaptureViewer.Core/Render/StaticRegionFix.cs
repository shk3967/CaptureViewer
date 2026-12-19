using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace CaptureViewer.Core.Render;

/// <summary>
/// 보간 결과에서 <b>앞 · 뒤 장면이 똑같은 픽셀은 원본으로 되돌린다</b> (GPU · 1:1 · RGBA).
///
/// FRUC 는 4×4 칸 단위로 움직임을 찾아 밀어 붙여서, 움직이는 배경 위의 고정된 HUD(하트 · 게이지)가 배경 움직임에 끌려
/// 쪼개지고 겹쳤다(11-28 · 사용자: "LS 는 번짐이 안 느껴지는데 우리는 매우 심하게 튄다").
/// 두 장면에서 값이 같은 픽셀은 사이 시각에도 같다고 보는 게 맞다 — 평평한 하늘처럼 움직여도 같은 색인 곳도 그 색이 맞으니 안전하다.
/// 차이가 <see cref="Low"/> 아래면 원본, <see cref="High"/> 위면 보간 결과, 사이는 섞는다 (HDMI 는 디지털이라 고정 픽셀은 바이트까지 같다).
/// 부르는 쪽이 장치 컨텍스트를 동시에 쓰지 않도록 맞춘다.
/// </summary>
public sealed class StaticRegionFix : IDisposable
{
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11Buffer _params;

    /// <summary>이 차이(0 ~ 1 · RGB 중 가장 큰 차이) 아래는 고정으로 본다.</summary>
    public float Low { get; set; } = 2f / 255f;

    /// <summary>이 차이 위는 움직임으로 본다.</summary>
    public float High { get; set; } = 10f / 255f;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float Low, High;
        public int Debug, Pad;
    }

    /// <summary>true 면 고정으로 본 곳을 빨갛게 칠한다 (확인용).</summary>
    public bool Debug { get; set; }

    public StaticRegionFix(ID3D11Device device)
    {
        _vs = device.CreateVertexShader(Compile("VS", "vs_5_0"));
        _ps = device.CreatePixelShader(Compile("PS", "ps_5_0"));
        _params = device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<Params>(), BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0));
    }

    private static byte[] Compile(string entry, string profile) =>
        Compiler.Compile(Source, entry, "staticfix.hlsl", profile, ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();

    /// <summary>prev · next · interp(모두 같은 크기 RGBA)로 target 을 그린다.</summary>
    public void Apply(ID3D11DeviceContext context, ID3D11ShaderResourceView prev, ID3D11ShaderResourceView next,
        ID3D11ShaderResourceView interp, ID3D11RenderTargetView target, int width, int height)
    {
        var p = new Params { Low = Low, High = Math.Max(High, Low + 1e-4f), Debug = Debug ? 1 : 0 };
        context.UpdateSubresource(in p, _params);
        context.ClearState();
        context.OMSetRenderTargets(target, null);
        context.RSSetViewport(new Viewport(0, 0, width, height));
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(_vs);
        context.PSSetShader(_ps);
        context.PSSetConstantBuffer(0, _params);
        context.PSSetShaderResources(0, [prev, next, interp]);
        context.Draw(3, 0);
        context.PSSetShaderResources(0, [null!, null!, null!]);
        context.OMSetRenderTargets((ID3D11RenderTargetView?)null!, null);
    }

    public void Dispose()
    {
        _params.Dispose();
        _ps.Dispose();
        _vs.Dispose();
    }

    // ASCII only — Compiler.Compile(string) passes the char count, so multi-byte text gets cut off
    private const string Source = """
        Texture2D<float4> prevT   : register(t0);
        Texture2D<float4> nextT   : register(t1);
        Texture2D<float4> interpT : register(t2);

        cbuffer Params : register(b0)
        {
            float lo;
            float hi;
            int   debugMode;
            int   pad;
        };

        float4 VS(uint id : SV_VertexID) : SV_Position
        {
            float2 uv = float2((id << 1) & 2, id & 2);
            return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
        }

        // pixels equal in both source frames are equal in between, too
        float4 PS(float4 pos : SV_Position) : SV_Target
        {
            int3 p = int3(pos.xy, 0);
            float4 a = prevT.Load(p);
            float4 b = nextT.Load(p);
            float4 m = interpT.Load(p);
            float3 d3 = abs(a.rgb - b.rgb);
            float d = max(d3.r, max(d3.g, d3.b));
            float w = saturate((d - lo) / (hi - lo));   // 0 = static, 1 = moving
            if (debugMode != 0 && w < 1.0) return float4(lerp(float3(1, 0, 0), m.rgb, w), 1);
            return float4(lerp(b.rgb, m.rgb, w), 1);
        }
        """;
}
