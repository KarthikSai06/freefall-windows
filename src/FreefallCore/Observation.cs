using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace FreefallCore;

public sealed record UIElementInfo(
    int Id,
    string Role,
    string? Subrole = null,
    string Label = "",
    string? Value = null,
    RectD Frame = default,
    bool Enabled = true,
    bool Focused = false,
    bool Selected = false,
    bool IsMenuBarItem = false)
{
    public bool IsSecure =>
        Role == "AXSecureTextField" || Subrole == "AXSecureTextField" ||
        string.Equals(Role, "Password", StringComparison.OrdinalIgnoreCase);

    public bool IsTextInput =>
        Role is "AXTextField" or "AXTextArea" or "AXSecureTextField" or "AXComboBox" or "AXSearchField"
            or "Edit" or "Document" or "ComboBox" ||
        Subrole == "AXSearchField";
}

public sealed class ScreenObservation
{
    public string AppName { get; set; }
    public string? BundleId { get; set; }
    public int Pid { get; set; }
    public string? WindowTitle { get; set; }
    public Canvas Canvas { get; set; }
    public List<UIElementInfo> Elements { get; set; }
    public PointD Cursor { get; set; }
    public byte[]? ScreenshotJpeg { get; set; }
    public List<string> RunningApps { get; set; }
    public bool Truncated { get; set; }
    public bool AccessibilityAvailable { get; set; }
    public bool ScreenRecordingAvailable { get; set; }
    public int CaptureMilliseconds { get; set; }
    public DateTimeOffset Timestamp { get; set; }

    public ScreenObservation(
        string appName,
        string? bundleId = null,
        int pid = 0,
        string? windowTitle = null,
        Canvas? canvas = null,
        List<UIElementInfo>? elements = null,
        PointD cursor = default,
        byte[]? screenshotJpeg = null,
        List<string>? runningApps = null,
        bool truncated = false,
        bool accessibilityAvailable = true,
        bool screenRecordingAvailable = true,
        int captureMilliseconds = 0,
        DateTimeOffset? timestamp = null)
    {
        AppName = appName;
        BundleId = bundleId;
        Pid = pid;
        WindowTitle = windowTitle;
        Canvas = canvas ?? Canvas.Unknown;
        Elements = elements ?? new List<UIElementInfo>();
        Cursor = cursor;
        ScreenshotJpeg = screenshotJpeg;
        RunningApps = runningApps ?? new List<string>();
        Truncated = truncated;
        AccessibilityAvailable = accessibilityAvailable;
        ScreenRecordingAvailable = screenRecordingAvailable;
        CaptureMilliseconds = captureMilliseconds;
        Timestamp = timestamp ?? DateTimeOffset.Now;
    }

    public UIElementInfo? FocusedElement => Elements.FirstOrDefault(e => e.Focused);

    public ScreenObservation CloneWithoutScreenshot() => new(
        appName: AppName,
        bundleId: BundleId,
        pid: Pid,
        windowTitle: WindowTitle,
        canvas: Canvas,
        elements: Elements,
        cursor: Cursor,
        screenshotJpeg: null,
        runningApps: RunningApps,
        truncated: Truncated,
        accessibilityAvailable: AccessibilityAvailable,
        screenRecordingAvailable: ScreenRecordingAvailable,
        captureMilliseconds: CaptureMilliseconds,
        timestamp: Timestamp);
}

public static class ObservationFormatter
{
    public static string RoleName(string role, string? subrole = null)
    {
        switch (subrole)
        {
            case "AXSearchField": return "search";
            case "AXSecureTextField": return "password";
            case "AXTabButton": return "tab";
            case "AXCloseButton": return "close-button";
            case "AXMinimizeButton": return "minimize-button";
            case "AXFullScreenButton":
            case "AXZoomButton": return "zoom-button";
        }

        return role switch
        {
            "AXButton" or "Button" => "button",
            "AXTextField" or "Edit" => "field",
            "AXTextArea" or "Document" => "textarea",
            "AXSecureTextField" or "Password" => "password",
            "AXCheckBox" or "CheckBox" => "checkbox",
            "AXRadioButton" or "RadioButton" => "radio",
            "AXPopUpButton" => "popup",
            "AXComboBox" or "ComboBox" => "combobox",
            "AXMenuButton" or "SplitButton" => "menubutton",
            "AXLink" or "Hyperlink" => "link",
            "AXMenuItem" or "MenuItem" => "menuitem",
            "AXMenuBarItem" => "menu",
            "AXStaticText" or "Text" => "text",
            "AXHeading" => "heading",
            "AXImage" or "Image" => "image",
            "AXSlider" or "Slider" => "slider",
            "AXIncrementor" or "AXStepper" or "Spinner" => "stepper",
            "AXCell" or "DataItem" => "cell",
            "AXRow" or "AXOutlineRow" or "ListItem" or "TreeItem" => "row",
            "AXDisclosureTriangle" => "disclosure",
            "AXTab" or "TabItem" => "tab",
            "AXTabGroup" or "Tab" => "tabs",
            "AXColorWell" => "color",
            "AXDateField" => "date",
            "AXSwitch" => "switch",
            "AXToggle" => "toggle",
            "AXToolbar" or "ToolBar" => "toolbar",
            "AXGroup" or "Group" => "group",
            "AXList" or "List" => "list",
            "AXTable" or "Table" or "DataGrid" => "table",
            "AXScrollArea" or "Pane" => "scroll",
            "AXWebArea" => "webpage",
            "AXSheet" => "sheet",
            "AXDialog" => "dialog",
            "AXWindow" or "Window" => "window",
            _ => Clean(role.StartsWith("AX", StringComparison.Ordinal) ? role[2..].ToLowerInvariant() : role.ToLowerInvariant(), 40)
        };
    }

