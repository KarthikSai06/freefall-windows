using System;
using System.Collections.Generic;
using System.Linq;

namespace FreefallCore;

/// <summary>A target in a model command: an accessibility element ID (#12) or canvas coordinates (640,400).</summary>
public abstract record Target
{
    private Target() { }

    public sealed record Element(int Id) : Target;
    public sealed record Point(PointD CanvasPoint) : Target;

    public string ShortDescription => this switch
    {
        Element e => $"#{e.Id}",
        Point p => $"{(int)Math.Round(p.CanvasPoint.X, MidpointRounding.AwayFromZero)},{(int)Math.Round(p.CanvasPoint.Y, MidpointRounding.AwayFromZero)}",
        _ => ""
    };
}

public enum MouseButton
{
    Left,
    Right,
    Middle
}

public enum KeyModifier
{
    Control,
    Alt,
    Shift,
    Win,
    Function
}

public sealed record KeyCombo : IEquatable<KeyCombo>
{
    public IReadOnlyList<KeyModifier> Modifiers { get; }
    public string Key { get; }
    public int RepeatCount { get; }

    public KeyCombo(IReadOnlyList<KeyModifier>? modifiers, string key, int repeatCount = 1)
    {
        Modifiers = modifiers ?? Array.Empty<KeyModifier>();
        Key = key;
        RepeatCount = Math.Max(1, repeatCount);
    }

    public KeyCombo(string key, int repeatCount = 1)
        : this(Array.Empty<KeyModifier>(), key, repeatCount) { }

    public string DisplayName
    {
        get
        {
            var parts = new List<string>(Modifiers.Count + 1);
            foreach (var m in Modifiers)
            {
                parts.Add(m switch
                {
                    KeyModifier.Control => "Ctrl",
                    KeyModifier.Alt => "Alt",
                    KeyModifier.Shift => "Shift",
                    KeyModifier.Win => "Win",
                    KeyModifier.Function => "Fn",
                    _ => m.ToString()
                });
            }
            if (!string.IsNullOrEmpty(Key))
            {
                parts.Add(FormatKeyName(Key));
            }
            var baseText = string.Join("+", parts);
            return RepeatCount > 1 ? $"{baseText}×{RepeatCount}" : baseText;
        }
    }

    private static string FormatKeyName(string key) => key switch
    {
        "return" => "Enter",
        "keypadenter" => "Enter",
        "escape" => "Esc",
        "delete" => "Backspace",
        "forwarddelete" => "Del",
        "space" => "Space",
        "tab" => "Tab",
        "pageup" => "PgUp",
        "pagedown" => "PgDn",
        "capslock" => "CapsLock",
        "volumeup" => "VolUp",
        "volumedown" => "VolDown",
        _ when key.Length == 1 => key.ToUpperInvariant(),
        _ when key.StartsWith("f", StringComparison.Ordinal) && key.Length <= 3 && int.TryParse(key.AsSpan(1), out _) => key.ToUpperInvariant(),
        _ when key.Length > 1 => char.ToUpperInvariant(key[0]) + key[1..],
        _ => key
    };

    public bool Equals(KeyCombo? other) =>
        other is not null &&
        Key == other.Key &&
        RepeatCount == other.RepeatCount &&
        Modifiers.SequenceEqual(other.Modifiers);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Key);
        hash.Add(RepeatCount);
        foreach (var m in Modifiers) hash.Add(m);
        return hash.ToHashCode();
    }
}

public enum AnnotationKind
{
    Circle,
    Arrow,
    Box,
    Highlight,
    Note,
    Path
}

public sealed record Annotation : IEquatable<Annotation>
{
    public AnnotationKind Kind { get; }
    public Target? Target { get; }
    public RectD? Rect { get; }
    public IReadOnlyList<PointD> Points { get; }
    public string? Label { get; }
    public string? Color { get; }

    public Annotation(
        AnnotationKind kind,
        Target? target = null,
        RectD? rect = null,
        IReadOnlyList<PointD>? points = null,
        string? label = null,
        string? color = null)
    {
        Kind = kind;
        Target = target;
        Rect = rect;
        Points = points ?? Array.Empty<PointD>();
        Label = label;
        Color = color;
    }

    public string KindWireName => Kind switch
    {
        AnnotationKind.Circle => "circle",
        AnnotationKind.Arrow => "arrow",
        AnnotationKind.Box => "box",
        AnnotationKind.Highlight => "highlight",
        AnnotationKind.Note => "note",
        AnnotationKind.Path => "path",
        _ => "circle"
    };

    public bool Equals(Annotation? other) =>
        other is not null &&
        Kind == other.Kind &&
        Equals(Target, other.Target) &&
        Equals(Rect, other.Rect) &&
        Points.SequenceEqual(other.Points) &&
        Label == other.Label &&
        Color == other.Color;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Target);
        hash.Add(Rect);
        foreach (var p in Points) hash.Add(p);
        hash.Add(Label);
        hash.Add(Color);
        return hash.ToHashCode();
    }
}

