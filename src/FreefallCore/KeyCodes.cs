using System;
using System.Collections.Generic;
using System.Globalization;

namespace FreefallCore;

/// <summary>
/// Canonical key names, aliases, Windows Virtual-Key (VK_*) codes, and shortcut combo parsing.
/// </summary>
public static class KeyCodes
{
    /// <summary>Canonical key names mapped to Windows Virtual-Key codes (US layout base).</summary>
    public static readonly IReadOnlyDictionary<string, ushort> Codes = new Dictionary<string, ushort>(StringComparer.Ordinal)
    {
        // Letters (VK_A .. VK_Z)
        ["a"] = 0x41, ["b"] = 0x42, ["c"] = 0x43, ["d"] = 0x44, ["e"] = 0x45,
        ["f"] = 0x46, ["g"] = 0x47, ["h"] = 0x48, ["i"] = 0x49, ["j"] = 0x4A,
        ["k"] = 0x4B, ["l"] = 0x4C, ["m"] = 0x4D, ["n"] = 0x4E, ["o"] = 0x4F,
        ["p"] = 0x50, ["q"] = 0x51, ["r"] = 0x52, ["s"] = 0x53, ["t"] = 0x54,
        ["u"] = 0x55, ["v"] = 0x56, ["w"] = 0x57, ["x"] = 0x58, ["y"] = 0x59,
        ["z"] = 0x5A,

        // Digits (VK_0 .. VK_9)
        ["0"] = 0x30, ["1"] = 0x31, ["2"] = 0x32, ["3"] = 0x33, ["4"] = 0x34,
        ["5"] = 0x35, ["6"] = 0x36, ["7"] = 0x37, ["8"] = 0x38, ["9"] = 0x39,

        // OEM Punctuation (US QWERTY)
        ["="] = 0xBB,  // VK_OEM_PLUS
        ["-"] = 0xBD,  // VK_OEM_MINUS
        ["["] = 0xDB,  // VK_OEM_4
        ["]"] = 0xDD,  // VK_OEM_6
        ["'"] = 0xDE,  // VK_OEM_7
        [";"] = 0xBA,  // VK_OEM_1
        ["\\"] = 0xDC, // VK_OEM_5
        [","] = 0xBC,  // VK_OEM_COMMA
        ["/"] = 0xBF,  // VK_OEM_2
        ["."] = 0xBE,  // VK_OEM_PERIOD
        ["`"] = 0xC0,  // VK_OEM_3

        // Whitespace / Control / Editing
        ["return"] = 0x0D,        // VK_RETURN
        ["keypadenter"] = 0x0D,   // VK_RETURN (+ extended flag)
        ["tab"] = 0x09,           // VK_TAB
        ["space"] = 0x20,         // VK_SPACE
        ["delete"] = 0x08,        // VK_BACK (Backspace)
        ["forwarddelete"] = 0x2E, // VK_DELETE (Delete)
        ["insert"] = 0x2D,        // VK_INSERT
        ["escape"] = 0x1B,        // VK_ESCAPE
        ["capslock"] = 0x14,      // VK_CAPITAL
        ["printscreen"] = 0x2C,   // VK_SNAPSHOT

        // Navigation
        ["help"] = 0x2F,          // VK_HELP
        ["home"] = 0x24,          // VK_HOME
        ["pageup"] = 0x21,        // VK_PRIOR
        ["end"] = 0x23,           // VK_END
        ["pagedown"] = 0x22,      // VK_NEXT
        ["left"] = 0x25,          // VK_LEFT
        ["up"] = 0x26,            // VK_UP
        ["right"] = 0x27,         // VK_RIGHT
        ["down"] = 0x28,          // VK_DOWN

        // Function keys
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["f13"] = 0x7C, ["f14"] = 0x7D, ["f15"] = 0x7E, ["f16"] = 0x7F,
        ["f17"] = 0x80, ["f18"] = 0x81, ["f19"] = 0x82, ["f20"] = 0x83,

        // Media
        ["volumeup"] = 0xAF,      // VK_VOLUME_UP
        ["volumedown"] = 0xAE,    // VK_VOLUME_DOWN
        ["mute"] = 0xAD,          // VK_VOLUME_MUTE
    };

