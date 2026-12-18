using FreefallCore;

namespace FreefallCore.Tests;

public sealed class KeyCodesTests
{
    public KeyCodesTests() { }

    [Fact]
    public void CanonicalKeysAndAliases()
    {
        AssertEx.Equal<string?>("return", KeyCodes.CanonicalKey("enter"));
        AssertEx.Equal<string?>("return", KeyCodes.CanonicalKey("Return"));
        AssertEx.Equal<string?>("escape", KeyCodes.CanonicalKey("esc"));
        AssertEx.Equal<string?>("delete", KeyCodes.CanonicalKey("backspace"));
        AssertEx.Equal<string?>("forwarddelete", KeyCodes.CanonicalKey("del"));
        AssertEx.Equal<string?>("pagedown", KeyCodes.CanonicalKey("pgdn"));
        AssertEx.Equal<string?>("=", KeyCodes.CanonicalKey("plus"));
        AssertEx.Equal<string?>("f12", KeyCodes.CanonicalKey("F12"));
        AssertEx.Equal<string?>("insert", KeyCodes.CanonicalKey("ins"));
        AssertEx.Equal<string?>("printscreen", KeyCodes.CanonicalKey("prtsc"));
        AssertEx.Equal<string?>("capslock", KeyCodes.CanonicalKey("caps"));
        AssertEx.Equal<string?>("return", KeyCodes.CanonicalKey("⏎"));
        AssertEx.Equal<string?>("up", KeyCodes.CanonicalKey("↑"));
        AssertEx.Null(KeyCodes.CanonicalKey("hyper"));
    }

    [Fact]
    public void VirtualKeyCodesAndExtendedKeys()
    {
        AssertEx.Equal<ushort?>(0x41, KeyCodes.KeyCodeFor("a"));
        AssertEx.Equal<ushort?>(0x0D, KeyCodes.KeyCodeFor("return"));
        AssertEx.Equal<ushort?>(0x09, KeyCodes.KeyCodeFor("tab"));
        AssertEx.Equal<ushort?>(0x20, KeyCodes.KeyCodeFor("space"));
        AssertEx.Equal<ushort?>(0x1B, KeyCodes.KeyCodeFor("escape"));
        AssertEx.Equal<ushort?>(0x25, KeyCodes.KeyCodeFor("left"));
        AssertEx.Equal<ushort?>(0x70, KeyCodes.KeyCodeFor("f1"));
        AssertEx.Equal<ushort?>(0x83, KeyCodes.KeyCodeFor("f20"));
        AssertEx.Equal<ushort?>(0x2D, KeyCodes.KeyCodeFor("insert"));
        AssertEx.Equal<ushort?>(0x2E, KeyCodes.KeyCodeFor("forwarddelete"));
        AssertEx.Equal<ushort?>(0x2C, KeyCodes.KeyCodeFor("printscreen"));
        AssertEx.Equal<ushort?>(0xAF, KeyCodes.KeyCodeFor("volumeup"));
        AssertEx.Null(KeyCodes.KeyCodeFor("nope"));

        AssertEx.True(KeyCodes.IsExtendedKey("left"));
        AssertEx.True(KeyCodes.IsExtendedKey("forwarddelete"));
        AssertEx.True(KeyCodes.IsExtendedKey("keypadenter"));
        AssertEx.True(KeyCodes.IsExtendedKey("printscreen"));
        AssertEx.False(KeyCodes.IsExtendedKey("a"));
        AssertEx.False(KeyCodes.IsExtendedKey("return"));
        AssertEx.False(KeyCodes.IsExtendedKey("delete"));
    }

