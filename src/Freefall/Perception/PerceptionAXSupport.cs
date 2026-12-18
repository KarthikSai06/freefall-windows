using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Perception;

internal enum TraverseContext
{
    Window,
    Menu,
    MenuBar
}

internal enum TraverseFilter
{
    None,
    MenusOnly,
    AuxiliaryWindow
}

internal enum CandidateTier
{
    Interactive,
    Structure,
    Text
}

internal sealed class PerceptionCandidate
{
    public IUIAutomationElement Element { get; }
    public string Role { get; set; }
    public string? Subrole { get; set; }
    public string Label { get; set; }
    public string? Value { get; set; }
    public RectD Frame { get; set; }
    public bool Enabled { get; set; }
    public bool Focused { get; set; }
    public bool Selected { get; set; }
    public bool IsMenuBarItem { get; set; }
    public bool InOpenMenu { get; set; }
    public CandidateTier Tier { get; set; }
    public bool NeedsLabel { get; set; }
    public nint Hwnd { get; set; }

    public PerceptionCandidate(
        IUIAutomationElement element,
        string role,
        string? subrole,
        string label,
        string? value,
        RectD frame,
        bool enabled,
        bool focused,
        bool selected,
        bool isMenuBarItem,
        bool inOpenMenu,
        CandidateTier tier,
        bool needsLabel,
        nint hwnd)
    {
        Element = element;
        Role = role;
        Subrole = subrole;
        Label = label;
        Value = value;
        Frame = frame;
        Enabled = enabled;
        Focused = focused;
        Selected = selected;
        IsMenuBarItem = isMenuBarItem;
        InOpenMenu = inOpenMenu;
        Tier = tier;
        NeedsLabel = needsLabel;
        Hwnd = hwnd;
    }
}

internal sealed class CachedNode
{
    public string Role { get; init; } = "";
    public string? Subrole { get; init; }
    public string? Title { get; init; }
    public string? Detail { get; init; }
    public string? Value { get; init; }
    public RectD? UsableFrame { get; init; }
    public bool Enabled { get; init; }
    public bool Focused { get; init; }
    public bool Selected { get; init; }
    public bool Expanded { get; init; }
    public bool IsOffscreen { get; init; }
    public bool IsPassword { get; init; }
    public bool IsScrollable { get; init; }
    public nint NativeWindowHandle { get; init; }
    public bool IsPartial { get; init; }
    public int[]? RuntimeId { get; init; }
}

internal sealed class RuntimeIdKey : IEquatable<RuntimeIdKey>
{
    private readonly int[] _ids;
    private readonly int _hash;

    public RuntimeIdKey(int[] ids)
    {
        _ids = ids;
        var hc = new HashCode();
        foreach (int id in ids) hc.Add(id);
        _hash = hc.ToHashCode();
    }

    public bool Equals(RuntimeIdKey? other) =>
        other is not null && _hash == other._hash && _ids.AsSpan().SequenceEqual(other._ids);

    public override bool Equals(object? obj) => obj is RuntimeIdKey k && Equals(k);
    public override int GetHashCode() => _hash;
}

internal sealed class PerceptionAXAppState
{
    public RectD? WindowFrame { get; set; }
    public string? WindowTitle { get; set; }
    public nint PrimaryHwnd { get; set; }
    public IUIAutomationElement? FocusedWindow { get; set; }
    public CachedNode? FocusedWindowNode { get; set; }
    public List<IUIAutomationElement> OtherWindows { get; } = new();
    public List<IUIAutomationElement> PopupRoots { get; } = new();
    public IUIAutomationElement? MenuBar { get; set; }
    public IUIAutomationElement? FocusedElement { get; set; }
    public bool Responsive { get; set; } = true;
}

internal sealed class PerceptionCancelFlag
{
    private volatile bool _cancelled;
    public bool IsCancelled => _cancelled;
    public void Cancel() => _cancelled = true;
}

internal static class PerceptionAXSupport
{
    public const int LabelMaxLength = 160;
    public const int TitleMaxLength = 200;
    public const int ValueLimit = 200;

