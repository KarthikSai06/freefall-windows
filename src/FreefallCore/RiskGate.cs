using System;
using System.Collections.Generic;
using System.Linq;

namespace FreefallCore;

/// <summary>
/// Outward-facing and destructive action safety heuristics that run independently of the model.
/// </summary>
public static class RiskGate
{
    private static readonly IReadOnlySet<string> CommittingRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXButton", "AXMenuItem", "AXMenuButton", "AXLink",
        "Button", "MenuItem", "SplitButton", "Hyperlink"
    };

    private static readonly string[][] RiskyPhrases =
    {
        new[] { "send" },
        new[] { "post" },
        new[] { "publish" },
        new[] { "submit" },
        new[] { "reply" },
        new[] { "tweet" },
        new[] { "buy" },
        new[] { "purchase" },
        new[] { "pay" },
        new[] { "place", "order" },
        new[] { "place", "your", "order" },
        new[] { "order", "now" },
        new[] { "checkout" },
        new[] { "check", "out" },
        new[] { "proceed", "to", "checkout" },
        new[] { "transfer" },
        new[] { "delete" },
        new[] { "remove" },
        new[] { "erase" },
        new[] { "discard" },
        new[] { "empty", "trash" },
        new[] { "empty", "bin" },
        new[] { "empty", "recycle", "bin" },
        new[] { "move", "to", "trash" },
        new[] { "move", "to", "bin" },
        new[] { "move", "to", "recycle", "bin" },
        new[] { "uninstall" },
        new[] { "sign", "out" },
        new[] { "log", "out" },
    };

    private static readonly HashSet<string> MessagingBundleIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.apple.MobileSMS", "com.apple.iChat",
        "com.tinyspeck.slackmacgap", "com.hnc.Discord",
        "net.whatsapp.WhatsApp", "desktop.WhatsApp",
        "ru.keepcoder.Telegram", "org.telegram.desktop",
        "com.microsoft.teams", "com.microsoft.teams2",
        "org.whispersystems.signal-desktop", "com.facebook.archon.developerID",
        "jp.naver.line.mac", "com.tencent.xinWeChat", "com.skype.skype",
        // Windows executables / AUMIDs
        "slack", "discord", "whatsapp", "telegram", "ms-teams", "teams",
        "signal", "messenger", "line", "wechat", "skype", "phoneexperiencehost",
        "5319275A.WhatsAppDesktop", "TelegramMessengerLLP.TelegramDesktop",
    };

    private static readonly HashSet<string> MessagingAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "messages", "slack", "discord", "whatsapp", "telegram", "telegram desktop",
        "microsoft teams", "teams", "signal", "messenger", "line", "wechat", "skype",
        "phone link", "phoneexperiencehost",
    };

    private static readonly HashSet<string> MailAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "mail", "outlook", "microsoft outlook", "olk", "thunderbird", "hxmail",
    };

    public static string? Question(AgentAction action, ScreenObservation? screen, string? openedApp = null)
    {
        string appName = openedApp ?? screen?.AppName ?? "the app";

        switch (action)
        {
            case AgentAction.Click c:
            {
                if (c.Button != MouseButton.Left || screen is null) return null;
                var element = Element(c.Target, screen);
                if (element is null) return null;
                string? label = RiskyLabel(element);
                if (label is null) return null;
                return $"Click “{label}” in {screen.AppName}?";
            }

            case AgentAction.Type t:
                if (ContainsNewline(t.Text) && IsMessagingApp(screen, openedApp))
                    return $"Type “{t.Text.TruncatedForDisplay(40)}” in {appName}? Enter sends the message.";
                return null;

            case AgentAction.Set s:
                if (ContainsNewline(s.Text) && IsMessagingApp(screen, openedApp))
                    return $"Type “{s.Text.TruncatedForDisplay(40)}” in {appName}? Enter sends the message.";
                return null;

            case AgentAction.Key k:
            {
                foreach (var combo in k.Combos)
                {
                    if (combo.Key is "return" or "keypadenter")
                    {
                        bool hasCommandOrControl = combo.Modifiers.Contains(KeyModifier.Control) ||
                                                   combo.Modifiers.Contains(KeyModifier.Win);
                        if (hasCommandOrControl)
                        {
                            string shortcut = new KeyCombo(combo.Modifiers, "return").DisplayName;
                            return $"Press {shortcut} in {appName}? It usually sends or submits.";
                        }

                        bool hasShiftOrAlt = combo.Modifiers.Contains(KeyModifier.Shift) ||
                                             combo.Modifiers.Contains(KeyModifier.Alt);
                        if (!hasShiftOrAlt && IsMessagingApp(screen, openedApp))
                        {
                            return $"Press Enter in {appName}? It sends the message.";
                        }
                    }
                }

                if (IsMailApp(screen, openedApp))
                {
                    foreach (var combo in k.Combos)
                    {
                        var mods = new HashSet<KeyModifier>(combo.Modifiers);
                        bool isMacMailSend = combo.Key == "d" && mods.SetEquals(new[] { KeyModifier.Control, KeyModifier.Shift });
                        bool isOutlookSend = combo.Key == "s" && mods.SetEquals(new[] { KeyModifier.Alt });
                        if (isMacMailSend || isOutlookSend)
                        {
                            return $"Send the message ({combo.DisplayName})?";
                        }
                    }
                }
                return null;
            }

            default:
                return null;
        }
    }

    private static bool ContainsNewline(string text) =>
        text.IndexOfAny(new[] { '\n', '\r' }) >= 0;

    private static UIElementInfo? Element(Target target, ScreenObservation screen)
    {
        switch (target)
        {
            case Target.Element e:
                return screen.Elements.FirstOrDefault(el => el.Id == e.Id);
            case Target.Point p:
            {
                var pt = screen.Canvas.ToScreen(p.CanvasPoint);
                UIElementInfo? best = null;
                double bestArea = double.MaxValue;
                foreach (var el in screen.Elements)
                {
                    if (!CommittingRoles.Contains(el.Role) || !el.Frame.Contains(pt))
                        continue;
                    double area = el.Frame.Width * el.Frame.Height;
                    if (area < bestArea)
                    {
                        bestArea = area;
                        best = el;
                    }
                }
                return best;
            }
            default:
                return null;
        }
    }

    private static string? RiskyLabel(UIElementInfo element)
    {
        if (!CommittingRoles.Contains(element.Role) || element.IsTextInput)
            return null;

        var words = ExtractLowercaseWords(element.Label);
        if (words.Count == 0 || words.Count > 4)
            return null;

        foreach (var phrase in RiskyPhrases)
        {
            if (words.Count >= phrase.Length)
            {
                bool match = true;
                for (int i = 0; i < phrase.Length; i++)
                {
                    if (words[i] != phrase[i]) { match = false; break; }
                }
                if (match)
                {
                    return ObservationFormatter.Clean(element.Label, 40);
                }
            }
        }
        return null;
    }

    private static List<string> ExtractLowercaseWords(string s)
    {
        var words = new List<string>();
        int start = -1;
        string lower = s.ToLowerInvariant();
        for (int i = 0; i < lower.Length; i++)
        {
            if (char.IsLetter(lower[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                words.Add(lower[start..i]);
                start = -1;
            }
        }
        if (start >= 0) words.Add(lower[start..]);
        return words;
    }

    private static bool IsMessagingApp(ScreenObservation? screen, string? openedApp)
    {
        if (openedApp is not null)
            return MessagingAppNames.Contains(NormalizeAppName(openedApp));
        if (screen is null) return false;
        if (!string.IsNullOrEmpty(screen.BundleId))
        {
            string normId = NormalizeAppName(screen.BundleId);
            if (MessagingBundleIds.Contains(screen.BundleId) || MessagingBundleIds.Contains(normId))
                return true;
        }
        return MessagingAppNames.Contains(NormalizeAppName(screen.AppName));
    }

    private static bool IsMailApp(ScreenObservation? screen, string? openedApp)
    {
        if (openedApp is not null)
            return MailAppNames.Contains(NormalizeAppName(openedApp));
        if (screen is null) return false;
        if (string.Equals(screen.BundleId, "com.apple.mail", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(screen.BundleId) && MailAppNames.Contains(NormalizeAppName(screen.BundleId)))
            return true;
        return MailAppNames.Contains(NormalizeAppName(screen.AppName));
    }

    private static string NormalizeAppName(string name)
    {
        string n = name.Trim().ToLowerInvariant();
        if (n.EndsWith(".app", StringComparison.Ordinal)) n = n[..^4];
        if (n.EndsWith(".exe", StringComparison.Ordinal)) n = n[..^4];
        return n;
    }
}