    public static readonly IReadOnlySet<string> ExtendedKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "left", "right", "up", "down",
        "home", "end", "pageup", "pagedown",
        "insert", "forwarddelete", "keypadenter", "printscreen"
    };

    public static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["enter"] = "return",
        ["ret"] = "return",
        ["newline"] = "return",
        ["⏎"] = "return",
        ["↩"] = "return",
        ["esc"] = "escape",
        ["⎋"] = "escape",
        ["backspace"] = "delete",
        ["bksp"] = "delete",
        ["⌫"] = "delete",
        ["del"] = "forwarddelete",
        ["fwddelete"] = "forwarddelete",
        ["forward_delete"] = "forwarddelete",
        ["⌦"] = "forwarddelete",
        ["ins"] = "insert",
        ["prtsc"] = "printscreen",
        ["spacebar"] = "space",
        ["␣"] = "space",
        ["arrowup"] = "up",
        ["uparrow"] = "up",
        ["↑"] = "up",
        ["arrowdown"] = "down",
        ["downarrow"] = "down",
        ["↓"] = "down",
        ["arrowleft"] = "left",
        ["leftarrow"] = "left",
        ["←"] = "left",
        ["arrowright"] = "right",
        ["rightarrow"] = "right",
        ["→"] = "right",
        ["pgup"] = "pageup",
        ["page_up"] = "pageup",
        ["pgdn"] = "pagedown",
        ["pgdown"] = "pagedown",
        ["page_down"] = "pagedown",
        ["equal"] = "=",
        ["equals"] = "=",
        ["plus"] = "=",
        ["minus"] = "-",
        ["dash"] = "-",
        ["hyphen"] = "-",
        ["comma"] = ",",
        ["period"] = ".",
        ["dot"] = ".",
        ["slash"] = "/",
        ["backslash"] = "\\",
        ["semicolon"] = ";",
        ["quote"] = "'",
        ["apostrophe"] = "'",
        ["grave"] = "`",
        ["backtick"] = "`",
        ["leftbracket"] = "[",
        ["bracketleft"] = "[",
        ["rightbracket"] = "]",
        ["bracketright"] = "]",
        ["caps"] = "capslock",
    };

    public static readonly IReadOnlyDictionary<string, string> Shifted = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["!"] = "1", ["@"] = "2", ["#"] = "3", ["$"] = "4", ["%"] = "5",
        ["^"] = "6", ["&"] = "7", ["*"] = "8", ["("] = "9", [")"] = "0",
        ["_"] = "-", ["+"] = "=", ["{"] = "[", ["}"] = "]", ["|"] = "\\",
        [":"] = ";", ["\""] = "'", ["<"] = ",", [">"] = ".", ["?"] = "/", ["~"] = "`",
    };

    /// <summary>
    /// Resolves modifier names for Windows.
    /// Note: "cmd"/"command"/"⌘" map to Control so macOS-habit LLM outputs execute Windows Ctrl shortcuts
    /// cleanly instead of opening the Windows Start menu, while "win"/"windows"/"super"/"meta" map to Win (VK_LWIN).
    /// </summary>
    public static KeyModifier? Modifier(string raw) => raw.ToLowerInvariant() switch
    {
        "ctrl" or "control" or "ctl" or "⌃" or "cmd" or "command" or "⌘" => KeyModifier.Control,
        "alt" or "opt" or "option" or "⌥" => KeyModifier.Alt,
        "shift" or "⇧" => KeyModifier.Shift,
        "win" or "windows" or "super" or "meta" or "⊞" => KeyModifier.Win,
        "fn" or "globe" or "function" => KeyModifier.Function,
        _ => null
    };

    public static string? CanonicalKey(string raw)
    {
        string lower = raw.ToLowerInvariant();
        if (Codes.ContainsKey(lower)) return lower;
        if (Aliases.TryGetValue(lower, out string? alias) && Codes.ContainsKey(alias)) return alias;
        return null;
    }

    public static ushort? KeyCodeFor(string canonical) =>
        Codes.TryGetValue(canonical, out ushort code) ? code : null;

    public static bool IsExtendedKey(string canonical) => ExtendedKeys.Contains(canonical);

    public static KeyCombo? ParseCombo(string token)
    {
        string text = token.Trim();
        if (text.Length == 0) return null;

        int repeatCount = 1;
        int star = text.LastIndexOf('*');
        if (star > 0)
        {
            string suffix = text[(star + 1)..];
            if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0)
            {
                repeatCount = Math.Min(n, 100);
                text = text[..star];
            }
        }

        List<string> parts;
        if (text.EndsWith("++", StringComparison.Ordinal))
        {
            parts = new List<string>(text[..^2].Split('+', StringSplitOptions.RemoveEmptyEntries));
            parts.Add("+");
        }
        else if (text == "+")
        {
            parts = new List<string> { "+" };
        }
        else
        {
            parts = new List<string>(text.Split('+', StringSplitOptions.RemoveEmptyEntries));
        }

        if (parts.Count == 0) return null;

        string keyRaw = parts[^1];
        parts.RemoveAt(parts.Count - 1);

        var modifiers = new List<KeyModifier>();
        foreach (string modRaw in parts)
        {
            var mod = Modifier(modRaw);
            if (mod is null) return null;
            if (!modifiers.Contains(mod.Value)) modifiers.Add(mod.Value);
        }

        // Reject lone modifier tokens such as "ctrl" or "win"
        if (Modifier(keyRaw) is not null && CanonicalKey(keyRaw) is null)
            return null;

        if (modifiers.Count == 0 && keyRaw.Length == 1 && char.IsLetter(keyRaw[0]) && char.IsUpper(keyRaw[0]))
        {
            string? lowerKey = CanonicalKey(char.ToLowerInvariant(keyRaw[0]).ToString());
            if (lowerKey is not null)
                return new KeyCombo(new[] { KeyModifier.Shift }, lowerKey, repeatCount);
        }

        if (CanonicalKey(keyRaw) is { } canonical)
            return new KeyCombo(modifiers, canonical, repeatCount);

        if (Shifted.TryGetValue(keyRaw, out string? baseKey))
        {
            if (!modifiers.Contains(KeyModifier.Shift))
                modifiers.Add(KeyModifier.Shift);
            return new KeyCombo(modifiers, baseKey, repeatCount);
        }

        return null;
    }
}
