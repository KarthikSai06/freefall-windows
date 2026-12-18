using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FreefallCore;

public abstract record ParseResult
{
    private ParseResult() { }
    public sealed record Action(AgentAction Value) : ParseResult;
    public sealed record Prose(string Text) : ParseResult;
    public sealed record Invalid(string Line, string Reason) : ParseResult;
}

public static partial class ActionParser
{
    private static readonly Regex ListMarkerRegex = ListMarkerRegexFactory();

    private static readonly IReadOnlyDictionary<char, char> OpenQuotes = new Dictionary<char, char>
    {
        ['"'] = '"',
        ['“'] = '”',
        ['„'] = '“',
        ['«'] = '»',
    };

    private static readonly HashSet<string> ColorNames = new(StringComparer.Ordinal)
    {
        "red", "orange", "yellow", "green", "blue", "purple", "pink",
        "white", "black", "gray", "grey", "cyan", "teal", "indigo", "brown", "mint",
    };

    public static ParseResult? Parse(string? raw)
    {
        if (raw is null) return null;
        string line = raw.Trim();
        if (line.Length == 0 ||
            line.StartsWith("```", StringComparison.Ordinal) ||
            line.StartsWith("//", StringComparison.Ordinal) ||
            line == "#" ||
            line.StartsWith("# ", StringComparison.Ordinal))
        {
            return null;
        }

        line = ListMarkerRegex.Replace(line, "");
        if (line.Length >= 2 && line.StartsWith('`') && line.EndsWith('`'))
        {
            line = line[1..^1].Trim();
        }
        if (line.Length == 0) return null;

        var tokens = Tokenize(line);
        if (tokens.Count == 0) return null;

        string command = tokens[0].Text.ToLowerInvariant();
        while (command.Length > 1 && command[^1] is ':' or '.' or '!')
        {
            command = command[..^1];
        }

        var c = new ArgCursor(line, tokens.GetRange(1, tokens.Count - 1));

        switch (command)
        {
            case "click":
            case "tap":
            case "leftclick":
            case "left-click":
            case "left_click":
                return ParseClick(line, c, MouseButton.Left, 1);

            case "doubleclick":
            case "double-click":
            case "double_click":
            case "dblclick":
                return ParseClick(line, c, MouseButton.Left, 2);

            case "tripleclick":
            case "triple-click":
            case "triple_click":
                return ParseClick(line, c, MouseButton.Left, 3);

            case "rightclick":
            case "right-click":
            case "right_click":
            case "contextclick":
                return ParseClick(line, c, MouseButton.Right, 1);

            case "middleclick":
            case "middle-click":
                return ParseClick(line, c, MouseButton.Middle, 1);

            case "move":
            case "hover":
            case "mouse":
            case "moveto":
            case "mouseto":
            {
                var target = c.Target();
                return target is null
                    ? new ParseResult.Invalid(line, "move needs a target like #12 or 640,400")
                    : new ParseResult.Action(new AgentAction.Move(target));
            }

            case "drag":
            case "dragto":
            {
                var a = c.Target();
                c.Skip("to", "->", "→");
                var b = c.Target();
                return a is null || b is null
                    ? new ParseResult.Invalid(line, "drag needs two targets: drag #3 #9")
                    : new ParseResult.Action(new AgentAction.Drag(a, b));
            }

            case "scroll":
            case "swipe":
                return ParseScroll(c);

            case "type":
            case "write":
            case "input":
            case "enter_text":
            case "typetext":
            {
                string? text = c.RestAsString();
                return string.IsNullOrEmpty(text)
                    ? new ParseResult.Invalid(line, "type needs text: type \"hello\"")
                    : new ParseResult.Action(new AgentAction.Type(text));
            }

            case "set":
            case "fill":
            case "replace":
            case "settext":
            {
                var target = c.Target();
                if (target is null)
                    return new ParseResult.Invalid(line, "set needs a target and text: set #7 \"hello\"");
                c.Skip("to", "=");
                string text = c.RestAsString() ?? "";
                return new ParseResult.Action(new AgentAction.Set(target, text));
            }

            case "key":
            case "keys":
            case "press":
            case "hotkey":
            case "shortcut":
            case "keypress":
            case "keystroke":
                return ParseKey(line, c);

            case "open":
            case "launch":
            case "goto":
            case "go":
            case "navigate":
            case "visit":
            case "activate":
            {
                c.Skip("to", "app");
                string? target = c.RestAsString();
                return string.IsNullOrEmpty(target)
                    ? new ParseResult.Invalid(line, "open needs an app name or URL: open \"Edge\"")
                    : new ParseResult.Action(new AgentAction.Open(target));
            }

            case "wait":
            case "sleep":
            case "pause":
            case "delay":
            {
                int ms = c.Duration() ?? 500;
                return new ParseResult.Action(new AgentAction.Wait(Math.Clamp(ms, 0, 15_000)));
            }

            case "look":
            case "observe":
            case "refresh":
            case "inspect":
            {
                string rest = (c.RestAsString() ?? "").ToLowerInvariant();
                bool shot = rest.Contains("screenshot", StringComparison.Ordinal) ||
                            rest.Contains("image", StringComparison.Ordinal) ||
                            rest.Contains("shot", StringComparison.Ordinal) ||
                            rest.Contains("screen", StringComparison.Ordinal);
                return new ParseResult.Action(new AgentAction.Look(shot));
            }

            case "screenshot":
            case "snap":
            case "capture":
                return new ParseResult.Action(new AgentAction.Look(true));

            case "say":
            case "tell":
            case "reply":
            case "answer":
            case "respond":
            case "speak":
            {
                string? text = c.RestAsString();
                return string.IsNullOrEmpty(text)
                    ? null
                    : new ParseResult.Action(new AgentAction.Say(text));
            }

            case "circle":
            case "ring":
            case "mark":
                return ParseShape(line, c, AnnotationKind.Circle);

            case "arrow":
            case "point":
            case "pointer":
            case "pointto":
            case "point-to":
            case "point_to":
            case "indicate":
                return ParseShape(line, c, AnnotationKind.Arrow);

            case "box":
            case "rect":
            case "rectangle":
            case "outline":
            case "frame":
                return ParseShape(line, c, AnnotationKind.Box);

            case "highlight":
            case "hl":
            case "emphasize":
                return ParseShape(line, c, AnnotationKind.Highlight);

            case "note":
            case "label":
            case "caption":
            case "bubble":
            case "annotate":
            case "text":
                return ParseNote(line, c);

            case "draw":
            case "path":
            case "line":
            case "scribble":
            case "sketch":
            case "polyline":
                return ParseDraw(line, c);

            case "clear":
            case "erase":
            case "cleanup":
            case "clearall":
            case "clear-annotations":
            case "clear_annotations":
                return new ParseResult.Action(new AgentAction.ClearAnnotations());

            case "confirm":
            case "ask":
            case "approve":
            case "askuser":
            case "ask_user":
            {
                string? q = c.RestAsString();
                string question = string.IsNullOrEmpty(q) ? "Continue?" : q;
                return new ParseResult.Action(new AgentAction.Confirm(question));
            }

            case "done":
            case "finish":
            case "finished":
            case "complete":
            case "completed":
            case "end":
            case "stop":
            case "exit":
                return new ParseResult.Action(new AgentAction.Done());

            default:
                if (tokens[0].Text.Length > 0 && char.IsLetter(tokens[0].Text[0]) &&
                    (line.Contains(' ', StringComparison.Ordinal) ||
                     line[^1] is '.' or '!' or '?'))
                {
                    return new ParseResult.Prose(line);
                }
                return new ParseResult.Invalid(line, $"unknown command \"{tokens[0].Text}\"");
        }
    }

