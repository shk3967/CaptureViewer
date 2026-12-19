using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace CaptureViewer.Core.Render;

/// <summary>캡처 버퍼의 YUV 배치. GC573 은 NV12, 다른 캡처보드(GC570 등)는 YUY2 만 줄 수도 있다.</summary>
public enum YuvLayout
{
    /// <summary>4:2:0 · Y 면 다음에 UV 가 번갈아 든 면</summary>
    Nv12,
    /// <summary>4:2:2 · 한 줄에 Y0 U Y1 V 가 이어진다</summary>
    Yuy2,
    /// <summary>4:2:2 · 한 줄에 U Y0 V Y1 이 이어진다</summary>
    Uyvy,
}

public static class YuvLayouts
{
    /// <summary>그릴 수 있는 서브타입 (선호 순서).</summary>
    public static readonly string[] Supported = ["NV12", "YUY2", "UYVY"];

    public static bool TryParse(string subtypeName, out YuvLayout layout)
    {
        switch (subtypeName)
        {
            case "NV12": layout = YuvLayout.Nv12; return true;
            case "YUY2": case "YUYV": layout = YuvLayout.Yuy2; return true;
            case "UYVY": case "HDYC": layout = YuvLayout.Uyvy; return true;
            default: layout = default; return false;
        }
    }

    /// <summary>한 장의 최소 바이트 수 (줄 간격 = 폭일 때).</summary>
    public static int MinLength(YuvLayout layout, int width, int height) =>
        layout == YuvLayout.Nv12 ? width * height * 3 / 2 : width * height * 2;

    /// <summary>
    /// 버퍼 길이에서 줄 간격(바이트)을 구한다 — 보통 폭(NV12) · 폭 × 2(4:2:2)와 같고, 드라이버가 줄 끝을 채워 보내면 더 길다.
    /// 길이가 모자라면 0.
    /// </summary>
    public static int Stride(YuvLayout layout, int length, int width, int height)
    {
        if (length < MinLength(layout, width, height)) return 0;
        return layout == YuvLayout.Nv12 ? length * 2 / (height * 3) : length / height;
    }
}

/// <summary>
/// YUV 프레임(NV12 · YUY2 · UYVY)을 같은 크기의 RGBA 텍스처로 바꾼다 (GPU · 1:1). 색 공식 · 범위는 <see cref="Color"/>.
///
/// 화면에 그리기 전 언제나 이 단계를 거친다 — 프레임 보간(FRUC)도 이 RGBA 를 입력으로 받는다.
/// FRUC 에 D3D11 NV12 텍스처를 넣으면 보간 결과의 색(UV) 면이 깨져 나왔다(드라이버 617 · 11-28).
///  - NV12: Y(R8) · UV(R8G8 · 절반 크기) 두 장. 색차는 4:2:0 표준 자리(가로는 왼쪽 밝기 픽셀과 같은 자리)에 맞춰 1/4 색차 텍셀 옮겨 집는다.
///  - YUY2 · UYVY: 두 픽셀을 RGBA8 텍셀 하나로 올린다(폭 / 2). 색차는 짝수 픽셀 자리 — 홀수 픽셀은 양옆 색차의 가운데.
/// 부르는 쪽이 D3D 장치 컨텍스트를 동시에 쓰지 않도록 맞춘다.
/// </summary>
public sealed class YuvToRgbaConverter : IDisposable
{
    private readonly ID3D11Texture2D _luma;               // NV12: Y · 4:2:2: 두 픽셀 묶음
    private readonly ID3D11Texture2D? _chroma;            // NV12 만
    private readonly ID3D11ShaderResourceView _lumaSrv;
    private readonly ID3D11ShaderResourceView? _chromaSrv;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Buffer _params;

    public int Width { get; }
    public int Height { get; }
    public YuvLayout Layout { get; }

    /// <summary>색 공식 · 범위 (다음 변환부터).</summary>
    public ColorOptions Color { get; set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public System.Numerics.Vector2 ChromaOffset;
        public int Matrix;
        public int FullRange;
        public int Uyvy;
        public int PackedWidth;
        public int Pad0, Pad1;
    }

