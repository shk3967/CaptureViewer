using System.Diagnostics;
using System.Numerics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2DAlphaMode = Vortice.DCommon.AlphaMode;
using RectF = System.Drawing.RectangleF;

namespace CaptureViewer.Core.Render;

/// <summary>상태 줄의 색 (값 쪽).</summary>
public enum OverlayTone
{
    Normal,
    Good,
    Warn,
    Bad,
}

/// <summary>상태 패널 한 줄: 이름 | 값.</summary>
public sealed record OverlayRow(string Label, string Value, OverlayTone Tone = OverlayTone.Normal);

public enum CaptionButton
{
    None,
    Minimize,
    Close,
}

/// <summary>오른쪽 위 창 버튼 (마우스가 가까이 오면 창이 보여 준다). 자리는 창이 정한다(클라이언트 픽셀).</summary>
public sealed record CaptionButtons(System.Drawing.RectangleF Minimize, System.Drawing.RectangleF Close, CaptionButton Hover, CaptionButton Pressed);

/// <summary>
/// 영상 위에 그리는 것 셋 — 상태 패널(오른쪽 아래) · 알림(위쪽 가운데) · 볼륨 게이지(아래쪽 가운데, TV 처럼).
/// Direct2D 를 스왑체인 버퍼에 직접 그린다 — 별도 창을 겹치면 영상 창과 따로 놀고 Lossless Scaling 이 창 하나로 못 잡는다.
///
/// 상태 패널은 <b>오른쪽 아래</b> (11-27 · 사용자 — 왼쪽 위는 게임 HUD · Lossless Scaling FPS 표시와 겹친다).
///
/// <see cref="VideoRenderer"/> 의 lock 안에서만 불린다(D2D 팩터리는 단일 스레드 · D3D 장치를 같이 쓴다).
/// 크기 · 글자는 픽셀 단위로 그리고 DPI 배율(<see cref="Scale"/>)을 곱한다.
/// 색 · 글꼴은 사용자 툴들의 다크 테마를 따른다 (바탕 #0D0D11 · 강조 Cyan / Green / Amber / Red · 나눔바른고딕).
/// </summary>
internal sealed class OverlayRenderer : IDisposable
{
    /// <summary>글꼴 파일을 못 읽으면 쓰는 시스템 글꼴.</summary>
    private const string FallbackFamily = "Malgun Gothic";

    private readonly ID2D1Factory1 _factory;
    private readonly ID2D1Device _device;
    private readonly ID2D1DeviceContext _dc;
    private readonly IDWriteFactory _dwrite;
    private readonly ID2D1SolidColorBrush _brush;
    private readonly IDWriteFontCollection? _fontCollection;
    private readonly string _family;

    private ID2D1Bitmap1? _target;
    private float _scale = 1f;
    private IDWriteTextFormat? _rowFormat, _toastFormat, _gaugeFormat;

    private IReadOnlyList<OverlayRow>? _rows;
    private List<(IDWriteTextLayout Label, IDWriteTextLayout Value, OverlayTone Tone)>? _rowLayouts;
    private string? _toastText;
    private IDWriteTextLayout? _toastLayout;
    private long _toastUntil;

    private int _volume;
    private bool _volumeMuted;
    private long _volumeUntil;
    private IDWriteTextLayout? _volNameLayout, _volNumberLayout;
    private string? _volNameText, _volNumberText;
    private float _volNameMaxW, _volNumberMaxW;

    private static readonly Color4 PanelBg = new(0x0D / 255f, 0x0D / 255f, 0x11 / 255f, 0.86f);
    private static readonly Color4 PanelBorder = new(1f, 1f, 1f, 0.10f);
    private static readonly Color4 LabelColor = new(1f, 1f, 1f, 0.55f);
    private static readonly Color4 ValueColor = new(1f, 1f, 1f, 0.90f);
    private static readonly Color4 SegmentEmpty = new(1f, 1f, 1f, 0.12f);
    private static readonly Color4 Cyan = new(0x5B / 255f, 0xC9 / 255f, 0xE6 / 255f, 1f);
    private static readonly Color4 Green = new(0x5D / 255f, 0xCA / 255f, 0xA5 / 255f, 1f);
    private static readonly Color4 Amber = new(0xEF / 255f, 0xAA / 255f, 0x27 / 255f, 1f);
    private static readonly Color4 Red = new(0xFF / 255f, 0x6B / 255f, 0x6B / 255f, 1f);