/// <summary>One parsed line from the model's action stream.</summary>
public abstract record AgentAction
{
    private AgentAction() { }

    public sealed record Click(Target Target, MouseButton Button = MouseButton.Left, int Count = 1, IReadOnlyList<KeyModifier>? Modifiers = null) : AgentAction
    {
        public IReadOnlyList<KeyModifier> EffectiveModifiers => Modifiers ?? Array.Empty<KeyModifier>();
        public bool Equals(Click? other) =>
            other is not null && Equals(Target, other.Target) && Button == other.Button && Count == other.Count &&
            EffectiveModifiers.SequenceEqual(other.EffectiveModifiers);
        public override int GetHashCode()
        {
            var h = new HashCode();
            h.Add(Target);
            h.Add(Button);
            h.Add(Count);
            foreach (var m in EffectiveModifiers) h.Add(m);
            return h.ToHashCode();
        }
    }

    public sealed record Move(Target Target) : AgentAction;
    public sealed record Drag(Target From, Target To) : AgentAction;
    public sealed record Scroll(Target? Target, int Dx, int Dy) : AgentAction;
    public sealed record Type(string Text) : AgentAction;
    public sealed record Set(Target Target, string Text) : AgentAction;

    public sealed record Key(IReadOnlyList<KeyCombo> Combos) : AgentAction
    {
        public bool Equals(Key? other) => other is not null && Combos.SequenceEqual(other.Combos);
        public override int GetHashCode()
        {
            var h = new HashCode();
            foreach (var c in Combos) h.Add(c);
            return h.ToHashCode();
        }
    }

    public sealed record Open(string Target) : AgentAction;
    public sealed record Wait(int Milliseconds) : AgentAction;
    public sealed record Look(bool Screenshot) : AgentAction;
    public sealed record Say(string Text) : AgentAction;
    public sealed record Annotate(Annotation Annotation) : AgentAction;
    public sealed record ClearAnnotations() : AgentAction;
    public sealed record Confirm(string Question) : AgentAction;
    public sealed record Done() : AgentAction;

    public bool IsControl => this is Look or Done;

    public bool TouchesUI => this is Click or Move or Drag or Scroll or Type or Set or Key or Open;

    public string ShortDescription => this switch
    {
        Click c => FormatClick(c),
        Move m => $"Move to {m.Target.ShortDescription}",
        Drag d => $"Drag {d.From.ShortDescription} → {d.To.ShortDescription}",
        Scroll s => FormatScroll(s),
        Type t => $"Type “{t.Text.TruncatedForDisplay(40)}”",
        Set s => $"Set {s.Target.ShortDescription} to “{s.Text.TruncatedForDisplay(32)}”",
        Key k => "Press " + string.Join(" ", k.Combos.Select(c => c.DisplayName)),
        Open o => $"Open {o.Target.TruncatedForDisplay(48)}",
        Wait w => $"Wait {w.Milliseconds} ms",
        Look l => l.Screenshot ? "Take a screenshot" : "Look at the screen",
        Say s => s.Text.TruncatedForDisplay(60),
        Annotate a => $"Draw {a.Annotation.KindWireName}" + (a.Annotation.Label is { } lbl ? $" “{lbl.TruncatedForDisplay(30)}”" : ""),
        ClearAnnotations => "Clear drawings",
        Confirm c => $"Confirm: {c.Question.TruncatedForDisplay(60)}",
        Done => "Done",
        _ => ""
    };

    private static string FormatClick(Click c)
    {
        string verb = c.Count == 2 ? "Double-click" : c.Count >= 3 ? "Triple-click" : "Click";
        if (c.Button == MouseButton.Right) verb = "Right-click";
        string mods = c.EffectiveModifiers.Count == 0
            ? ""
            : " with " + new KeyCombo(c.EffectiveModifiers, "").DisplayName;
        return $"{verb} {c.Target.ShortDescription}{mods}";
    }

    private static string FormatScroll(Scroll s)
    {
        string dir = s.Dy > 0 ? "down" : s.Dy < 0 ? "up" : s.Dx > 0 ? "right" : "left";
        int amount = Math.Max(Math.Abs(s.Dx), Math.Abs(s.Dy));
        return $"Scroll {dir} {amount}" + (s.Target is not null ? $" at {s.Target.ShortDescription}" : "");
    }
}

public static class StringDisplayExtensions
{
    public static string TruncatedForDisplay(this string text, int max)
    {
        if (max <= 0) return "";
        string flat = text.Replace("\r\n", " ⏎ ", StringComparison.Ordinal)
                          .Replace("\n", " ⏎ ", StringComparison.Ordinal)
                          .Replace("\r", " ⏎ ", StringComparison.Ordinal);
        if (flat.Length > max)
        {
            return max == 1 ? "…" : string.Concat(flat.AsSpan(0, max - 1), "…");
        }
        return flat;
    }
}