    public YuvToRgbaConverter(ID3D11Device device, int width, int height, YuvLayout layout = YuvLayout.Nv12)
    {
        Width = width;
        Height = height;
        Layout = layout;
        if (layout == YuvLayout.Nv12)
        {
            _luma = device.CreateTexture2D(new Texture2DDescription(Format.R8_UNorm, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource));
            _chroma = device.CreateTexture2D(new Texture2DDescription(Format.R8G8_UNorm, (uint)width / 2, (uint)height / 2, 1, 1, BindFlags.ShaderResource));
            _chromaSrv = device.CreateShaderResourceView(_chroma);
        }
        else
        {
            _luma = device.CreateTexture2D(new Texture2DDescription(Format.R8G8B8A8_UNorm, (uint)PackedWidth, (uint)height, 1, 1, BindFlags.ShaderResource));
        }
        _lumaSrv = device.CreateShaderResourceView(_luma);
        _vs = device.CreateVertexShader(Compile("VS", "vs_5_0"));
        _ps = device.CreatePixelShader(Compile(layout == YuvLayout.Nv12 ? "PSNv12" : "PSPacked", "ps_5_0"));
        _sampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        });
        _params = device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<Params>(), BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0));
    }

    private int PackedWidth => (Width + 1) / 2;

    private static byte[] Compile(string entry, string profile) =>
        Compiler.Compile(Source, entry, "yuvtorgba.hlsl", profile, ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();

    /// <summary>
    /// 버퍼를 target(RGBA · 같은 크기)에 그린다. NV12 는 Y 면 다음 stride × 높이 위치에 UV 면 · 4:2:2 는 한 면.
    /// stride 는 바이트 단위 줄 간격(<see cref="YuvLayouts.Stride"/>).
    /// </summary>
    public void Convert(ID3D11DeviceContext context, IntPtr data, int stride, ID3D11RenderTargetView target)
    {
        context.UpdateSubresource(_luma, 0, null, data, (uint)stride, 0);
        if (_chroma is not null) context.UpdateSubresource(_chroma, 0, null, data + stride * Height, (uint)stride, 0);
        var p = new Params
        {
            ChromaOffset = new(0.25f / Math.Max(1, Width / 2), 0f),
            Matrix = (int)Color.Matrix,
            FullRange = Color.FullRange ? 1 : 0,
            Uyvy = Layout == YuvLayout.Uyvy ? 1 : 0,
            PackedWidth = PackedWidth,
        };
        context.UpdateSubresource(in p, _params);

        context.ClearState();
        context.OMSetRenderTargets(target, null);
        context.RSSetViewport(new Viewport(0, 0, Width, Height));
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(_vs);
        context.PSSetShader(_ps);
        context.PSSetConstantBuffer(0, _params);
        if (_chromaSrv is not null) context.PSSetShaderResources(0, [_lumaSrv, _chromaSrv]);
        else context.PSSetShaderResource(0, _lumaSrv);
        context.PSSetSampler(0, _sampler);
        context.Draw(3, 0);
        context.OMSetRenderTargets((ID3D11RenderTargetView?)null!, null);
    }

    public void Dispose()
    {
        _params.Dispose();
        _sampler.Dispose();
        _ps.Dispose();
        _vs.Dispose();
        _lumaSrv.Dispose();
        _chromaSrv?.Dispose();
        _luma.Dispose();
        _chroma?.Dispose();
    }

    // ASCII only — Compiler.Compile(string) passes the char count, so multi-byte text gets cut off
    private const string Source = """
        Texture2D<float>  texY      : register(t0);
        Texture2D<float2> texUV     : register(t1);
        Texture2D<float4> texPacked : register(t0);
        SamplerState      samp      : register(s0);

        cbuffer Params : register(b0)
        {
            float2 chromaOffset;
            int    matrixId;   // 0 = BT.709, 1 = BT.601
            int    fullRange;
            int    uyvy;       // packed order: 0 = Y0 U Y1 V, 1 = U Y0 V Y1
            int    packedWidth;
            int2   pad;
        };

        struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        VSOut VS(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.uv = uv;
            o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float4 ToRgb(float y, float2 c)
        {
            if (fullRange != 0) { c -= 128.0 / 255.0; }
            else
            {
                y = (y * 255.0 - 16.0) / 219.0;
                c = (c * 255.0 - 128.0) / 224.0;
            }
            float3 rgb = matrixId == 0
                ? float3(y + 1.5748 * c.y, y - 0.1873 * c.x - 0.4681 * c.y, y + 1.8556 * c.x)
                : float3(y + 1.4020 * c.y, y - 0.3441 * c.x - 0.7141 * c.y, y + 1.7720 * c.x);
            return float4(saturate(rgb), 1.0);
        }

        // 1:1, so luma is read at texel centers
        float4 PSNv12(VSOut i) : SV_Target
        {
            float  y = texY.SampleLevel(samp, i.uv, 0);
            float2 c = texUV.SampleLevel(samp, i.uv + chromaOffset, 0);
            return ToRgb(y, c);
        }

        // One RGBA texel = two pixels. Chroma is co-sited with the even pixel;
        // the odd pixel takes the average of its two neighbours.
        float2 PackedChroma(float4 t) { return uyvy != 0 ? t.xz : t.yw; }

        float4 PSPacked(VSOut i) : SV_Target
        {
            int2 p = int2(i.pos.xy);
            int  tx = p.x >> 1;
            float4 t = texPacked.Load(int3(tx, p.y, 0));
            bool odd = (p.x & 1) != 0;
            float y = uyvy != 0 ? (odd ? t.w : t.y) : (odd ? t.z : t.x);
            float2 c = PackedChroma(t);
            if (odd)
            {
                float4 n = texPacked.Load(int3(min(tx + 1, packedWidth - 1), p.y, 0));
                c = (c + PackedChroma(n)) * 0.5;
            }
            return ToRgb(y, c);
        }
        """;
}