    private const double FadeSeconds = 0.3;
    private const int GaugeSegments = 20;   // 한 칸 = 5%

    /// <param name="fontFile">OSD 글꼴 파일 (없거나 못 읽으면 맑은 고딕)</param>
    public OverlayRenderer(Vortice.Direct3D11.ID3D11Device d3dDevice, string? fontFile)
    {
        _factory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded, new FactoryOptions());
        using (var dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>())
        {
            _device = _factory.CreateDevice(dxgiDevice);
        }
        _dc = _device.CreateDeviceContext(DeviceContextOptions.None);
        _dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;   // 스왑체인 알파를 무시하므로 ClearType 대신
        _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
        _brush = _dc.CreateSolidColorBrush(ValueColor);
        (_fontCollection, _family) = LoadFont(fontFile);
        BuildFormats();
    }

    /// <summary>글꼴 파일 하나로 글꼴 모음을 만든다 (시스템 설치 없이). 실패하면 시스템 글꼴.</summary>
    private (IDWriteFontCollection? Collection, string Family) LoadFont(string? fontFile)
    {
        if (fontFile is null || !File.Exists(fontFile)) return (null, FallbackFamily);
        try
        {
            using var factory5 = _dwrite.QueryInterface<IDWriteFactory5>();
            using var file = _dwrite.CreateFontFileReference(fontFile);
            using var builder = factory5.CreateFontSetBuilder();
            builder.AddFontFile(file);
            using var set = builder.CreateFontSet();
            var collection = factory5.CreateFontCollectionFromFontSet(set);
            using var family = collection.GetFontFamily(0);
            using var names = family.FamilyNames;
            return (collection, names.GetString(0));
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return (null, FallbackFamily);
        }
    }

    /// <summary>실제로 쓰는 글꼴 이름.</summary>
    public string FontFamilyName => _family;

    /// <summary>모니터 DPI / 96.</summary>
    public float Scale
    {
        get => _scale;
        set
        {
            if (Math.Abs(value - _scale) < 0.01f || value <= 0) return;
            _scale = value;
            BuildFormats();
            ReleaseRowLayouts();
            ReleaseToastLayout();
        }
    }

    /// <summary>그릴 것이 있나.</summary>
    public bool IsActive => _rows is not null || ToastVisible || VolumeVisible || _caption is not null || _badgeText is not null;

    private CaptionButtons? _caption;
    private string? _badgeText;
    private IDWriteTextLayout? _badgeLayout;

    /// <summary>오른쪽 위 녹화 표시 ("REC 03:21" · null = 숨김). 녹화 파일에는 안 들어간다 — 녹화는 캡처 원본에서 바로 한다.</summary>
    public void SetBadge(string? text)
    {
        if (text == _badgeText) return;
        ReleaseBadgeLayout();
        _badgeText = text;
    }

    /// <summary>창 버튼 (null = 숨김).</summary>
    public void SetCaption(CaptionButtons? caption) => _caption = caption;

    private bool ToastVisible => _toastText is not null && Stopwatch.GetTimestamp() < _toastUntil;
    private bool VolumeVisible => Stopwatch.GetTimestamp() < _volumeUntil;

    public void SetRows(IReadOnlyList<OverlayRow>? rows)
    {
        _rows = rows;
        ReleaseRowLayouts();
    }

    public void ShowToast(string text, double seconds)
    {
        if (text != _toastText) ReleaseToastLayout();
        _toastText = text;
        _toastUntil = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
    }

    public void ShowVolume(int percent, bool muted, double seconds)
    {
        _volume = Math.Clamp(percent, 0, 100);
        _volumeMuted = muted;
        _volumeUntil = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
    }

    /// <summary>스왑체인 버퍼를 그릴 곳으로 잡는다 (스왑체인을 만들거나 크기를 바꾼 뒤).</summary>
    public void AttachTarget(IDXGISwapChain1 swapChain)
    {
        DetachTarget();
        using var surface = swapChain.GetBuffer<IDXGISurface>(0);
        var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlphaMode.Premultiplied), 96, 96,
            BitmapOptions.Target | BitmapOptions.CannotDraw);
        _target = _dc.CreateBitmapFromDxgiSurface(surface, props);
        _dc.Target = _target;
    }

    /// <summary>버퍼를 놓는다 — ResizeBuffers 전에 반드시 (D2D 가 쥐고 있으면 실패한다).</summary>
    public void DetachTarget()
    {
        _dc.Target = null;
        _target?.Dispose();
        _target = null;
    }

    public void Draw(float width, float height)
    {
        if (_target is null || !IsActive) return;
        _dc.BeginDraw();
        try
        {
            if (_rows is { Count: > 0 }) DrawPanel(width, height);
            if (ToastVisible) DrawToast(width);
            if (VolumeVisible) DrawVolume(width, height);
            if (_badgeText is not null) DrawBadge(width, _caption);
            if (_caption is not null) DrawCaption(_caption);
        }
        finally
        {
            _dc.EndDraw();
        }
    }

    private void DrawPanel(float width, float height)
    {
        _rowLayouts ??= _rows!.Select(r => (
            _dwrite.CreateTextLayout(r.Label, _rowFormat!, 1000, 100),
            _dwrite.CreateTextLayout(r.Value, _rowFormat!, 1000, 100),
            r.Tone)).ToList();

        var s = _scale;
        float pad = 12 * s, gap = 18 * s, lineH = 20 * s, margin = 16 * s;
        var labelW = _rowLayouts.Max(r => r.Label.Metrics.Width);
        var valueW = _rowLayouts.Max(r => r.Value.Metrics.Width);
        var w = pad * 2 + labelW + gap + valueW;
        var h = pad * 2 + lineH * _rowLayouts.Count - (lineH - _rowLayouts[0].Label.Metrics.Height);
        var x = width - margin - w;
        var y = height - margin - h;

        var box = new RoundedRectangle(new RectF(x, y, w, h), 8 * s, 8 * s);
        _brush.Color = PanelBg;
        _dc.FillRoundedRectangle(box, _brush);
        _brush.Color = PanelBorder;
        _dc.DrawRoundedRectangle(box, _brush, 1f);

        for (var i = 0; i < _rowLayouts.Count; i++)
        {
            var (label, value, tone) = _rowLayouts[i];
            var ry = y + pad + i * lineH;
            _brush.Color = LabelColor;
            _dc.DrawTextLayout(new Vector2(x + pad, ry), label, _brush);
            _brush.Color = tone switch
            {
                OverlayTone.Good => Green,
                OverlayTone.Warn => Amber,
                OverlayTone.Bad => Red,
                _ => ValueColor,
            };
            _dc.DrawTextLayout(new Vector2(x + pad + labelW + gap, ry), value, _brush);
        }
    }

    private void DrawToast(float width)
    {
        _toastLayout ??= _dwrite.CreateTextLayout(_toastText!, _toastFormat!, 2000, 200);
        var s = _scale;
        var m = _toastLayout.Metrics;
        float padX = 18 * s, padY = 10 * s;
        var w = m.Width + padX * 2;
        var h = m.Height + padY * 2;
        var x = (width - w) / 2;
        var y = 24 * s;
        var alpha = FadeAlpha(_toastUntil);

        var box = new RoundedRectangle(new RectF(x, y, w, h), 10 * s, 10 * s);
        _brush.Color = Fade(PanelBg, alpha);
        _dc.FillRoundedRectangle(box, _brush);
        _brush.Color = Fade(PanelBorder, alpha);
        _dc.DrawRoundedRectangle(box, _brush, 1f);
        _brush.Color = Fade(ValueColor, alpha);
        _dc.DrawTextLayout(new Vector2(x + padX, y + padY), _toastLayout, _brush);
    }

    /// <summary>
    /// TV 볼륨 표시처럼: [볼륨 | ■■■■■■■□□□ | 35]. 칸 하나 = 5%. 음소거면 칸이 흐려지고 이름이 주황 "음소거".
    /// 숫자 · 이름 글자는 바뀔 때마다 배치를 새로 만든다 (보일 때만 · 몇 글자라 가볍다).
    /// </summary>
    private void DrawVolume(float width, float height)
    {
        var s = _scale;
        float padX = 16 * s, padY = 12 * s, gap = 14 * s;
        float segW = 9 * s, segH = 16 * s, segGap = 3 * s;
        var barW = GaugeSegments * segW + (GaugeSegments - 1) * segGap;

        var nameText = _volumeMuted ? "음소거" : "볼륨";
        var numberText = _volume.ToString();
        if (_volNameLayout is null || _volNameText != nameText)
        {
            _volNameLayout?.Dispose();
            _volNameLayout = _dwrite.CreateTextLayout(nameText, _gaugeFormat!, 500, 100);
            _volNameText = nameText;
        }
        if (_volNumberLayout is null || _volNumberText != numberText)
        {
            _volNumberLayout?.Dispose();
            _volNumberLayout = _dwrite.CreateTextLayout(numberText, _gaugeFormat!, 500, 100);
            _volNumberText = numberText;
        }
        var name = _volNameLayout;
        var number = _volNumberLayout;
        var (nameW, numW) = (_volNameMaxW, _volNumberMaxW);   // 칸 폭 고정 — 글자가 바뀌어도 게이지가 안 흔들리게
        var textH = name.Metrics.Height;

        var w = padX * 2 + nameW + gap + barW + gap + numW;
        var h = padY * 2 + Math.Max(textH, segH);
        var x = (width - w) / 2;
        var y = height - 64 * s - h;
        var alpha = FadeAlpha(_volumeUntil);

        var box = new RoundedRectangle(new RectF(x, y, w, h), 10 * s, 10 * s);
        _brush.Color = Fade(PanelBg, alpha);
        _dc.FillRoundedRectangle(box, _brush);
        _brush.Color = Fade(PanelBorder, alpha);
        _dc.DrawRoundedRectangle(box, _brush, 1f);

        var midY = y + h / 2;
        _brush.Color = Fade(_volumeMuted ? Amber : LabelColor, alpha);
        _dc.DrawTextLayout(new Vector2(x + padX, midY - textH / 2), name, _brush);

        var filled = (int)Math.Round(_volume / (100.0 / GaugeSegments));
        var bx = x + padX + nameW + gap;
        for (var i = 0; i < GaugeSegments; i++)
        {
            var seg = new RoundedRectangle(new RectF(bx + i * (segW + segGap), midY - segH / 2, segW, segH), 2 * s, 2 * s);
            _brush.Color = Fade(i < filled ? (_volumeMuted ? LabelColor : Cyan) : SegmentEmpty, alpha * (i < filled && _volumeMuted ? 0.5f : 1f));
            _dc.FillRoundedRectangle(seg, _brush);
        }

        var nx = bx + barW + gap + (numW - number.Metrics.Width);   // 숫자는 오른쪽 맞춤
        _brush.Color = Fade(_volumeMuted ? LabelColor : ValueColor, alpha);
        _dc.DrawTextLayout(new Vector2(nx, midY - textH / 2), number, _brush);
    }

    /// <summary>
    /// [ — ] [ ✕ ] — 사용자 툴들의 제목 표시줄 버튼처럼: 올리면 최소화는 살짝 밝게, 닫기는 빨갛게(CloseHoverBg).
    /// 아이콘은 글꼴 대신 선으로 그린다 (나눔바른고딕에 MDL2 아이콘이 없다).
    /// </summary>
    /// <summary>녹화 중 표시 — 빨간 점 + 글자. 창 버튼이 보이면 그 아래로 내린다(같은 오른쪽 위).</summary>
    private void DrawBadge(float width, CaptionButtons? caption)
    {
        _badgeLayout ??= _dwrite.CreateTextLayout(_badgeText!, _rowFormat!, 1000, 100);
        var s = _scale;
        var m = _badgeLayout.Metrics;
        float padX = 10 * s, padY = 6 * s, dot = 8 * s, gap = 7 * s, margin = 16 * s;
        var w = padX * 2 + dot + gap + m.Width;
        var h = padY * 2 + m.Height;
        var x = width - margin - w;
        var y = caption is { } c ? Math.Max(c.Minimize.Bottom, c.Close.Bottom) + 8 * s : margin;
        var box = new RoundedRectangle(new RectF(x, y, w, h), 7 * s, 7 * s);
        _brush.Color = PanelBg;
        _dc.FillRoundedRectangle(box, _brush);
        _brush.Color = PanelBorder;
        _dc.DrawRoundedRectangle(box, _brush, 1f);
        _brush.Color = Red;
        _dc.FillEllipse(new Ellipse(new Vector2(x + padX + dot / 2, y + h / 2), dot / 2, dot / 2), _brush);
        _brush.Color = ValueColor;
        _dc.DrawTextLayout(new Vector2(x + padX + dot + gap, y + padY), _badgeLayout, _brush);
    }

    private void DrawCaption(CaptionButtons c)
    {
        var s = _scale;
        var stroke = 1.4f * s;
        foreach (var (rect, kind) in new[] { (c.Minimize, CaptionButton.Minimize), (c.Close, CaptionButton.Close) })
        {
            var box = new RoundedRectangle(rect, 6 * s, 6 * s);
            var hover = c.Hover == kind;
            var pressed = hover && c.Pressed == kind;
            _brush.Color = PanelBg;
            _dc.FillRoundedRectangle(box, _brush);
            if (hover)
            {
                _brush.Color = kind == CaptionButton.Close
                    ? new Color4(Red.R, Red.G, Red.B, pressed ? 0.70f : 0.90f)
                    : new Color4(1f, 1f, 1f, pressed ? 0.10f : 0.16f);
                _dc.FillRoundedRectangle(box, _brush);
            }
            _brush.Color = PanelBorder;
            _dc.DrawRoundedRectangle(box, _brush, 1f);

            var cx = rect.X + rect.Width / 2;
            var cy = rect.Y + rect.Height / 2;
            var r = 5.5f * s;
            _brush.Color = hover && kind == CaptionButton.Close ? new Color4(1f, 1f, 1f, 1f) : ValueColor;
            if (kind == CaptionButton.Minimize)
            {
                _dc.DrawLine(new Vector2(cx - r, cy), new Vector2(cx + r, cy), _brush, stroke);
            }
            else
            {
                _dc.DrawLine(new Vector2(cx - r, cy - r), new Vector2(cx + r, cy + r), _brush, stroke);
                _dc.DrawLine(new Vector2(cx - r, cy + r), new Vector2(cx + r, cy - r), _brush, stroke);
            }
        }
    }

    /// <summary>끝나기 직전 <see cref="FadeSeconds"/> 동안 흐려지며 사라진다.</summary>
    private static float FadeAlpha(long until)
    {
        var left = (double)(until - Stopwatch.GetTimestamp()) / Stopwatch.Frequency;
        return (float)Math.Clamp(left / FadeSeconds, 0, 1);
    }

    private static Color4 Fade(Color4 c, float alpha) => new(c.R, c.G, c.B, c.A * alpha);

    private IDWriteTextFormat MakeFormat(FontWeight weight, float size) =>
        _fontCollection is not null
            ? _dwrite.CreateTextFormat(_family, _fontCollection, weight, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, size * _scale, "ko-kr")
            : _dwrite.CreateTextFormat(_family, weight, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, size * _scale);

    private void BuildFormats()
    {
        _rowFormat?.Dispose();
        _toastFormat?.Dispose();
        _gaugeFormat?.Dispose();
        _rowFormat = MakeFormat(FontWeight.Normal, 13);
        _toastFormat = MakeFormat(FontWeight.Bold, 16);
        _gaugeFormat = MakeFormat(FontWeight.Bold, 15);

        ReleaseBadgeLayout();
        ReleaseVolumeLayouts();
        using (var widestName = _dwrite.CreateTextLayout("음소거", _gaugeFormat, 500, 100)) _volNameMaxW = widestName.Metrics.Width;
        using (var widestNumber = _dwrite.CreateTextLayout("100", _gaugeFormat, 500, 100)) _volNumberMaxW = widestNumber.Metrics.Width;
    }

    private void ReleaseVolumeLayouts()
    {
        _volNameLayout?.Dispose();
        _volNumberLayout?.Dispose();
        _volNameLayout = _volNumberLayout = null;
    }

    private void ReleaseRowLayouts()
    {
        if (_rowLayouts is null) return;
        foreach (var (l, v, _) in _rowLayouts) { l.Dispose(); v.Dispose(); }
        _rowLayouts = null;
    }

    private void ReleaseBadgeLayout()
    {
        _badgeLayout?.Dispose();
        _badgeLayout = null;
    }

    private void ReleaseToastLayout()
    {
        _toastLayout?.Dispose();
        _toastLayout = null;
    }

    public void Dispose()
    {
        DetachTarget();
        ReleaseRowLayouts();
        ReleaseBadgeLayout();
        ReleaseToastLayout();
        ReleaseVolumeLayouts();
        _rowFormat?.Dispose();
        _toastFormat?.Dispose();
        _gaugeFormat?.Dispose();
        _fontCollection?.Dispose();
        _brush.Dispose();
        _dwrite.Dispose();
        _dc.Dispose();
        _device.Dispose();
        _factory.Dispose();
    }
}