    [Fact]
    public void ModifiersMapping()
    {
        AssertEx.Equal<KeyModifier?>(KeyModifier.Control, KeyCodes.Modifier("ctrl"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Control, KeyCodes.Modifier("control"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Control, KeyCodes.Modifier("ctl"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Control, KeyCodes.Modifier("⌃"));
        // macOS command names map to Control so macOS-habit LLM output translates cleanly to Windows Ctrl shortcuts
        AssertEx.Equal<KeyModifier?>(KeyModifier.Control, KeyCodes.Modifier("Cmd"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Control, KeyCodes.Modifier("command"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Control, KeyCodes.Modifier("⌘"));

        AssertEx.Equal<KeyModifier?>(KeyModifier.Alt, KeyCodes.Modifier("alt"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Alt, KeyCodes.Modifier("opt"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Alt, KeyCodes.Modifier("option"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Alt, KeyCodes.Modifier("⌥"));

        AssertEx.Equal<KeyModifier?>(KeyModifier.Shift, KeyCodes.Modifier("shift"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Shift, KeyCodes.Modifier("⇧"));

        AssertEx.Equal<KeyModifier?>(KeyModifier.Win, KeyCodes.Modifier("win"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Win, KeyCodes.Modifier("Windows"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Win, KeyCodes.Modifier("super"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Win, KeyCodes.Modifier("meta"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Win, KeyCodes.Modifier("⊞"));

        AssertEx.Equal<KeyModifier?>(KeyModifier.Function, KeyCodes.Modifier("fn"));
        AssertEx.Equal<KeyModifier?>(KeyModifier.Function, KeyCodes.Modifier("function"));
        AssertEx.Null(KeyCodes.Modifier("a"));
    }

    [Fact]
    public void ParseCombo()
    {
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "t"),
            KeyCodes.ParseCombo("ctrl+shift+t"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "t"),
            KeyCodes.ParseCombo("cmd+shift+t"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Win }, "r"),
            KeyCodes.ParseCombo("win+r"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control }, "t"),
            KeyCodes.ParseCombo("cmd+cmd+t"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control }, "t"),
            KeyCodes.ParseCombo("ctrl+cmd+t"));
        AssertEx.Equal<KeyCombo?>(new KeyCombo("tab", 3), KeyCodes.ParseCombo("tab*3"));
        AssertEx.Equal<KeyCombo?>(new KeyCombo("down", 100), KeyCodes.ParseCombo("down*500"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "="),
            KeyCodes.ParseCombo("cmd++"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "="),
            KeyCodes.ParseCombo("ctrl++"));
        AssertEx.Equal<KeyCombo?>(new KeyCombo(new[] { KeyModifier.Shift }, "="), KeyCodes.ParseCombo("+"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "/"),
            KeyCodes.ParseCombo("cmd+?"));
        AssertEx.Equal<KeyCombo?>(new KeyCombo(new[] { KeyModifier.Shift }, "8"), KeyCodes.ParseCombo("*"));
        AssertEx.Equal<KeyCombo?>(
            new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Alt }, "delete"),
            KeyCodes.ParseCombo("ctrl+alt+delete"));
        AssertEx.Equal<KeyCombo?>(new KeyCombo(new[] { KeyModifier.Shift }, "z"), KeyCodes.ParseCombo("Z"));
        AssertEx.Equal<KeyCombo?>(new KeyCombo(new[] { KeyModifier.Control }, "c"), KeyCodes.ParseCombo("ctrl+C"));
        AssertEx.Equal<KeyCombo?>(new KeyCombo(new[] { KeyModifier.Shift }, "a"), KeyCodes.ParseCombo("shift+A"));

        AssertEx.Null(KeyCodes.ParseCombo(""));
        AssertEx.Null(KeyCodes.ParseCombo("shift"));
        AssertEx.Null(KeyCodes.ParseCombo("win"));
        AssertEx.Null(KeyCodes.ParseCombo("ctrl"));
        AssertEx.Null(KeyCodes.ParseCombo("cmd+bogus"));
        AssertEx.Null(KeyCodes.ParseCombo("tab*0"));
        AssertEx.Null(KeyCodes.ParseCombo("é"));
    }

    [Fact]
    public void DisplayName()
    {
        AssertEx.Equal("Ctrl+Shift+T", new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "t").DisplayName);
        AssertEx.Equal("Tab×3", new KeyCombo("tab", 3).DisplayName);
        AssertEx.Equal("Win+E", new KeyCombo(new[] { KeyModifier.Win }, "e").DisplayName);
        AssertEx.Equal("Alt+S", new KeyCombo(new[] { KeyModifier.Alt }, "s").DisplayName);
        AssertEx.Equal("Ctrl+Shift+D", new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "d").DisplayName);
        AssertEx.Equal("Enter", new KeyCombo("return").DisplayName);
        AssertEx.Equal("Esc", new KeyCombo("escape").DisplayName);
        AssertEx.Equal("Backspace", new KeyCombo("delete").DisplayName);
        AssertEx.Equal("Del", new KeyCombo("forwarddelete").DisplayName);
        AssertEx.Equal("F12", new KeyCombo("f12").DisplayName);
        AssertEx.Equal("Down×5", new KeyCombo("down", 5).DisplayName);
    }
}

public sealed class CanvasTests
{
    public CanvasTests() { }

    [Fact]
    public void FittingScalesDownAndKeepsAspect()
    {
        var canvas = Canvas.Fitting(new RectD(0, 0, 1440, 900), maxWidth: 1280);
        AssertEx.Equal(new SizeD(1280, 800), canvas.Size);
        AssertEx.ApproxEqual(1280.0 / 1440.0, canvas.Scale, 1e-9);
    }

    [Fact]
    public void FittingNeverUpscales()
    {
        var canvas = Canvas.Fitting(new RectD(0, 0, 1024, 768), maxWidth: 1568);
        AssertEx.Equal(new SizeD(1024, 768), canvas.Size);
        AssertEx.ApproxEqual(1.0, canvas.Scale, 1e-9);
    }

    [Fact]
    public void RoundTripOnSecondaryDisplay()
    {
        // A display to the right of and above the primary one (negative y in virtual screen space).
        var canvas = Canvas.Fitting(new RectD(1440, -300, 2560, 1440), maxWidth: 1280);
        AssertEx.Equal(new SizeD(1280, 720), canvas.Size);

        var screen = new PointD(2000, 100);
        var c = canvas.ToCanvas(screen);
        AssertEx.ApproxEqual(280, c.X, 1e-9);
        AssertEx.ApproxEqual(200, c.Y, 1e-9);
        var back = canvas.ToScreen(c);
        AssertEx.ApproxEqual(screen.X, back.X, 1e-9);
        AssertEx.ApproxEqual(screen.Y, back.Y, 1e-9);

        var rect = new RectD(1540, -200, 200, 100);
        var cr = canvas.ToCanvas(rect);
        AssertEx.Equal(new RectD(50, 50, 100, 50), cr);
        var rb = canvas.ToScreen(cr);
        AssertEx.ApproxEqual(rect.X, rb.X, 1e-9);
        AssertEx.ApproxEqual(rect.Y, rb.Y, 1e-9);
        AssertEx.ApproxEqual(rect.Width, rb.Width, 1e-9);
        AssertEx.ApproxEqual(rect.Height, rb.Height, 1e-9);
    }

    [Fact]
    public void ContainsWithTolerance()
    {
        var canvas = new Canvas(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));
        AssertEx.True(canvas.ContainsCanvasPoint(new PointD(0, 0)));
        AssertEx.True(canvas.ContainsCanvasPoint(new PointD(1280.5, 800.5)));
        AssertEx.False(canvas.ContainsCanvasPoint(new PointD(-5, 10)));
        AssertEx.False(canvas.ContainsCanvasPoint(new PointD(10, 900)));
    }

    [Fact]
    public void DegenerateDisplay()
    {
        var canvas = Canvas.Fitting(RectD.Empty, maxWidth: 1280);
        AssertEx.Equal(new SizeD(1, 1), canvas.Size);
        AssertEx.Equal(1.0, canvas.Scale);
    }
}
