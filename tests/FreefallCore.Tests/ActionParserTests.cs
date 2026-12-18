using FreefallCore;

namespace FreefallCore.Tests;

public sealed class ActionParserTests
{
    public ActionParserTests() { }

    private static AgentAction Action(string line)
    {
        var parsed = ActionParser.Parse(line);
        if (parsed is ParseResult.Action a)
            return a.Value;
        AssertEx.Fail($"Expected an action for \"{line}\", got {parsed?.ToString() ?? "null"}.");
        return null!;
    }

    private static void AssertInvalid(string line, string? contains = null)
    {
        var parsed = ActionParser.Parse(line);
        if (parsed is not ParseResult.Invalid inv)
        {
            AssertEx.Fail($"Expected invalid for \"{line}\", got {parsed?.ToString() ?? "null"}.");
            return;
        }
        if (contains is not null)
        {
            AssertEx.Contains(contains, inv.Reason);
        }
    }

    private static AgentAction.Click Click(Target t, MouseButton button = MouseButton.Left, int count = 1, params KeyModifier[] mods) =>
        new(t, button, count, mods);

    [Fact]
    public void ClickSynonymsAndTargets()
    {
        foreach (string line in new[]
                 {
                     "click #3", "tap #3", "leftclick #3", "left-click #3",
                     "left_click #3", "CLICK #3", "Click: #3", "click #3."
                 })
        {
            AssertEx.Equal<AgentAction>(Click(new Target.Element(3)), Action(line), line);
        }
        AssertEx.Equal<AgentAction>(Click(new Target.Point(new PointD(640, 400))), Action("click 640,400"));
        AssertEx.Equal<AgentAction>(Click(new Target.Point(new PointD(640, 400))), Action("click @640,400"));
        AssertEx.Equal<AgentAction>(Click(new Target.Point(new PointD(640, 400))), Action("click (640, 400)"));
        AssertEx.Equal<AgentAction>(Click(new Target.Point(new PointD(640, 400))), Action("click 640, 400"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(12)), Action("click [12]"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3)), Action("click #3 \"Send\""));
    }

    [Fact]
    public void ClickVariantsAndModifiers()
    {
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 2), Action("double-click #3"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 2), Action("doubleclick #3"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 2), Action("dblclick #3"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 2), Action("click #3 double"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 2), Action("click #3 twice"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 3), Action("triple-click #3"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 3), Action("click #3 triple"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), MouseButton.Right), Action("right-click #3"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), MouseButton.Right), Action("rightclick #3"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), MouseButton.Right), Action("click #3 right"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), MouseButton.Middle), Action("middleclick #3"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), mods: new[] { KeyModifier.Control }), Action("click #3 cmd"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), mods: new[] { KeyModifier.Control }), Action("click #3 ctrl"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), mods: new[] { KeyModifier.Win }), Action("click #3 win"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), mods: new[] { KeyModifier.Shift }), Action("click #3 with shift"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), mods: new[] { KeyModifier.Control, KeyModifier.Shift }), Action("click #3 cmd+shift"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), mods: new[] { KeyModifier.Control, KeyModifier.Shift }), Action("click #3 ctrl+shift"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 2, mods: new[] { KeyModifier.Alt }), Action("click #3 double opt"));
        AssertEx.Equal<AgentAction>(Click(new Target.Element(3), count: 2, mods: new[] { KeyModifier.Alt }), Action("click #3 double alt"));
    }

    [Fact]
    public void ClickWithoutTargetIsInvalid()
    {
        AssertInvalid("click", contains: "target");
        AssertInvalid("click nowhere", contains: "target");
        AssertInvalid("click #-1", contains: "target");
    }

    [Fact]
    public void MoveAndDrag()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Move(new Target.Element(4)), Action("move #4"));
        AssertEx.Equal<AgentAction>(new AgentAction.Move(new Target.Point(new PointD(10, 20))), Action("hover 10,20"));
        AssertEx.Equal<AgentAction>(new AgentAction.Drag(new Target.Element(3), new Target.Element(9)), Action("drag #3 #9"));
        AssertEx.Equal<AgentAction>(new AgentAction.Drag(new Target.Element(3), new Target.Element(9)), Action("drag #3 to #9"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Drag(new Target.Point(new PointD(10, 10)), new Target.Point(new PointD(20, 20))),
            Action("drag 10,10 -> 20,20"));
        AssertInvalid("move", contains: "target");
        AssertInvalid("drag #3", contains: "two targets");
    }

    [Fact]
    public void ScrollForms()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, 5), Action("scroll down"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, 10), Action("scroll down 10"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, -3), Action("scroll up 3"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, -2, 0), Action("scroll left 2"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 5, 0), Action("scroll right"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(new Target.Element(5), 0, -3), Action("scroll #5 up 3"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(new Target.Point(new PointD(640, 400)), 0, 2), Action("scroll 640,400 down 2"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, 4), Action("scroll down by 4 lines"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(new Target.Element(5), 0, 3), Action("scroll down 3 at #5"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, 7), Action("scroll 7"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, -4), Action("scroll -4"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 2, -6), Action("scroll 2 -6"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, -100), Action("scroll up 500"));
        AssertEx.Equal<AgentAction>(new AgentAction.Scroll(null, 0, 1), Action("swipe down 1"));
    }

    [Fact]
    public void TypeWithQuotesAndEscapes()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Type("hello"), Action("type \"hello\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("apple.com\n"), Action("type \"apple.com\\n\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("a\tb"), Action("type \"a\\tb\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("He said \"hi\""), Action("type \"He said \\\"hi\\\"\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("back\\slash"), Action("type \"back\\\\slash\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("curly quotes"), Action("type “curly quotes”"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("low quotes"), Action("type „low quotes“"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("unterminated rest"), Action("type \"unterminated rest"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("x"), Action("write \"x\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("don't stop"), Action("input \"don't stop\""));
    }

    [Fact]
    public void TypeUnquotedRestOfLine()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Type("hello world"), Action("type hello world"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("spaced   out"), Action("type   spaced   out  "));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("apple.com\n"), Action("type apple.com\\n"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("single quoted"), Action("type 'single quoted'"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("npm test"), Action("type `npm test`"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("it's fine"), Action("type it's fine"));
        AssertEx.Equal<AgentAction>(new AgentAction.Type("C:\\path"), Action("type C:\\path"));
        AssertInvalid("type", contains: "needs text");
    }

    [Fact]
    public void Set()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Set(new Target.Element(7), "hello"), Action("set #7 \"hello\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Set(new Target.Element(7), "hello"), Action("set #7 to \"hello\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Set(new Target.Element(7), "hello world"), Action("set #7 = hello world"));
        AssertEx.Equal<AgentAction>(new AgentAction.Set(new Target.Element(2), "a"), Action("fill #2 \"a\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Set(new Target.Element(7), ""), Action("set #7"));
        AssertInvalid("set \"hello\"", contains: "target");
    }

    [Fact]
    public void KeyCombos()
    {
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "t") }),
            Action("key cmd+shift+t"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "t") }),
            Action("key ctrl+shift+t"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "t") }),
            Action("key Cmd+Shift+T"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Win }, "e") }),
            Action("key win+e"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo("tab", 3) }),
            Action("key tab*3"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "=") }),
            Action("key cmd++"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Shift }, "/") }),
            Action("key cmd+?"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, ",") }),
            Action("key cmd+,"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Shift }, "a") }),
            Action("key A"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, "a") }),
            Action("key cmd+A"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo("return") }),
            Action("key enter"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo("escape") }),
            Action("press esc"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, "l"), new KeyCombo("return") }),
            Action("key cmd+l, enter"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo("tab"), new KeyCombo("tab"), new KeyCombo("return") }),
            Action("key tab then tab and enter"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, "s") }),
            Action("key \"cmd+s\""));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control, KeyModifier.Alt }, "f5") }),
            Action("hotkey ctrl+alt+f5"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Key(new[] { new KeyCombo("down", 10) }),
            Action("key down*10"));
    }

    [Fact]
    public void UnknownKeysAreInvalid()
    {
        AssertInvalid("key blah", contains: "unknown key");
        AssertInvalid("key cmd+shift", contains: "unknown key");
        AssertInvalid("key ctrl+win", contains: "unknown key");
        AssertInvalid("key hyper+t", contains: "unknown key");
        AssertInvalid("key", contains: "at least one key");
    }

    [Fact]
    public void Open()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Open("Edge"), Action("open \"Edge\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Open("Safari"), Action("open \"Safari\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Open("Safari"), Action("open Safari"));
        AssertEx.Equal<AgentAction>(new AgentAction.Open("https://apple.com/mac"), Action("open https://apple.com/mac"));
        AssertEx.Equal<AgentAction>(new AgentAction.Open("Notes"), Action("launch app Notes"));
        AssertEx.Equal<AgentAction>(new AgentAction.Open("apple.com"), Action("go to apple.com"));
        AssertInvalid("open", contains: "app name");
    }

    [Fact]
    public void Wait()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Wait(500), Action("wait 500"));
        AssertEx.Equal<AgentAction>(new AgentAction.Wait(300), Action("wait 300ms"));
        AssertEx.Equal<AgentAction>(new AgentAction.Wait(2000), Action("wait 2s"));
        AssertEx.Equal<AgentAction>(new AgentAction.Wait(1500), Action("wait 1.5 s"));
        AssertEx.Equal<AgentAction>(new AgentAction.Wait(500), Action("wait"));
        AssertEx.Equal<AgentAction>(new AgentAction.Wait(15_000), Action("sleep 60s"));
    }

    [Fact]
    public void LookSayConfirmDone()
    {
        AssertEx.Equal<AgentAction>(new AgentAction.Look(false), Action("look"));
        AssertEx.Equal<AgentAction>(new AgentAction.Look(true), Action("look screenshot"));
        AssertEx.Equal<AgentAction>(new AgentAction.Look(true), Action("screenshot"));
        AssertEx.Equal<AgentAction>(new AgentAction.Say("Hi there"), Action("say \"Hi there\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Say("hello there"), Action("say hello there"));
        AssertEx.Null(ActionParser.Parse("say"));
        AssertEx.Equal<AgentAction>(new AgentAction.Confirm("Send the email?"), Action("confirm \"Send the email?\""));
        AssertEx.Equal<AgentAction>(new AgentAction.Confirm("Continue?"), Action("confirm"));
        foreach (string line in new[] { "done", "Done.", "DONE!", "finish", "completed" })
        {
            AssertEx.Equal<AgentAction>(new AgentAction.Done(), Action(line), line);
        }
        AssertEx.Equal<AgentAction>(new AgentAction.ClearAnnotations(), Action("clear"));
    }

    [Fact]
    public void CircleArrowBoxHighlight()
    {
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Circle, new Target.Element(4), label: "here", color: "red")),
            Action("circle #4 \"here\" red"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Arrow, new Target.Element(4), label: "Click")),
            Action("arrow #4 \"Click\""));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Arrow, new Target.Point(new PointD(100, 200)))),
            Action("point-to 100,200"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Highlight, new Target.Element(3), color: "#ff8800")),
            Action("highlight #3 #FF8800"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Circle, new Target.Element(2), label: "Save", color: "blue")),
            Action("circle #2 in blue labeled Save"));
        AssertInvalid("circle", contains: "target");
    }

    [Fact]
    public void RectLiterals()
    {
        var rect = new RectD(10, 20, 300, 200);
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Box, rect: rect)),
            Action("box 10,20,300,200"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Box, rect: rect, label: "Area")),
            Action("box 10, 20, 300, 200 \"Area\""));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Box, rect: rect, color: "green")),
            Action("box (10,20,300,200) green"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Highlight, rect: rect)),
            Action("highlight 10,20,300,200"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Box, target: new Target.Element(3))),
            Action("box #3"));
        // Two numbers are a point, not a rectangle.
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Circle, target: new Target.Point(new PointD(100, 100)))),
            Action("circle 100,100"));
    }

    [Fact]
    public void Notes()
    {
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Note, target: new Target.Element(12), label: "Click here")),
            Action("note \"Click here\" #12"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Note, target: new Target.Element(12), label: "Click here")),
            Action("note #12 \"Click here\""));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Note, target: new Target.Point(new PointD(640, 400)), label: "Text", color: "blue")),
            Action("note 640,400 \"Text\" blue"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Note, label: "Free floating")),
            Action("note \"Free floating\""));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Note, target: new Target.Element(3), label: "loose words here")),
            Action("note #3 loose words here"));
        AssertInvalid("note", contains: "needs text");
    }

    [Fact]
    public void Draw()
    {
        var pts = new[] { new PointD(100, 100), new PointD(200, 150), new PointD(300, 100) };
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Path, points: pts)),
            Action("draw 100,100 200,150 300,100"));
        AssertEx.Equal<AgentAction>(
            new AgentAction.Annotate(new Annotation(AnnotationKind.Path, points: pts, color: "red")),
            Action("draw 100,100 -> 200,150 -> 300,100 red"));
        AssertInvalid("draw 100,100", contains: "two points");
    }

    [Fact]
    public void ListMarkersBackticksAndFences()
    {
        foreach (string line in new[]
                 {
                     "- click #3", "* click #3", "• click #3", "1. click #3",
                     "12) click #3", "`click #3`", "  - `click #3`"
                 })
        {
            AssertEx.Equal<AgentAction>(Click(new Target.Element(3)), Action(line), line);
        }
        foreach (string line in new[] { "```", "```text", "", "   ", "// comment", "#", "# Heading" })
        {
            AssertEx.Null(ActionParser.Parse(line), line);
        }
        AssertEx.Null(ActionParser.Parse(null));
    }

    [Fact]
    public void ProseFallbackAndInvalidLines()
    {
        AssertEx.Equal<ParseResult?>(new ParseResult.Prose("Sure! Opening Edge now."), ActionParser.Parse("Sure! Opening Edge now."));
        AssertEx.Equal<ParseResult?>(new ParseResult.Prose("Okay."), ActionParser.Parse("Okay."));
        AssertInvalid("frobnicate", contains: "unknown command");
        AssertInvalid("#12", contains: "unknown command");
        AssertInvalid("42", contains: "unknown command");
    }

    [Fact]
    public void StreamingCharacterByCharacter()
    {
        const string reply = "click #3\ntype \"hi\\n\"\nkey cmd+s\nlook\ndone";
        var parser = new StreamingActionParser();
        var results = new List<ParseResult>();
        foreach (char ch in reply)
        {
            results.AddRange(parser.Feed(ch.ToString()));
        }
        AssertEx.Equal(4, results.Count, "the last line has no newline yet");
        AssertEx.Equal("done", parser.Pending);
        results.AddRange(parser.Finish());

        ParseResult[] expected =
        {
            new ParseResult.Action(Click(new Target.Element(3))),
            new ParseResult.Action(new AgentAction.Type("hi\n")),
            new ParseResult.Action(new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, "s") })),
            new ParseResult.Action(new AgentAction.Look(false)),
            new ParseResult.Action(new AgentAction.Done()),
        };
        AssertEx.SequenceEqual(expected, results);
        AssertEx.Equal("", parser.Pending);
        AssertEx.SequenceEqual(Array.Empty<ParseResult>(), parser.Finish());
    }

    [Fact]
    public void StreamingArbitraryChunks()
    {
        const string reply = "- click #1\n```\nscroll down 3\r\nsay \"Done with that\"\n\ndone\n";
        ParseResult[] expected =
        {
            new ParseResult.Action(Click(new Target.Element(1))),
            new ParseResult.Action(new AgentAction.Scroll(null, 0, 3)),
            new ParseResult.Action(new AgentAction.Say("Done with that")),
            new ParseResult.Action(new AgentAction.Done()),
        };
        foreach (int chunkSize in new[] { 1, 2, 3, 5, 7, 11, 64 })
        {
            var parser = new StreamingActionParser();
            var results = new List<ParseResult>();
            for (int i = 0; i < reply.Length; i += chunkSize)
            {
                int len = Math.Min(chunkSize, reply.Length - i);
                results.AddRange(parser.Feed(reply.Substring(i, len)));
            }
            results.AddRange(parser.Finish());
            AssertEx.SequenceEqual(expected, results, $"chunk size {chunkSize}");
        }
    }

    [Fact]
    public void StreamingCRLFSplitAcrossDeltas()
    {
        var parser = new StreamingActionParser();
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(Click(new Target.Element(1))) },
            parser.Feed("click #1\r"));
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(Click(new Target.Element(2))) },
            parser.Feed("\nclick #2\r\n"));
        AssertEx.SequenceEqual(Array.Empty<ParseResult>(), parser.Finish());
    }

    [Fact]
    public void StreamingCRLFEdgeCases()
    {
        // Multi-line CRLF stream including blank CRLF lines and a trailing line without terminator
        const string crlfDoc = "click #1\r\n\r\nwait 200ms\r\nkey ctrl+s\r\n\r\ndone";
        ParseResult[] expected =
        {
            new ParseResult.Action(Click(new Target.Element(1))),
            new ParseResult.Action(new AgentAction.Wait(200)),
            new ParseResult.Action(new AgentAction.Key(new[] { new KeyCombo(new[] { KeyModifier.Control }, "s") })),
            new ParseResult.Action(new AgentAction.Done()),
        };
        foreach (int chunkSize in new[] { 1, 2, 3, 4 })
        {
            var parser = new StreamingActionParser();
            var results = new List<ParseResult>();
            for (int i = 0; i < crlfDoc.Length; i += chunkSize)
            {
                int len = Math.Min(chunkSize, crlfDoc.Length - i);
                results.AddRange(parser.Feed(crlfDoc.Substring(i, len)));
            }
            AssertEx.Equal("done", parser.Pending, $"chunk size {chunkSize}");
            results.AddRange(parser.Finish());
            AssertEx.SequenceEqual(expected, results, $"CRLF chunk size {chunkSize}");
            AssertEx.Equal("", parser.Pending);
        }

        // Split repeatedly right between \r and \n across consecutive chunks
        var splitParser = new StreamingActionParser();
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(Click(new Target.Element(1))) },
            splitParser.Feed("click #1\r"));
        AssertEx.SequenceEqual(Array.Empty<ParseResult>(), splitParser.Feed("\n\r"));
        AssertEx.Equal("", splitParser.Pending);
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(new AgentAction.Look(false)) },
            splitParser.Feed("\nlook\r"));
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(new AgentAction.Done()) },
            splitParser.Feed("\ndone\r"));
        AssertEx.SequenceEqual(Array.Empty<ParseResult>(), splitParser.Feed("\n"));
        AssertEx.SequenceEqual(Array.Empty<ParseResult>(), splitParser.Finish());

        // Standalone \r followed immediately by next command and ending in \r before Finish
        var crParser = new StreamingActionParser();
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(Click(new Target.Element(1))) },
            crParser.Feed("click #1\r"));
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(Click(new Target.Element(2))) },
            crParser.Feed("click #2\r"));
        AssertEx.Equal("", crParser.Pending);
        AssertEx.SequenceEqual(Array.Empty<ParseResult>(), crParser.Finish());
    }

    [Fact]
    public void StreamingResetDropsPartialLine()
    {
        var parser = new StreamingActionParser();
        AssertEx.SequenceEqual(Array.Empty<ParseResult>(), parser.Feed("click #"));
        parser.Reset();
        AssertEx.Equal("", parser.Pending);
        AssertEx.SequenceEqual(
            new ParseResult[] { new ParseResult.Action(new AgentAction.Done()) },
            parser.Feed("done\n"));
    }
}
