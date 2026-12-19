using System.Windows.Input;

namespace CaptureViewer.App;

/// <summary>바꿀 수 있는 전역 단축키로 하는 일 (RegisterHotKey 의 id).</summary>
internal enum HotkeyAction
{
    Screenshot = 1,
    Replay = 2,
    Record = 3,
}

/// <summary>
/// 단축키 하나 (보조 키 + 키). 사용자의 다른 툴과 같은 규칙 · 같은 글자 표기("Ctrl + Shift + F9") (12-14).
/// 보조 키 없이는 F 키만 — 글자 키 하나를 전역으로 잡으면 다른 앱에서 그 글자를 칠 수 없다.
/// F11(전체 화면)과 F12(Windows 가 디버거용으로 막아 RegisterHotKey 가 실패)는 보조 키와 함께만.
/// </summary>
internal readonly record struct Hotkey(ModifierKeys Modifiers, Key Key)
{
    public bool IsEmpty => Key == Key.None;

    public bool IsValid => !IsEmpty && (Modifiers != ModifierKeys.None || Key is >= Key.F1 and <= Key.F24 and not Key.F11 and not Key.F12);

    /// <summary>Win32 가상 키.</summary>
    public int VirtualKey => KeyInterop.VirtualKeyFromKey(Key);

    /// <summary>RegisterHotKey 보조 키 (MOD_ALT 1 · CONTROL 2 · SHIFT 4 · WIN 8).</summary>
    public uint NativeModifiers =>
        (Modifiers.HasFlag(ModifierKeys.Alt) ? 1u : 0) | (Modifiers.HasFlag(ModifierKeys.Control) ? 2u : 0) |
        (Modifiers.HasFlag(ModifierKeys.Shift) ? 4u : 0) | (Modifiers.HasFlag(ModifierKeys.Windows) ? 8u : 0);

    public override string ToString()
    {
        if (IsEmpty) return "";
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join(" + ", parts);
    }

    public static Hotkey Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        var modifiers = ModifierKeys.None;
        var key = Key.None;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": modifiers |= ModifierKeys.Control; break;
                case "alt": modifiers |= ModifierKeys.Alt; break;
                case "shift": modifiers |= ModifierKeys.Shift; break;
                case "win": modifiers |= ModifierKeys.Windows; break;
                default:
                    key = raw.Length == 1 && char.IsAsciiDigit(raw[0]) ? Key.D0 + (raw[0] - '0')
                        : Enum.TryParse<Key>(raw, ignoreCase: true, out var k) ? k : Key.None;
                    break;
            }
        }
        return new Hotkey(modifiers, key);
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => $"NumPad{key - Key.NumPad0}",
        _ => key.ToString(),
    };
}
