using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace FreefallCore;

/// <summary>
/// Splits a raw UTF-8 byte stream into lines on <c>0x0A</c>, stripping trailing <c>0x0D</c>
/// and dropping empty lines. Each byte is scanned once so multi-megabyte lines arriving in
/// small chunks run in linear time, and multi-byte UTF-8 sequences split across chunks are
/// decoded intact once the full line arrives.
/// </summary>
public sealed class ClaudeLineSplitter
{
    private const int InitialCapacity = 4096;
    private const int ShrinkThresholdBytes = 1024 * 1024;

    private byte[] _buffer = Array.Empty<byte>();
    private int _length;
    private int _scanned;

    public IReadOnlyList<string> Append(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
            return Array.Empty<string>();

        EnsureCapacity(_length + chunk.Length);
        chunk.CopyTo(_buffer.AsSpan(_length));
        _length += chunk.Length;

        List<string>? lines = null;
        int lineStart = 0;
        int searchFrom = _scanned;
        ReadOnlySpan<byte> span = _buffer.AsSpan(0, _length);

        while (searchFrom < _length)
        {
            int rel = span.Slice(searchFrom).IndexOf((byte)0x0A);
            if (rel < 0)
                break;

            int newline = searchFrom + rel;
            string? line = DecodeLine(span.Slice(lineStart, newline - lineStart));
            if (line is not null)
            {
                lines ??= new List<string>();
                lines.Add(line);
            }

            lineStart = newline + 1;
            searchFrom = lineStart;
        }

        if (lineStart > 0)
        {
            int remaining = _length - lineStart;
            if (remaining > 0)
                Buffer.BlockCopy(_buffer, lineStart, _buffer, 0, remaining);
            _length = remaining;
        }

        _scanned = _length;
        ShrinkIfIdleAndOversized();
        return (IReadOnlyList<string>?)lines ?? Array.Empty<string>();
    }

    /// <summary>Returns the unterminated trailing line at EOF, if non-empty, and resets the splitter.</summary>
    public string? Finish()
    {
        string? line = DecodeLine(_buffer.AsSpan(0, _length));
        _length = 0;
        _scanned = 0;
        ShrinkIfIdleAndOversized();
        return line;
    }

    private void EnsureCapacity(int needed)
    {
        if (_buffer.Length >= needed)
            return;

        int next = _buffer.Length == 0 ? InitialCapacity : _buffer.Length * 2;
        while (next < needed)
            next *= 2;
        Array.Resize(ref _buffer, next);
    }

    private void ShrinkIfIdleAndOversized()
    {
        if (_length == 0 && _buffer.Length > ShrinkThresholdBytes)
            _buffer = new byte[InitialCapacity];
    }

    private static string? DecodeLine(ReadOnlySpan<byte> slice)
    {
        if (!slice.IsEmpty && slice[^1] == 0x0D)
            slice = slice[..^1];
        if (slice.IsEmpty)
            return null;
        return Encoding.UTF8.GetString(slice);
    }
}

/// <summary>
/// Thread-safe ring buffer retaining the last <c>capacity</c> (default 40) non-empty lines
/// written to stderr, bounding any single line at 4000 characters.
/// </summary>
public sealed class ClaudeStderrTail
{
    public const int DefaultCapacity = 40;
    public const int MaxLineLength = 4000;

    private readonly int _capacity;
    private readonly Lock _lock = new();
    private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();
    private readonly List<string> _lines = new();
    private string _partial = "";

    public ClaudeStderrTail(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;

        string text;
        lock (_lock)
        {
            int maxChars = _utf8Decoder.GetCharCount(bytes, flush: false);
            if (maxChars == 0)
                return;
            char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
            try
            {
                int written = _utf8Decoder.GetChars(bytes, rented, flush: false);
                text = new string(rented, 0, written);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
            AppendLocked(text);
        }
    }

    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        lock (_lock)
        {
            AppendLocked(text);
        }
    }

    public string? Text
    {
        get
        {
            lock (_lock)
            {
                var all = new List<string>(_lines.Count + 1);
                all.AddRange(_lines);
                if (!string.IsNullOrWhiteSpace(_partial))
                    all.Add(CapLine(_partial));
                if (all.Count == 0)
                    return null;
                int skip = Math.Max(0, all.Count - _capacity);
                return string.Join('\n', all.GetRange(skip, all.Count - skip));
            }
        }
    }