    private static ParseResult ParseClick(string line, ArgCursor c, MouseButton defaultButton, int defaultCount)
    {
        var target = c.Target();
        if (target is null)
            return new ParseResult.Invalid(line, "click needs a target like #12 or 640,400");

        int count = defaultCount;
        var button = defaultButton;
        var modifiers = new List<KeyModifier>();

        while (c.Next() is { } tok)
        {
            string word = tok.Text.Trim(',', ';').ToLowerInvariant();
            switch (word)
            {
                case "double":
                case "twice":
                case "x2":
                case "2x":
                case "dbl":
                    count = 2;
                    break;
                case "triple":
                case "thrice":
                case "x3":
                case "3x":
                    count = 3;
                    break;
                case "right":
                case "secondary":
                case "context":
                    button = MouseButton.Right;
                    break;
                case "middle":
                    button = MouseButton.Middle;
                    break;
                case "left":
                case "primary":
                case "once":
                case "with":
                case "holding":
                case "and":
                    break;
                default:
                    var parts = word.Split('+', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0)
                    {
                        var parsed = new List<KeyModifier>(parts.Length);
                        bool allMods = true;
                        foreach (string p in parts)
                        {
                            var m = KeyCodes.Modifier(p);
                            if (m is null) { allMods = false; break; }
                            parsed.Add(m.Value);
                        }
                        if (allMods)
                        {
                            foreach (var m in parsed)
                            {
                                if (!modifiers.Contains(m)) modifiers.Add(m);
                            }
                        }
                    }
                    break;
            }
        }

        return new ParseResult.Action(new AgentAction.Click(target, button, count, modifiers));
    }