    public static readonly IReadOnlySet<string> InteractiveRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXButton", "AXTextField", "AXTextArea", "AXSecureTextField", "AXSearchField",
        "AXCheckBox", "AXRadioButton", "AXPopUpButton", "AXComboBox", "AXMenuButton",
        "AXLink", "AXMenuItem", "AXMenuBarItem", "AXSlider", "AXIncrementor", "AXStepper",
        "AXDisclosureTriangle", "AXTab", "AXColorWell", "AXDateField", "AXTimeField",
        "AXSwitch", "AXToggle"
    };

    public static readonly IReadOnlySet<string> InteractiveSubroles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXTabButton", "AXSearchField", "AXSecureTextField", "AXSwitch", "AXToggle"
    };

    public static readonly IReadOnlySet<string> ValueRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXTextField", "AXTextArea", "AXSearchField", "AXComboBox",
        "AXDateField", "AXTimeField", "AXCheckBox", "AXRadioButton",
        "AXSwitch", "AXToggle", "AXSlider", "AXIncrementor",
        "AXStepper", "AXPopUpButton"
    };

    public static readonly IReadOnlySet<string> ChildLabelRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXButton", "AXLink", "AXMenuButton", "AXCheckBox", "AXRadioButton", "AXDisclosureTriangle", "AXTab"
    };

    public static readonly IReadOnlySet<string> LeafRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXButton", "AXTextField", "AXTextArea", "AXSecureTextField", "AXSearchField",
        "AXCheckBox", "AXRadioButton", "AXSlider", "AXIncrementor", "AXStepper",
        "AXLink", "AXColorWell", "AXDateField", "AXTimeField", "AXSwitch", "AXToggle",
        "AXStaticText", "AXImage", "AXScrollBar", "AXValueIndicator", "AXSplitter",
        "AXGrowArea", "AXBusyIndicator", "AXProgressIndicator", "AXLevelIndicator",
        "AXRelevanceIndicator", "AXRuler", "AXRulerMarker", "AXHandle", "AXMatte", "AXColumn",
        "Separator", "Thumb", "TitleBar"
    };

    public static readonly IReadOnlySet<string> FloatingRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXWindow", "AXSheet", "AXMenu", "AXPopover", "AXDrawer"
    };

    public static readonly IReadOnlySet<string> ClippingRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXScrollArea", "AXWebArea"
    };

    public static bool IsInteractive(string role, string? subrole) =>
        InteractiveRoles.Contains(role) || (subrole is not null && InteractiveSubroles.Contains(subrole));

    public static bool IsSecure(string role, string? subrole, bool isPasswordProp, nint hwnd)
    {
        if (isPasswordProp || role == "AXSecureTextField" || subrole == "AXSecureTextField")
            return true;

        if (hwnd != nint.Zero)
        {
            nint style = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_STYLE);
            if ((style & Win32Native.ES_PASSWORD) != 0) return true;
            nint passChar = Win32Native.SendMessageW(hwnd, Win32Native.EM_GETPASSWORDCHAR, nint.Zero, nint.Zero);
            if (passChar != nint.Zero) return true;
        }
        return false;
    }

    public static bool IsTimeoutHr(int hr) =>
        hr == UiaIds.UiaTimeoutHResult || hr == UiaIds.RpcTimeoutHResult;

    public static (string Role, string? Subrole) MapControlType(
        int controlType,
        string? ariaRole,
        string? localizedType,
        bool isPassword,
        bool isScrollable,
        bool hasExpandCollapse,
        bool isInsideMenuBar,
        string? frameworkId = null)
    {
        string? aria = ariaRole?.Trim().ToLowerInvariant();
        if (aria is "heading") return ("AXHeading", null);
        if (aria is "searchbox" or "search") return ("AXTextField", "AXSearchField");
        if (aria is "switch") return ("AXSwitch", "AXSwitch");
        if (aria is "tab") return ("AXTab", "AXTabButton");
        if (aria is "link") return ("AXLink", null);

        if (isPassword) return ("AXSecureTextField", "AXSecureTextField");

        return controlType switch
        {
            UiaIds.ButtonControlTypeId => hasExpandCollapse ? ("AXMenuButton", null) : ("AXButton", null),
            UiaIds.CheckBoxControlTypeId => ("AXCheckBox", null),
            UiaIds.RadioButtonControlTypeId => ("AXRadioButton", null),
            UiaIds.ComboBoxControlTypeId => ("AXComboBox", null),
            UiaIds.SplitButtonControlTypeId => ("AXMenuButton", null),
            UiaIds.EditControlTypeId => IsSearchControl(localizedType) ? ("AXTextField", "AXSearchField") : ("AXTextField", null),
            UiaIds.DocumentControlTypeId => IsNativeDocumentTextArea(aria, frameworkId) ? ("AXTextArea", null) : ("AXWebArea", null),
            UiaIds.HyperlinkControlTypeId => ("AXLink", null),
            UiaIds.MenuControlTypeId => ("AXMenu", null),
            UiaIds.MenuBarControlTypeId => ("AXMenuBar", null),
            UiaIds.MenuItemControlTypeId => isInsideMenuBar ? ("AXMenuBarItem", null) : ("AXMenuItem", null),
            UiaIds.TextControlTypeId => ("AXStaticText", null),
            UiaIds.ImageControlTypeId => ("AXImage", null),
            UiaIds.SliderControlTypeId => ("AXSlider", null),
            UiaIds.SpinnerControlTypeId => ("AXStepper", null),
            UiaIds.TabControlTypeId => ("AXTabGroup", null),
            UiaIds.TabItemControlTypeId => ("AXTab", "AXTabButton"),
            UiaIds.ListControlTypeId => ("AXList", null),
            UiaIds.ListItemControlTypeId => ("AXRow", null),
            UiaIds.TreeControlTypeId => ("AXList", null),
            UiaIds.TreeItemControlTypeId => ("AXRow", null),
            UiaIds.DataGridControlTypeId or UiaIds.TableControlTypeId => ("AXTable", null),
            UiaIds.DataItemControlTypeId => ("AXCell", null),
            UiaIds.ToolBarControlTypeId => ("AXToolbar", null),
            UiaIds.GroupControlTypeId => ("AXGroup", null),
            UiaIds.WindowControlTypeId => ("AXWindow", null),
            UiaIds.PaneControlTypeId => isScrollable ? ("AXScrollArea", null) : ("AXGroup", null),
            UiaIds.HeaderControlTypeId or UiaIds.HeaderItemControlTypeId => ("AXColumn", null),
            UiaIds.SeparatorControlTypeId => ("Separator", null),
            UiaIds.ScrollBarControlTypeId => ("AXScrollBar", null),
            UiaIds.ThumbControlTypeId => ("Thumb", null),
            UiaIds.ProgressBarControlTypeId => ("AXProgressIndicator", null),
            UiaIds.TitleBarControlTypeId => ("TitleBar", null),
            UiaIds.AppBarControlTypeId => ("AXToolbar", null),
            _ => ("AXGroup", null)
        };
    }

    private static bool IsSearchControl(string? localized) =>
        localized is not null && localized.Contains("search", StringComparison.OrdinalIgnoreCase);

    private static bool IsNativeDocumentTextArea(string? aria, string? frameworkId)
    {
        if (aria == "textbox") return true;
        if (aria is "document" or "application" or "webarea" or "rootwebarea" or "main" or "region" or "article")
            return false;
        if (string.IsNullOrWhiteSpace(frameworkId)) return false;
        return frameworkId.Trim().ToLowerInvariant() is not
            ("chrome" or "gecko" or "internetexplorer" or "edge" or "safari");
    }

    public static IUIAutomationCacheRequest CreateNodeCacheRequest(IUIAutomation2 uia, bool light)
    {
        uia.CreateCacheRequest(out var req);
        if (req is null) throw new InvalidOperationException("CreateCacheRequest returned null.");
        req.put_AutomationElementMode(AutomationElementMode.Full);
        req.put_TreeScope(TreeScope.Element);

        req.AddProperty(UiaIds.ControlTypePropertyId);
        req.AddProperty(UiaIds.LocalizedControlTypePropertyId);
        req.AddProperty(UiaIds.AriaRolePropertyId);
        req.AddProperty(UiaIds.NamePropertyId);
        req.AddProperty(UiaIds.HelpTextPropertyId);
        req.AddProperty(UiaIds.BoundingRectanglePropertyId);
        req.AddProperty(UiaIds.IsEnabledPropertyId);
        req.AddProperty(UiaIds.HasKeyboardFocusPropertyId);
        req.AddProperty(UiaIds.IsPasswordPropertyId);
        req.AddProperty(UiaIds.IsOffscreenPropertyId);
        req.AddProperty(UiaIds.NativeWindowHandlePropertyId);
        req.AddProperty(UiaIds.FrameworkIdPropertyId);

        if (!light)
        {
            req.AddProperty(UiaIds.ValueValuePropertyId);
            req.AddProperty(UiaIds.ToggleStatePropertyId);
            req.AddProperty(UiaIds.SelectionItemIsSelectedPropertyId);
            req.AddProperty(UiaIds.ExpandCollapseStatePropertyId);
            req.AddPattern(UiaIds.ValuePatternId);
            req.AddPattern(UiaIds.TextPatternId);
            req.AddPattern(UiaIds.ScrollPatternId);
        }
        return req;
    }

    public static CachedNode? ReadCachedNode(IUIAutomationElement el, bool light, bool isInsideMenuBar)
    {
        int hr = el.get_CachedControlType(out int controlType);
        if (hr != 0) return null;

        el.get_CachedLocalizedControlType(out string? localized);
        el.get_CachedAriaRole(out string? ariaRole);
        el.get_CachedName(out string? name);
        el.get_CachedHelpText(out string? help);
        el.get_CachedIsEnabled(out bool enabled);
        el.get_CachedHasKeyboardFocus(out bool focused);
        el.get_CachedIsPassword(out bool isPasswordProp);
        el.get_CachedIsOffscreen(out bool isOffscreen);
        el.get_CachedNativeWindowHandle(out nint hwnd);
        el.get_CachedFrameworkId(out string? frameworkId);
        el.get_CachedBoundingRectangle(out Win32Native.RECT rc);

        bool isScrollable = false;
        bool hasExpandCollapse = false;
        bool selected = false;
        bool expanded = false;
        string? value = null;

        if (!light)
        {
            if (el.GetCachedPropertyValue(UiaIds.SelectionItemIsSelectedPropertyId, out object? selObj) == 0 && selObj is bool sb)
                selected = sb;

            if (el.GetCachedPropertyValue(UiaIds.ExpandCollapseStatePropertyId, out object? ecObj) == 0 && ecObj is int ecInt)
            {
                hasExpandCollapse = ecInt != (int)ExpandCollapseState.LeafNode;
                expanded = ecInt is (int)ExpandCollapseState.Expanded or (int)ExpandCollapseState.PartiallyExpanded;
            }

            Guid scrollIid = new("b38b8077-1fc3-42a5-8cae-d40c2215055a"); // only check if property exists or pattern
            _ = scrollIid;

            if (el.GetCachedPattern(UiaIds.ScrollPatternId, out object? scrollPat) == 0 && scrollPat is not null)
                isScrollable = true;

            bool secure = IsSecure("", null, isPasswordProp, hwnd);
            if (!secure)
            {
                if (el.GetCachedPropertyValue(UiaIds.ToggleStatePropertyId, out object? togObj) == 0 && togObj is int togInt)
                {
                    value = togInt == (int)ToggleState.On ? "1" : togInt == (int)ToggleState.Off ? "0" : null;
                }
                else if (el.GetCachedPropertyValue(UiaIds.ValueValuePropertyId, out object? valObj) == 0 && valObj is string vs)
                {
                    value = TruncateRaw(vs, ValueLimit);
                }
            }
        }

        var (role, subrole) = MapControlType(
            controlType, ariaRole, localized, isPasswordProp, isScrollable, hasExpandCollapse, isInsideMenuBar, frameworkId);

        bool finalSecure = IsSecure(role, subrole, isPasswordProp, hwnd);
        if (finalSecure)
        {
            role = "AXSecureTextField";
            subrole = "AXSecureTextField";
            value = null;
        }
        else if (!light && role == "AXTextArea" && string.IsNullOrEmpty(value) &&
                 el.GetCachedPattern(UiaIds.TextPatternId, out object? cachedTextPat) == 0 &&
                 cachedTextPat is not null)
        {
            value = ReadTextPatternPreview(el, ValueLimit);
        }

        RectD? usable = null;
        if (rc.Width >= 1 && rc.Height >= 1 &&
            Math.Abs(rc.Left) < 100_000 && Math.Abs(rc.Top) < 100_000 &&
            rc.Width < 100_000 && rc.Height < 100_000)
        {
            usable = new RectD(rc.Left, rc.Top, rc.Width, rc.Height);
        }

        el.GetRuntimeId(out int[]? runtimeId);

        return new CachedNode
        {
            Role = role,
            Subrole = subrole,
            Title = Clean(TruncateRaw(name, 400), LabelMaxLength),
            Detail = Clean(TruncateRaw(help, 400), LabelMaxLength),
            Value = value is not null ? Clean(value, ValueLimit) : null,
            UsableFrame = usable,
            Enabled = enabled,
            Focused = focused,
            Selected = selected,
            Expanded = expanded,
            IsOffscreen = isOffscreen,
            IsPassword = finalSecure,
            IsScrollable = isScrollable,
            NativeWindowHandle = hwnd,
            IsPartial = light,
            RuntimeId = runtimeId
        };
    }

    public static string? ReadTextPatternPreview(IUIAutomationElement el, int maxChars = ValueLimit)
    {
        try
        {
            Guid iid = new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a");
            if (el.GetCurrentPatternAs(UiaIds.TextPatternId, ref iid, out object? obj) != 0 ||
                obj is not IUIAutomationTextPattern textPattern)
                return null;

            if (textPattern.get_DocumentRange(out var range) != 0 || range is null)
                return null;

            if (range.GetText(maxChars, out string? txt) != 0 || string.IsNullOrEmpty(txt))
                return null;

            return Clean(txt, maxChars);
        }
        catch
        {
            return null;
        }
    }

    public static string Label(CachedNode node)
    {
        if (!string.IsNullOrEmpty(node.Title)) return node.Title;
        if (!string.IsNullOrEmpty(node.Detail)) return node.Detail;
        return "";
    }

    public static string Clean(string? raw, int max)
    {
        if (string.IsNullOrEmpty(raw) || max <= 0) return "";
        var sb = new StringBuilder(Math.Min(raw.Length, max));
        bool pendingSpace = false;
        int runeCount = 0;

        foreach (var rune in raw.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (rune.Value == 0xFFFC ||
                cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                    or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned)
            {
                if (cat is UnicodeCategory.Control && rune.Value is '\n' or '\r' or '\t')
                {
                    if (sb.Length > 0) pendingSpace = true;
                }
                else if (rune.Value == 0xFFFC && sb.Length > 0)
                {
                    pendingSpace = true;
                }
                continue;
            }
            if (cat is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator)
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                if (runeCount + 1 >= max) break;
                sb.Append(' ');
                runeCount++;
                pendingSpace = false;
            }
            if (runeCount + 1 > max) break;
            sb.Append(rune.ToString());
            runeCount++;
        }

        string res = sb.ToString();
        if (res.EnumerateRunesCount() > max)
            return TrimRunes(res, max - 1) + "…";
        // Check if original text had more meaningful runes beyond max
        if (raw.Trim().Length > res.Length + 4 && runeCount >= max)
            return TrimRunes(res, max - 1) + "…";
        return res;
    }

    public static bool IsMeaningful(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
                return true;
        }
        return false;
    }

    public static bool IsDuplicate(string text, string? parentLabel)
    {
        if (string.IsNullOrEmpty(parentLabel)) return false;
        if (string.Equals(text, parentLabel, StringComparison.OrdinalIgnoreCase)) return true;
        if (text.Length >= 3 && parentLabel.Length <= 240 &&
            parentLabel.Contains(text, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string? TruncateRaw(string? s, int maxUtf16)
    {
        if (string.IsNullOrEmpty(s)) return null;
        return s.Length <= maxUtf16 ? s : s[..maxUtf16];
    }

    private static int EnumerateRunesCount(this string s)
    {
        int n = 0;
        foreach (var _ in s.EnumerateRunes()) n++;
        return n;
    }

    private static string TrimRunes(string s, int maxRunes)
    {
        if (maxRunes <= 0) return "";
        var sb = new StringBuilder();
        int i = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (i++ >= maxRunes) break;
            sb.Append(r.ToString());
        }
        return sb.ToString();
    }
}