    public static string Line(UIElementInfo e, Canvas canvas)
    {
        var parts = new StringBuilder();
        parts.Append('#').Append(e.Id).Append(' ').Append(RoleName(e.Role, e.Subrole));

        string label = Clean(e.Label, 70);
        if (label.Length > 0)
        {
            parts.Append(" \"").Append(label).Append('"');
        }

        if (e.Value is not null && !e.IsSecure)
        {
            string vv = Clean(e.Value, 90);
            if (e.Role is "AXCheckBox" or "AXRadioButton" or "AXSwitch" or "AXToggle" or "CheckBox" or "RadioButton")
            {
                if (vv == "1") parts.Append(" (on)");
                else if (vv == "0") parts.Append(" (off)");
            }
            else if (vv.Length > 0 && vv != label)
            {
                parts.Append(" =\"").Append(vv).Append('"');
            }
        }

        var c = canvas.ToCanvas(e.Frame);
        int cx = (int)Math.Round(c.MidX, MidpointRounding.AwayFromZero);
        int cy = (int)Math.Round(c.MidY, MidpointRounding.AwayFromZero);
        parts.Append(" @").Append(cx).Append(',').Append(cy);

        if (e.IsTextInput || c.Width >= 160 || c.Height >= 80)
        {
            int cw = (int)Math.Round(c.Width, MidpointRounding.AwayFromZero);
            int ch = (int)Math.Round(c.Height, MidpointRounding.AwayFromZero);
            parts.Append(' ').Append(cw).Append('x').Append(ch);
        }

        if (e.Focused) parts.Append(" (focused)");
        if (e.Selected) parts.Append(" (selected)");
        if (!e.Enabled) parts.Append(" (disabled)");

        return parts.ToString();
    }

    public static string Format(ScreenObservation obs, IReadOnlyList<string>? feedback = null)
    {
        var lines = new List<string>
        {
            $"<screen time=\"{obs.Timestamp.LocalDateTime:HH:mm:ss}\">"
        };

        string appLine = "app: " + Clean(obs.AppName, 60);
        if (!string.IsNullOrEmpty(obs.WindowTitle))
        {
            string wt = Clean(obs.WindowTitle, 80);
            if (wt.Length > 0) appLine += $"  window: \"{wt}\"";
        }
        lines.Add(appLine);

        var cur = obs.Canvas.ToCanvas(obs.Cursor);
        int cw = (int)Math.Round(obs.Canvas.Size.Width, MidpointRounding.AwayFromZero);
        int ch = (int)Math.Round(obs.Canvas.Size.Height, MidpointRounding.AwayFromZero);
        int curX = (int)Math.Round(cur.X, MidpointRounding.AwayFromZero);
        int curY = (int)Math.Round(cur.Y, MidpointRounding.AwayFromZero);
        lines.Add($"canvas: {cw}x{ch}  cursor: {curX},{curY}");

        if (obs.ScreenshotJpeg is not null)
        {
            lines.Add("screenshot: attached (same coordinate space as the canvas)");
        }

        if (!obs.AccessibilityAvailable)
        {
            lines.Add("elements: unavailable (Accessibility permission missing) — use screenshot coordinates");
        }
        else
        {
            var menuItems = obs.Elements.Where(e => e.IsMenuBarItem).ToList();
            var rest = obs.Elements.Where(e => !e.IsMenuBarItem).ToList();
            if (menuItems.Count > 0)
            {
                lines.Add("menu: " + string.Join("  ", menuItems.Select(e => $"#{e.Id} {Clean(e.Label, 24)}")));
            }
            if (rest.Count == 0)
            {
                lines.Add("elements: none found — use a screenshot (`look screenshot`) and click by coordinates");
            }
            else
            {
                lines.Add("elements:");
                foreach (var e in rest)
                {
                    lines.Add(Line(e, obs.Canvas));
                }
                if (obs.Truncated)
                {
                    lines.Add("… (list truncated; scroll or take a screenshot to see more)");
                }
            }
        }

        if (obs.RunningApps.Count > 0)
        {
            lines.Add("running apps: " + string.Join(", ", obs.RunningApps.Take(30).Select(a => Clean(a, 60))));
        }

        if (feedback is { Count: > 0 })
        {
            lines.Add("results of your last commands:");
            int start = Math.Max(0, feedback.Count - 12);
            for (int i = start; i < feedback.Count; i++)
            {
                lines.Add("- " + Clean(feedback[i], 200));
            }
        }

        lines.Add("</screen>");
        return string.Join("\n", lines);
    }

    public static string Clean(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || max <= 0) return "";
        var runes = new List<Rune>();
        foreach (var r in s.EnumerateRunes())
            runes.Add(r);

        var sb = new StringBuilder();
        bool pendingSpace = false;

        for (int i = 0; i < runes.Count; i++)
        {
            var scalar = runes[i];
            var cat = Rune.GetUnicodeCategory(scalar);
            if (cat is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator)
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            if (scalar.Value == '"')
            {
                sb.Append('\'');
            }
            else if (scalar.Value == '<' && i + 1 < runes.Count && StartsTag(runes[i + 1]))
            {
                sb.Append('‹');
            }
            else
            {
                sb.Append(scalar.ToString());
            }
        }

        string t = sb.ToString();
        var tRunes = t.EnumerateRunes().ToList();
        if (tRunes.Count > max)
        {
            return max == 1
                ? "…"
                : string.Concat(tRunes.Take(max - 1).Select(r => r.ToString())) + "…";
        }
        return t;
    }

    private static bool StartsTag(Rune r) =>
        r.Value == '/' || r.Value == '!' || r.Value == '?' || Rune.IsLetter(r);
}