    private void AppendLocked(string text)
    {
        string combined = _partial + text;
        string[] pieces = combined.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
        _partial = pieces.Length == 0 ? "" : pieces[^1];

        for (int i = 0; i < pieces.Length - 1; i++)
        {
            string piece = pieces[i];
            if (!string.IsNullOrWhiteSpace(piece))
                _lines.Add(CapLine(piece));
        }

        if (_lines.Count > _capacity)
            _lines.RemoveRange(0, _lines.Count - _capacity);

        if (_partial.Length > MaxLineLength)
            _partial = _partial[^MaxLineLength..];
    }

    private static string CapLine(string line) =>
        line.Length <= MaxLineLength ? line : line[^MaxLineLength..];
}

public static class ClaudeStreamDecoder
{
    /// <summary>Decodes one stdout JSON line. Returns <c>null</c> for blank or non-JSON lines.</summary>
    public static ClaudeEvent? DecodeLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        string trimmed = line.Trim();
        if (trimmed.Length == 0)
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string? type = GetString(root, "type");
            if (type is null)
                return null;

            return type switch
            {
                "system" => DecodeSystem(root),
                "stream_event" => DecodeStreamEvent(root),
                "assistant" => DecodeAssistant(root),
                "result" => DecodeResult(root),
                "control_response" => DecodeControlResponse(root),
                "control_request" => DecodeControlRequest(root),
                _ => new ClaudeEvent.Other(type),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Alias for <see cref="DecodeLine"/>.</summary>
    public static ClaudeEvent? Decode(string? line) => DecodeLine(line);

    private static ClaudeEvent DecodeSystem(JsonElement root)
    {
        string? subtype = GetString(root, "subtype");
        if (subtype == "init")
        {
            return new ClaudeEvent.Initialized(
                GetString(root, "session_id") ?? "",
                GetString(root, "model") ?? "");
        }
        return new ClaudeEvent.Other("system/" + (subtype ?? ""));
    }

    private static ClaudeEvent DecodeStreamEvent(JsonElement root)
    {
        if (!TryGetObject(root, "event", out JsonElement ev) || GetString(ev, "type") is not { } et)
            return new ClaudeEvent.Other("stream_event");

        switch (et)
        {
            case "message_start":
                return new ClaudeEvent.MessageStart();

            case "content_block_start":
            {
                string blockType = TryGetObject(ev, "content_block", out JsonElement block)
                    ? GetString(block, "type") ?? "unknown"
                    : "unknown";
                return new ClaudeEvent.BlockStart(blockType);
            }

            case "content_block_delta":
            {
                if (TryGetObject(ev, "delta", out JsonElement delta) &&
                    GetString(delta, "type") == "text_delta" &&
                    GetString(delta, "text") is { } text)
                {
                    return new ClaudeEvent.TextDelta(text);
                }
                return new ClaudeEvent.Other("stream_event/content_block_delta");
            }

            case "message_stop":
                return new ClaudeEvent.MessageStop();

            default:
                return new ClaudeEvent.Other("stream_event/" + et);
        }
    }

    private static ClaudeEvent DecodeAssistant(JsonElement root)
    {
        if (!TryGetObject(root, "message", out JsonElement message))
            return new ClaudeEvent.Other("assistant");

        var sb = new StringBuilder();
        if (message.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    GetString(block, "type") == "text" &&
                    GetString(block, "text") is { } blockText)
                {
                    sb.Append(blockText);
                }
            }
        }