    private static ParseResult ParseScroll(ArgCursor c)
    {
        var target = c.Target();
        string? direction = null;
        var numbers = new List<int>();

        while (c.Peek() is not null)
        {
            if (target is null && c.Target() is { } laterTarget)
            {
                target = laterTarget;
                continue;
            }
            var tok = c.Next()!;
            string w = tok.Text.Trim(',', ';').ToLowerInvariant();
            switch (w)
            {
                case "up":
                case "down":
                case "left":
                case "right":
                    direction = w;
                    break;
                case "by":
                case "lines":
                case "line":
                case "ticks":
                case "times":
                case "at":
                    break;
                default:
                    if (int.TryParse(w, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                        numbers.Add(n);
                    break;
            }
        }

        int dx = 0;
        int dy = 0;
        if (direction is not null)
        {
            int amount = Math.Min(numbers.Count > 0 ? Math.Abs(numbers[0]) : 5, 100);
            switch (direction)
            {
                case "up": dy = -amount; break;
                case "down": dy = amount; break;
                case "left": dx = -amount; break;
                case "right": dx = amount; break;
            }
        }
        else if (numbers.Count >= 2)
        {
            dx = Math.Clamp(numbers[0], -100, 100);
            dy = Math.Clamp(numbers[1], -100, 100);
        }
        else if (numbers.Count == 1)
        {
            dy = Math.Clamp(numbers[0], -100, 100);
        }
        else
        {
            dy = 5;
        }

        return new ParseResult.Action(new AgentAction.Scroll(target, dx, dy));
    }

    private static ParseResult ParseKey(string line, ArgCursor c)
    {
        var combos = new List<KeyCombo>();
        while (c.Next() is { } tok)
        {
            string t = tok.Text;
            if (!tok.Quoted)
            {
                if (t.StartsWith(',')) t = t.TrimStart(',');
                if (!t.EndsWith("+,", StringComparison.Ordinal)) t = t.TrimEnd(',');
                string lower = t.ToLowerInvariant();
                if (t.Length == 0 || lower is "then" or "and") continue;
            }
            var combo = KeyCodes.ParseCombo(t);
            if (combo is null)
                return new ParseResult.Invalid(line, $"unknown key \"{tok.Text}\" (use names like ctrl+shift+t, enter, tab, esc, up, f5)");
            combos.Add(combo);
        }
        return combos.Count == 0
            ? new ParseResult.Invalid(line, "key needs at least one key, e.g. key ctrl+s")
            : new ParseResult.Action(new AgentAction.Key(combos));
    }

    private static ParseResult ParseShape(string line, ArgCursor c, AnnotationKind kind)
    {
        RectD? rect = kind is AnnotationKind.Box or AnnotationKind.Highlight or AnnotationKind.Circle
            ? c.RectLiteral()
            : null;
        var target = rect is null ? c.Target() : null;
        if (target is null && rect is null)
        {
            string wire = kind.ToString().ToLowerInvariant();
            return new ParseResult.Invalid(line, $"{wire} needs a target like #12, 640,400 or x,y,w,h");
        }
        var (label, color) = c.LabelAndColor();
        return new ParseResult.Action(new AgentAction.Annotate(new Annotation(kind, target, rect, null, label, color)));
    }

    private static ParseResult ParseNote(string line, ArgCursor c)
    {
        var target = c.Target();
        string? label = null;
        string? color = null;
        if (target is null && c.Peek() is { Quoted: true })
        {
            label = c.Next()!.Text;
            target = c.Target();
            (_, color) = c.LabelAndColor();
        }
        else
        {
            (label, color) = c.LabelAndColor();
        }
        if (string.IsNullOrEmpty(label))
            return new ParseResult.Invalid(line, "note needs text: note \"Click here\" #12");
        return new ParseResult.Action(new AgentAction.Annotate(new Annotation(AnnotationKind.Note, target, null, null, label, color)));
    }

    private static ParseResult ParseDraw(string line, ArgCursor c)
    {
        var points = new List<PointD>();
        while (c.PointLiteral() is { } p)
        {
            points.Add(p);
            c.Skip("->", "→", "to", "-");
        }
        if (points.Count < 2)
            return new ParseResult.Invalid(line, "draw needs at least two points: draw 100,100 200,150 300,100");
        var (label, color) = c.LabelAndColor();
        return new ParseResult.Action(new AgentAction.Annotate(new Annotation(AnnotationKind.Path, null, null, points, label, color)));
    }

    private sealed record Token(string Text, bool Quoted, int Offset);

    private static List<Token> Tokenize(string line)
    {
        var outTokens = new List<Token>();
        int i = 0;
        int n = line.Length;

        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(line[i])) i++;
            if (i >= n) break;

            int startOffset = i;
            char ch = line[i];

            if (OpenQuotes.TryGetValue(ch, out char close))
            {
                i++;
                var buf = new StringBuilder();
                while (i < n)
                {
                    char c = line[i];
                    if (c == '\\' && i + 1 < n)
                    {
                        char next = line[i + 1];
                        switch (next)
                        {
                            case 'n': buf.Append('\n'); i += 2; continue;
                            case 't': buf.Append('\t'); i += 2; continue;
                            case 'r': buf.Append('\r'); i += 2; continue;
                            case '\\': buf.Append('\\'); i += 2; continue;
                            case '"': buf.Append('"'); i += 2; continue;
                            case '”': buf.Append('”'); i += 2; continue;
                            case '“': buf.Append('“'); i += 2; continue;
                        }
                    }
                    if (c == close || (close != '"' && c == '"'))
                    {
                        i++;
                        break;
                    }
                    buf.Append(c);
                    i++;
                }
                outTokens.Add(new Token(buf.ToString(), Quoted: true, Offset: startOffset));
            }
            else
            {
                int start = i;
                while (i < n && !char.IsWhiteSpace(line[i])) i++;
                outTokens.Add(new Token(line[start..i], Quoted: false, Offset: startOffset));
            }
        }
        return outTokens;
    }

