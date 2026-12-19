namespace CaptureViewer.Core.Render;

/// <summary>YCbCr → RGB 변환 공식.</summary>
public enum ColorMatrix
{
    /// <summary>HD 표준. 셰이더 기본값.</summary>
    Bt709 = 0,

    /// <summary>
    /// SD 표준. 캡처보드나 플레이어가 HD 에도 이걸로 다루는 경우가 있어 고를 수 있게 둔다 —
    /// RECentral(EVR) 화면이 같은 신호를 BT.709 보다 붉고 덜 파랗게 보여 줬다 (11-27 나란히 비교).
    /// </summary>
    Bt601 = 1,
}

/// <param name="Matrix">변환 공식</param>
/// <param name="FullRange">true = 0 ~ 255 그대로, false = 제한 범위(Y 16 ~ 235 · CbCr 16 ~ 240, 콘솔 HDMI 기본값)</param>
public readonly record struct ColorOptions(ColorMatrix Matrix = ColorMatrix.Bt709, bool FullRange = false)
{
    public string Label => $"{(Matrix == ColorMatrix.Bt709 ? "BT.709" : "BT.601")} · {(FullRange ? "전체 범위" : "제한 범위")}";
}