        bool synthetic = GetString(message, "model") == "<synthetic>";
        return new ClaudeEvent.Assistant(sb.ToString(), synthetic);
    }

    private static ClaudeEvent DecodeResult(JsonElement root)
    {
        bool hasUsage = TryGetObject(root, "usage", out JsonElement usage);
        string subtype = GetString(root, "subtype") ?? "";

        string? text = GetString(root, "result");
        if (text is null &&
            root.TryGetProperty("errors", out JsonElement errors) &&
            errors.ValueKind == JsonValueKind.Array)
        {
            var errList = new List<string>();
            foreach (JsonElement item in errors.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    errList.Add(s);
            }
            if (errList.Count > 0)
                text = string.Join("; ", errList);
        }

        bool isError = GetBool(root, "is_error") ?? subtype.StartsWith("error", StringComparison.Ordinal);

        return new ClaudeEvent.Result(new TurnResult
        {
            IsError = isError,
            Subtype = subtype,
            Text = text,
            DurationMs = GetInt(root, "duration_ms"),
            ApiDurationMs = GetInt(root, "duration_api_ms"),
            CostUSD = GetDouble(root, "total_cost_usd"),
            InputTokens = hasUsage ? GetInt(usage, "input_tokens") : null,
            OutputTokens = hasUsage ? GetInt(usage, "output_tokens") : null,
            CacheReadTokens = hasUsage ? GetInt(usage, "cache_read_input_tokens") : null,
            CacheCreationTokens = hasUsage ? GetInt(usage, "cache_creation_input_tokens") : null,
            TerminalReason = GetString(root, "terminal_reason"),
            SessionId = GetString(root, "session_id"),
        });
    }

    private static ClaudeEvent DecodeControlResponse(JsonElement root)
    {
        if (!TryGetObject(root, "response", out JsonElement response))
            return new ClaudeEvent.ControlResponse(null, false, null);

        bool ok = GetString(response, "subtype") == "success";
        return new ClaudeEvent.ControlResponse(
            GetString(response, "request_id"),
            ok,
            GetString(response, "error"));
    }

    private static ClaudeEvent DecodeControlRequest(JsonElement root)
    {
        string requestId = GetString(root, "request_id") ?? "";
        string subtype = TryGetObject(root, "request", out JsonElement request)
            ? GetString(request, "subtype") ?? ""
            : "";
        return new ClaudeEvent.ControlRequest(requestId, subtype);
    }

    private static bool TryGetObject(JsonElement obj, string property, out JsonElement value)
    {
        if (obj.TryGetProperty(property, out value) && value.ValueKind == JsonValueKind.Object)
            return true;
        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string property)
    {
        if (obj.TryGetProperty(property, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    private static bool? GetBool(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement prop))
            return null;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static int? GetInt(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
            return null;
        if (prop.TryGetInt32(out int i))
            return i;
        if (prop.TryGetInt64(out long l))
            return checked((int)Math.Clamp(l, int.MinValue, int.MaxValue));
        if (prop.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
            return (int)Math.Clamp(d, int.MinValue, int.MaxValue);
        return null;
    }

    private static double? GetDouble(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
            return null;
        return prop.TryGetDouble(out double d) ? d : null;
    }
}

public static class ClaudeStreamEncoder
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Formats a user message NDJSON line for <c>--input-format stream-json</c>.
    /// The image block (if provided) precedes the text block.
    /// </summary>
    public static string UserMessage(string text, byte[]? imageJpeg = null, MessagePriority? priority = null)
    {
        var buffer = new ArrayBufferWriter<byte>(imageJpeg is not null ? imageJpeg.Length * 2 + 512 : 512);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "user");

            writer.WriteStartObject("message");
            writer.WriteString("role", "user");
            writer.WriteStartArray("content");

            if (imageJpeg is not null)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "image");
                writer.WriteStartObject("source");
                writer.WriteString("type", "base64");
                writer.WriteString("media_type", "image/jpeg");
                writer.WriteBase64String("data", imageJpeg);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", text);
            writer.WriteEndObject();

            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WriteNull("parent_tool_use_id");

            if (priority.HasValue)
            {
                writer.WriteString("priority", priority.Value switch
                {
                    MessagePriority.Now => "now",
                    MessagePriority.Next => "next",
                    MessagePriority.Later => "later",
                    _ => priority.Value.ToString().ToLowerInvariant(),
                });
            }

            writer.WriteEndObject();
        }

        return FinishJsonLine(buffer);
    }

    /// <summary>Formats an interrupt <c>control_request</c> NDJSON line.</summary>
    public static string Interrupt(string requestId)
    {
        var buffer = new ArrayBufferWriter<byte>(160);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "control_request");
            writer.WriteString("request_id", requestId);
            writer.WriteStartObject("request");
            writer.WriteString("subtype", "interrupt");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return FinishJsonLine(buffer);
    }

    /// <summary>Formats an error <c>control_response</c> NDJSON line to decline unsupported control requests.</summary>
    public static string ControlError(string requestId, string message)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "control_response");
            writer.WriteStartObject("response");
            writer.WriteString("subtype", "error");
            writer.WriteString("request_id", requestId);
            writer.WriteString("error", message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return FinishJsonLine(buffer);
    }

    private static string FinishJsonLine(ArrayBufferWriter<byte> buffer)
    {
        Span<byte> newline = buffer.GetSpan(1);
        newline[0] = (byte)'\n';
        buffer.Advance(1);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