    private sealed class ArgCursor
    {
        private readonly string _line;
        private readonly List<Token> _tokens;
        private int _index;

        public ArgCursor(string line, List<Token> tokens)
        {
            _line = line;
            _tokens = tokens;
        }

        public Token? Peek(int offset = 0)
        {
            int idx = _index + offset;
            return idx >= 0 && idx < _tokens.Count ? _tokens[idx] : null;
        }

        public Token? Next()
        {
            if (_index >= _tokens.Count) return null;
            return _tokens[_index++];
        }

        public void Skip(params string[] words)
        {
            while (Peek() is { Quoted: false } t)
            {
                string lower = t.Text.ToLowerInvariant();
                bool match = false;
                foreach (string w in words)
                {
                    if (lower == w) { match = true; break; }
                }
                if (!match) break;
                _index++;
            }
        }

        public Target? Target()
        {
            if (Peek() is not { Quoted: false } t) return null;

            if (t.Text.StartsWith('#'))
            {
                string idText = t.Text[1..].TrimEnd(',', ';', ':', '.', ')', ']');
                if (idText.Length > 0 && idText.Length <= 5 &&
                    int.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id >= 0)
                {
                    _index++;
                    return new Target.Element(id);
                }
            }

            if (t.Text.StartsWith('[') && t.Text.EndsWith(']') && t.Text.Length >= 3)
            {
                string inner = t.Text[1..^1];
                if (int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                {
                    _index++;
                    return new Target.Element(id);
                }
            }

            if (PointLiteral() is { } pt)
                return new Target.Point(pt);

            return null;
        }

        public PointD? PointLiteral()
        {
            if (Peek() is not { Quoted: false } t) return null;
            var nums = Numbers(t.Text);
            if (nums.Count == 2 && t.Text.Contains(',', StringComparison.Ordinal))
            {
                _index++;
                return new PointD(nums[0], nums[1]);
            }
            if (nums.Count == 1 && t.Text.EndsWith(',') && Peek(1) is { Quoted: false } next)
            {
                var nextNums = Numbers(next.Text);
                if (nextNums.Count == 1)
                {
                    _index += 2;
                    return new PointD(nums[0], nextNums[0]);
                }
            }
            return null;
        }

        public RectD? RectLiteral()
        {
            if (Peek() is not { Quoted: false } t) return null;
            var nums = Numbers(t.Text);
            int consumed = 1;
            string prevText = t.Text;
            while (nums.Count < 4 && Peek(consumed) is { Quoted: false } n && prevText.EndsWith(','))
            {
                var more = Numbers(n.Text);
                if (more.Count == 0) break;
                nums.AddRange(more);
                prevText = n.Text;
                consumed++;
            }
            if (nums.Count == 4 && t.Text.Contains(',', StringComparison.Ordinal))
            {
                _index += consumed;
                return new RectD(nums[0], nums[1], nums[2], nums[3]);
            }
            return null;
        }

        public int? Duration()
        {
            if (Peek() is not { Quoted: false } t) return null;
            string w = t.Text.ToLowerInvariant();
            double value;
            bool unitSeconds = false;

            if (w.EndsWith("ms", StringComparison.Ordinal) &&
                double.TryParse(w[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double msVal))
            {
                value = msVal;
            }
            else if (w.EndsWith('s') &&
                     double.TryParse(w[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sVal))
            {
                value = sVal;
                unitSeconds = true;
            }
            else if (double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain))
            {
                value = plain;
                string? unit = Peek(1)?.Text.ToLowerInvariant();
                if (unit is "s" or "sec" or "secs" or "second" or "seconds")
                {
                    unitSeconds = true;
                    _index++;
                }
                else if (unit == "ms")
                {
                    _index++;
                }
            }
            else
            {
                return null;
            }

            _index++;
            double millis = unitSeconds ? value * 1000.0 : value;
            if (double.IsNaN(millis) || double.IsInfinity(millis)) return null;
            return (int)Math.Round(millis, MidpointRounding.AwayFromZero);
        }

        public string? RestAsString()
        {
            var t = Peek();
            if (t is null) return null;
            if (t.Quoted)
            {
                _index++;
                return t.Text;
            }
            _index = _tokens.Count;
            string rest = _line[t.Offset..].Trim();
            if (rest.Length == 0) return null;
            return Unescape(StripEnclosingQuotes(rest));
        }

        public (string? Label, string? Color) LabelAndColor()
        {
            string? label = null;
            string? color = null;
            var words = new List<string>();
            while (Next() is { } tok)
            {
                if (tok.Quoted)
                {
                    if (label is null) label = tok.Text;
                    else words.Add(tok.Text);
                }
                else if (IsColor(tok.Text) && color is null)
                {
                    color = tok.Text.ToLowerInvariant();
                }
                else if (tok.Text.ToLowerInvariant() is not ("in" or "with" or "color" or "colour" or "labeled" or "labelled" or "saying"))
                {
                    words.Add(tok.Text);
                }
            }
            if (label is null && words.Count > 0)
            {
                label = string.Join(" ", words);
            }
            return (label, color);
        }

        private static bool IsColor(string raw)
        {
            string w = raw.ToLowerInvariant();
            if (ColorNames.Contains(w)) return true;
            if (w.StartsWith('#') && w.Length == 7)
            {
                bool allHex = true;
                bool hasLetter = false;
                for (int i = 1; i < w.Length; i++)
                {
                    char c = w[i];
                    bool isHex = char.IsAsciiHexDigit(c);
                    if (!isHex) { allHex = false; break; }
                    if (char.IsAsciiLetter(c)) hasLetter = true;
                }
                return allHex && hasLetter;
            }
            return false;
        }

        private static List<double> Numbers(string token)
        {
            string cleaned = token.Trim('@', '(', ')', '[', ']');
            var parts = cleaned.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var outNums = new List<double>(parts.Length);
            foreach (string part in parts)
            {
                string trimmed = part.Trim(' ', ';', ')', '(');
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
                    double.IsFinite(d))
                {
                    outNums.Add(d);
                }
            }
            return outNums;
        }

        private static string StripEnclosingQuotes(string s)
        {
            if (s.Length < 2) return s;
            char first = s[0];
            char last = s[^1];
            if ((first == '\'' && last == '\'') ||
                (first == '‘' && last == '’') ||
                (first == '`' && last == '`'))
            {
                return s[1..^1];
            }
            return s;
        }

        private static string Unescape(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '\\' && i + 1 < s.Length)
                {
                    char next = s[i + 1];
                    switch (next)
                    {
                        case 'n': sb.Append('\n'); i++; continue;
                        case 't': sb.Append('\t'); i++; continue;
                        case 'r': sb.Append('\r'); i++; continue;
                        case '\\': sb.Append('\\'); i++; continue;
                        case '"': sb.Append('"'); i++; continue;
                    }
                }
                sb.Append(ch);
            }
            return sb.ToString();
        }
    }

    [GeneratedRegex(@"^(?:[-*•]\s+|\d{1,2}[.)]\s+)")]
    private static partial Regex ListMarkerRegexFactory();
}

public sealed class StreamingActionParser
{
    private string _buffer = "";

    public string Pending => _buffer;

    public IReadOnlyList<ParseResult> Feed(string chunk)
    {
        _buffer += chunk;
        var results = new List<ParseResult>();
        int start = 0;
        for (int i = 0; i < _buffer.Length; i++)
        {
            char c = _buffer[i];
            if (c == '\r' || c == '\n')
            {
                string line = _buffer[start..i];
                if (c == '\r' && i + 1 < _buffer.Length && _buffer[i + 1] == '\n')
                    i++;
                start = i + 1;
                if (ActionParser.Parse(line) is { } parsed)
                    results.Add(parsed);
            }
        }
        if (start > 0)
            _buffer = _buffer[start..];
        return results;
    }

    public IReadOnlyList<ParseResult> Finish()
    {
        string remainder = _buffer;
        _buffer = "";
        if (remainder.Length == 0) return Array.Empty<ParseResult>();
        return ActionParser.Parse(remainder) is { } parsed
            ? new[] { parsed }
            : Array.Empty<ParseResult>();
    }

    public void Reset() => _buffer = "";
}
