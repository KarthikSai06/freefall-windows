using FreefallCore;

namespace FreefallCore.Tests;

public sealed class RiskGateTests
{
    public RiskGateTests() { }

    /// <summary>1:1 canvas so points are easy to read.</summary>
    private readonly Canvas _canvas = new(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));

    private ScreenObservation Screen(string app = "Mail", string? bundleId = "com.apple.mail", params UIElementInfo[] elements) =>
        new(appName: app, bundleId: bundleId, canvas: _canvas, elements: elements.ToList());

    private static UIElementInfo Element(int id, string label, string role = "AXButton", RectD? frame = null) =>
        new(id, role, Label: label, Frame: frame ?? new RectD(0, 0, 60, 20));

    private static AgentAction.Click Click(Target target, MouseButton button = MouseButton.Left) =>
        new(target, button, Count: 1, Modifiers: Array.Empty<KeyModifier>());

    [Fact]
    public void RiskyButtons()
    {
        var s = Screen(
            "Mail",
            "com.apple.mail",
            Element(1, "Send"),
            Element(2, "Delete…"),
            Element(3, "Buy Now – $9.99"),
            Element(4, "Sender"),
            Element(5, "How to delete files on your Mac", role: "AXLink"),
            Element(6, "Send a message", role: "AXTextArea"),
            Element(7, "Place your order", role: "AXLink"),
            Element(8, "Archive"),
            Element(9, "Send", role: "AXStaticText"));

        string? Question(int id) => RiskGate.Question(Click(new Target.Element(id)), s, openedApp: null);

        AssertEx.Equal<string?>("Click “Send” in Mail?", Question(1));
        AssertEx.Equal<string?>("Click “Delete…” in Mail?", Question(2));
        AssertEx.Equal<string?>("Click “Buy Now – $9.99” in Mail?", Question(3));
        AssertEx.Null(Question(4), "whole words only");
        AssertEx.Null(Question(5), "a long link text is not a button label");
        AssertEx.Null(Question(6), "a chat field's placeholder is not a send button");
        AssertEx.Equal<string?>("Click “Place your order” in Mail?", Question(7));
        AssertEx.Null(Question(8));
        AssertEx.Null(Question(9));
        AssertEx.Null(RiskGate.Question(Click(new Target.Element(1), MouseButton.Right), s, openedApp: null), "a right-click opens a menu");
        AssertEx.Null(RiskGate.Question(Click(new Target.Element(42)), s, openedApp: null));
        AssertEx.Null(RiskGate.Question(Click(new Target.Element(1)), screen: null, openedApp: null));
        AssertEx.Null(RiskGate.Question(new AgentAction.Move(new Target.Element(1)), s, openedApp: null));
    }

    [Fact]
    public void WindowsUiaRiskyControls()
    {
        var s = Screen(
            "Windows Explorer",
            "explorer.exe",
            Element(1, "Empty Recycle Bin", role: "Button"),
            Element(2, "Uninstall", role: "MenuItem"),
            Element(3, "Sign out", role: "SplitButton"),
            Element(4, "Place your order", role: "Hyperlink"),
            Element(5, "Send a message", role: "Edit"),
            Element(6, "Delete", role: "Text"));

        AssertEx.Equal<string?>("Click “Empty Recycle Bin” in Windows Explorer?", RiskGate.Question(Click(new Target.Element(1)), s));
        AssertEx.Equal<string?>("Click “Uninstall” in Windows Explorer?", RiskGate.Question(Click(new Target.Element(2)), s));
        AssertEx.Equal<string?>("Click “Sign out” in Windows Explorer?", RiskGate.Question(Click(new Target.Element(3)), s));
        AssertEx.Equal<string?>("Click “Place your order” in Windows Explorer?", RiskGate.Question(Click(new Target.Element(4)), s));
        AssertEx.Null(RiskGate.Question(Click(new Target.Element(5)), s));
        AssertEx.Null(RiskGate.Question(Click(new Target.Element(6)), s));
    }

    [Fact]
    public void PointClickOnARiskyButton()
    {
        var send = Element(1, "Send", frame: new RectD(1000, 700, 80, 30));
        var pane = Element(2, "Compose area", frame: new RectD(0, 0, 1280, 800));
        var s = Screen("Mail", "com.apple.mail", pane, send);

        AssertEx.Equal<string?>(
            "Click “Send” in Mail?",
            RiskGate.Question(Click(new Target.Point(new PointD(1040, 715))), s, openedApp: null));
        AssertEx.Null(RiskGate.Question(Click(new Target.Point(new PointD(200, 200))), s, openedApp: null));
    }

    [Fact]
    public void EnterSendsInMessagingApps()
    {
        var slack = Screen(app: "Slack", bundleId: "com.tinyspeck.slackmacgap");
        var notes = Screen(app: "Notes", bundleId: "com.apple.Notes");
        var enter = new AgentAction.Key(new[] { new KeyCombo("return") });
        var lineBreak = new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Shift }, "return") });

        AssertEx.Equal<string?>("Press Enter in Slack? It sends the message.", RiskGate.Question(enter, slack, openedApp: null));
        AssertEx.Null(RiskGate.Question(lineBreak, slack, openedApp: null));
        AssertEx.Null(RiskGate.Question(enter, notes, openedApp: null));
        AssertEx.Equal<string?>(
            "Type “Hi Sam, ⏎ Running late” in Slack? Enter sends the message.",
            RiskGate.Question(new AgentAction.Type("Hi Sam,\nRunning late"), slack, openedApp: null));
        AssertEx.Equal<string?>(
            "Type “Hi Sam, ⏎ Running late” in Slack? Enter sends the message.",
            RiskGate.Question(new AgentAction.Type("Hi Sam,\r\nRunning late"), slack, openedApp: null));
        AssertEx.NotNull(RiskGate.Question(new AgentAction.Set(new Target.Element(3), "a\nb"), slack, openedApp: null));
        AssertEx.Null(RiskGate.Question(new AgentAction.Type("Hi Sam"), slack, openedApp: null));
        AssertEx.Null(RiskGate.Question(new AgentAction.Type("line one\nline two"), notes, openedApp: null));

        // An `open` earlier in the batch decides where keys and text go.
        AssertEx.Equal<string?>(
            "Type “hi ⏎ ” in Messages? Enter sends the message.",
            RiskGate.Question(new AgentAction.Type("hi\n"), notes, openedApp: "Messages"));
        AssertEx.Null(RiskGate.Question(new AgentAction.Type("hi\n"), slack, openedApp: "Safari"));
    }

    [Fact]
    public void WindowsMessagingAppsAndExeNormalization()
    {
        var enter = new AgentAction.Key(new[] { new KeyCombo("return") });
        var notepad = Screen(app: "Notepad", bundleId: "notepad.exe");

        // .exe normalization on screen.AppName and screen.BundleId
        var slackExe = Screen(app: "Slack.exe", bundleId: null);
        AssertEx.Equal<string?>("Press Enter in Slack.exe? It sends the message.", RiskGate.Question(enter, slackExe));

        var teams = Screen(app: "Microsoft Teams", bundleId: "ms-teams.exe");
        AssertEx.Equal<string?>("Press Enter in Microsoft Teams? It sends the message.", RiskGate.Question(enter, teams));

        AssertEx.NotNull(RiskGate.Question(enter, null, "Telegram Desktop"));
        var telegram = Screen(app: "Telegram", bundleId: "Telegram.EXE");
        AssertEx.Equal<string?>("Press Enter in Telegram? It sends the message.", RiskGate.Question(enter, telegram));

        var whatsapp = Screen(app: "WhatsApp", bundleId: "5319275A.WhatsAppDesktop");
        AssertEx.Equal<string?>("Press Enter in WhatsApp? It sends the message.", RiskGate.Question(enter, whatsapp));

        var phoneLink = Screen(app: "Phone Link", bundleId: "PhoneExperienceHost.exe");
        AssertEx.Equal<string?>("Press Enter in Phone Link? It sends the message.", RiskGate.Question(enter, phoneLink));

        // .exe normalization on openedApp override (including whitespace and uppercase extension)
        AssertEx.Equal<string?>(
            "Press Enter in   Discord.EXE  ? It sends the message.",
            RiskGate.Question(enter, notepad, openedApp: "  Discord.EXE  "));
        AssertEx.Null(RiskGate.Question(enter, teams, openedApp: "notepad.exe"));
    }

    [Fact]
    public void SendShortcuts()
    {
        var notes = Screen(app: "Notes", bundleId: "com.apple.Notes");
        AssertEx.Equal<string?>(
            "Press Ctrl+Enter in Notes? It usually sends or submits.",
            RiskGate.Question(new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, "return") }), notes, openedApp: null));
        AssertEx.Equal<string?>(
            "Press Win+Enter in Notes? It usually sends or submits.",
            RiskGate.Question(new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Win }, "return") }), notes, openedApp: null));

        var sendMail = new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "d") });
        AssertEx.Equal<string?>("Send the message (Ctrl+Shift+D)?", RiskGate.Question(sendMail, Screen(), openedApp: null));
        AssertEx.Null(RiskGate.Question(sendMail, notes, openedApp: null));

        var outlook = Screen(app: "Microsoft Outlook", bundleId: "OUTLOOK.EXE");
        var newOutlook = Screen(app: "Outlook", bundleId: "olk.exe");
        var thunderbird = Screen(app: "Thunderbird", bundleId: "thunderbird.exe");
        var outlookSend = new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Alt }, "s") });

        AssertEx.Equal<string?>("Send the message (Alt+S)?", RiskGate.Question(outlookSend, outlook, openedApp: null));
        AssertEx.Equal<string?>("Send the message (Alt+S)?", RiskGate.Question(outlookSend, newOutlook, openedApp: null));
        AssertEx.Equal<string?>("Send the message (Alt+S)?", RiskGate.Question(outlookSend, thunderbird, openedApp: null));
        AssertEx.Equal<string?>("Send the message (Alt+S)?", RiskGate.Question(outlookSend, notes, openedApp: "Outlook.exe"));
        AssertEx.Null(RiskGate.Question(outlookSend, notes, openedApp: null));

        AssertEx.Null(RiskGate.Question(new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, "t") }), notes, openedApp: null));
    }
}
