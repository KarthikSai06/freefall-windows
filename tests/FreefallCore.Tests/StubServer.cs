using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

/// <summary>A latch a stubbed response can wait on mid-stream.</summary>
public sealed class StubGate
{
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsOpen => _tcs.Task.IsCompleted;

    public void Open() => _tcs.TrySetResult();

    public Task WaitAsync(CancellationToken ct = default) => _tcs.Task.WaitAsync(ct);
}

public abstract record StubStep
{
    private StubStep() { }

    public sealed record Data(byte[] Bytes) : StubStep;
    public sealed record Wait(StubGate Gate) : StubStep;
    public sealed record Pause(TimeSpan Delay) : StubStep;
    public sealed record Fail(TransportErrorKind Kind) : StubStep;
}

public sealed class StubResponse
{
    /// <summary>Fail before any response (connection refused, timeout…).</summary>
    public TransportErrorKind? ConnectError { get; set; }
    public int Status { get; set; } = 200;
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Content-Type"] = "text/event-stream; charset=utf-8"
    };
    public List<StubStep> Steps { get; set; } = new();
    public string? RedirectTo { get; set; }

    public StubResponse() { }

    public StubResponse(
        int status = 200,
        Dictionary<string, string>? headers = null,
        IEnumerable<StubStep>? steps = null,
        TransportErrorKind? connectError = null,
        string? redirectTo = null)
    {
        Status = status;
        if (headers is not null)
            Headers = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        if (steps is not null)
            Steps = steps.ToList();
        ConnectError = connectError;
        RedirectTo = redirectTo;
    }

    public static StubResponse Redirect(int status = 307, string to = "") => new()
    {
        Status = status,
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Location"] = to
        },
        RedirectTo = to
    };

    public static StubResponse Sse(string body, int? chunkSize = null) => new()
    {
        Steps = Chunks(Encoding.UTF8.GetBytes(body), chunkSize)
            .Select<byte[], StubStep>(c => new StubStep.Data(c))
            .ToList()
    };

    /// <summary>Sends <paramref name="first"/>, waits for <paramref name="gate"/>, then sends <paramref name="rest"/>.</summary>
    public static StubResponse Sse(string first, StubGate gate, string rest) => new()
    {
        Steps = new List<StubStep>
        {
            new StubStep.Data(Encoding.UTF8.GetBytes(first)),
            new StubStep.Wait(gate),
            new StubStep.Data(Encoding.UTF8.GetBytes(rest))
        }
    };

    public static StubResponse Ndjson(string body, int? chunkSize = null) => new()
    {
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/x-ndjson"
        },
        Steps = Chunks(Encoding.UTF8.GetBytes(body), chunkSize)
            .Select<byte[], StubStep>(c => new StubStep.Data(c))
            .ToList()
    };

    public static StubResponse Json(int status, string body) => new()
    {
        Status = status,
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json"
        },
        Steps = new List<StubStep>
        {
            new StubStep.Data(Encoding.UTF8.GetBytes(body))
        }
    };

    public static StubResponse Failure(TransportErrorKind code) => new()
    {
        ConnectError = code
    };

    public static List<byte[]> Chunks(byte[] data, int? size)
    {
        if (size is not int s || s <= 0)
            return new List<byte[]> { data };

        var result = new List<byte[]>((data.Length + s - 1) / s);
        for (int offset = 0; offset < data.Length; offset += s)
        {
            int len = Math.Min(s, data.Length - offset);
            var slice = new byte[len];
            Buffer.BlockCopy(data, offset, slice, 0, len);
            result.Add(slice);
        }
        return result;
    }

    internal static Exception CreateTransportException(TransportErrorKind kind) => kind switch
    {
        TransportErrorKind.CannotConnectToHost =>
            new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused", new SocketException((int)SocketError.ConnectionRefused)),
        TransportErrorKind.TimedOut =>
            new TimeoutException("The request timed out."),
        TransportErrorKind.NotConnectedToInternet =>
            new HttpRequestException("Network is unreachable", new SocketException((int)SocketError.NetworkUnreachable)),
        TransportErrorKind.CannotFindHost =>
            new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known", new SocketException((int)SocketError.HostNotFound)),
        TransportErrorKind.NetworkConnectionLost =>
            new IOException("The connection was lost.", new SocketException((int)SocketError.ConnectionReset)),
        TransportErrorKind.SecureConnectionFailed =>
            new HttpRequestException(HttpRequestError.SecureConnectionError, "Secure connection failed", new AuthenticationException("TLS error")),
        TransportErrorKind.BadUrl =>
            new UriFormatException("Bad URL"),
        TransportErrorKind.Cancelled =>
            new HTTPModelFailure.Transport(TransportErrorKind.Cancelled),
        TransportErrorKind.InsecureConnectionRequired =>
            new HTTPModelFailure.Transport(TransportErrorKind.InsecureConnectionRequired),
        _ => new HttpRequestException("Transport error")
    };
}

public sealed class RecordedRequest
{
    public string Method { get; }
    public Uri Url { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public byte[] Body { get; }
    public JsonElement Json { get; }

    public RecordedRequest(HttpRequestMessage request, byte[] body)
    {
        Method = request.Method.Method;
        Url = request.RequestUri ?? throw new InvalidOperationException("Request URI is null.");
        Body = body;

        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers)
            hdrs[h.Key] = string.Join(", ", h.Value);
        if (request.Content is not null)
        {
            foreach (var h in request.Content.Headers)
                hdrs[h.Key] = string.Join(", ", h.Value);
        }
        Headers = hdrs;

        if (body.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    Json = doc.RootElement.Clone();
            }
            catch
            {
                Json = default;
            }
        }
    }

    public string Path => Url.AbsolutePath;
    public string BodyText => Encoding.UTF8.GetString(Body);

    public string? Header(string name) =>
        Headers.TryGetValue(name, out string? value) ? value : null;

    public List<JsonElement> Messages
    {
        get
        {
            var list = new List<JsonElement>();
            if (Json.ValueKind == JsonValueKind.Object &&
                Json.TryGetProperty("messages", out var msgs) &&
                msgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in msgs.EnumerateArray())
                    list.Add(m);
            }
            return list;
        }
    }

    public bool HasJsonProp(string name) =>
        Json.ValueKind == JsonValueKind.Object && Json.TryGetProperty(name, out _);

    public string? JsonString(string name) =>
        Json.ValueKind == JsonValueKind.Object &&
        Json.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public int? JsonInt(string name) =>
        Json.ValueKind == JsonValueKind.Object &&
        Json.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt32(out int val)
            ? val
            : null;

    public bool? JsonBool(string name) =>
        Json.ValueKind == JsonValueKind.Object &&
        Json.TryGetProperty(name, out var prop) &&
        prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    public JsonElement? JsonObject(string name) =>
        Json.ValueKind == JsonValueKind.Object &&
        Json.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Object
            ? prop
            : null;

    public JsonElement? JsonArray(string name) =>
        Json.ValueKind == JsonValueKind.Object &&
        Json.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Array
            ? prop
            : null;
}

/// <summary>
/// In-process <see cref="HttpMessageHandler"/> stub server. Chat requests (<c>/v1/messages</c>, <c>/api/chat</c>,
/// <c>/chat/completions</c>) receive queued responses in order; <c>HEAD</c>, <c>/api/generate</c>, and
/// <c>/api/tags</c> have defaults; other <c>GET</c>s answer what <see cref="SetGet"/> registered for their path.
/// </summary>
public sealed class StubServer : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly List<RecordedRequest> _recorded = new();
    private readonly List<StubResponse> _chatQueue = new();
    private string _tags = """{"models":[]}""";
    private readonly Dictionary<string, StubResponse> _getResponses = new(StringComparer.Ordinal);
    private StubResponse? _everything;

    public void EnqueueChat(params StubResponse[] responses)
    {
        lock (_lock)
            _chatQueue.AddRange(responses);
    }

    public void AnswerEverything(StubResponse response)
    {
        lock (_lock)
            _everything = response;
    }

    /// <summary>Sets the response for <c>GET &lt;path&gt;</c> (e.g. <c>/v1/models</c>).</summary>
    public void SetGet(string path, StubResponse response)
    {
        lock (_lock)
            _getResponses[path] = response;
    }

    public void SetTags(string json)
    {
        lock (_lock)
            _tags = json;
    }

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_lock)
                return _recorded.ToArray();
        }
    }

    public IReadOnlyList<RecordedRequest> ChatRequests =>
        Requests.Where(r => r.Method == "POST" && IsChatPath(r.Path)).ToArray();

    public static bool IsChatPath(string path) =>
        path.EndsWith("/v1/messages", StringComparison.Ordinal) ||
        path.EndsWith("/api/chat", StringComparison.Ordinal) ||
        path.EndsWith("/chat/completions", StringComparison.Ordinal);

    private StubResponse Record(RecordedRequest request)
    {
        lock (_lock)
        {
            _recorded.Add(request);
            if (_everything is not null)
                return _everything;
            if (request.Method == "HEAD")
                return new StubResponse(status: 405, headers: new Dictionary<string, string>());
            if (request.Path.EndsWith("/api/generate", StringComparison.Ordinal))
                return StubResponse.Json(200, """{"model":"m","response":"","done":true,"done_reason":"load"}""");
            if (request.Method == "GET" && _getResponses.TryGetValue(request.Path, out var response))
                return response;
            if (request.Path.EndsWith("/api/tags", StringComparison.Ordinal))
                return StubResponse.Json(200, _tags);
            if (request.Method == "POST" && IsChatPath(request.Path))
            {
                if (_chatQueue.Count > 0)
                {
                    var next = _chatQueue[0];
                    _chatQueue.RemoveAt(0);
                    return next;
                }
                if (request.Path.EndsWith("/api/chat", StringComparison.Ordinal))
                    return StubResponse.Ndjson(NDJSON.Reply(new[] { "done" }));
                if (request.Path.EndsWith("/chat/completions", StringComparison.Ordinal))
                    return StubResponse.Sse(OAI.Reply(new[] { "done" }));
                return StubResponse.Sse(SSE.Reply(new[] { "done" }));
            }
            return StubResponse.Json(404, """{"error":"not found"}""");
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        byte[] body = request.Content is null
            ? Array.Empty<byte>()
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

        var stub = Record(new RecordedRequest(request, body));

        if (stub.ConnectError is { } err)
            throw StubResponse.CreateTransportException(err);

        var content = new StubHttpContent(stub.Steps);
        var response = new HttpResponseMessage((HttpStatusCode)stub.Status)
        {
            RequestMessage = request,
            Content = content
        };

        foreach (var kv in stub.Headers)
        {
            if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                content.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
            else if (!response.Headers.TryAddWithoutValidation(kv.Key, kv.Value))
            {
                content.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        return response;
    }

    private sealed class StubHttpContent : HttpContent
    {
        private readonly IReadOnlyList<StubStep> _steps;

        public StubHttpContent(IReadOnlyList<StubStep> steps) => _steps = steps;

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new StubStream(_steps));

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None).ConfigureAwait(false);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var src = new StubStream(_steps);
            await src.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StubStream : Stream
    {
        private readonly IReadOnlyList<StubStep> _steps;
        private int _stepIndex;
        private byte[] _currentChunk = Array.Empty<byte>();
        private int _chunkOffset;

        public StubStream(IReadOnlyList<StubStep> steps) => _steps = steps;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
                return 0;

            if (_chunkOffset < _currentChunk.Length)
            {
                int n = Math.Min(buffer.Length, _currentChunk.Length - _chunkOffset);
                _currentChunk.AsSpan(_chunkOffset, n).CopyTo(buffer.Span);
                _chunkOffset += n;
                return n;
            }

            while (_stepIndex < _steps.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var step = _steps[_stepIndex++];
                switch (step)
                {
                    case StubStep.Data data:
                        if (data.Bytes.Length == 0) continue;
                        _currentChunk = data.Bytes;
                        _chunkOffset = 0;
                        int n = Math.Min(buffer.Length, _currentChunk.Length);
                        _currentChunk.AsSpan(0, n).CopyTo(buffer.Span);
                        _chunkOffset = n;
                        return n;

                    case StubStep.Wait wait:
                        await wait.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case StubStep.Pause pause:
                        await Task.Delay(pause.Delay, cancellationToken).ConfigureAwait(false);
                        break;

                    case StubStep.Fail fail:
                        throw StubResponse.CreateTransportException(fail.Kind);
                }
            }

            return 0;
        }
    }
}

// MARK: - Stream builders

public static class SSE
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Json(object? value) => JsonSerializer.Serialize(value, JsonOptions);

    public static string Event(string name, IDictionary<string, object?> obj) =>
        $"event: {name}\ndata: {Json(obj)}\n\n";

    public static string Start(int input = 120, int cacheRead = 0) =>
        Event("message_start", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "message_start",
            ["message"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = "msg_1",
                ["type"] = "message",
                ["role"] = "assistant",
                ["content"] = Array.Empty<object>(),
                ["model"] = "DeepSeek-Flash",
                ["usage"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["input_tokens"] = input,
                    ["cache_read_input_tokens"] = cacheRead,
                    ["output_tokens"] = 1
                }
            }
        });

    public static string TextBlockStart(int index = 0) =>
        Event("content_block_start", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "content_block_start",
            ["index"] = index,
            ["content_block"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "text",
                ["text"] = ""
            }
        });

    public static string Text(string text, int index = 0) =>
        Event("content_block_delta", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "content_block_delta",
            ["index"] = index,
            ["delta"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "text_delta",
                ["text"] = text
            }
        });

    public static string BlockStop(int index = 0) =>
        Event("content_block_stop", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "content_block_stop",
            ["index"] = index
        });

    /// <summary>A complete thinking block at <paramref name="index"/>.</summary>
    public static string Thinking(string text, int index = 0) =>
        Event("content_block_start", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "content_block_start",
            ["index"] = index,
            ["content_block"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "thinking",
                ["thinking"] = ""
            }
        })
        + Event("content_block_delta", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "content_block_delta",
            ["index"] = index,
            ["delta"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "thinking_delta",
                ["thinking"] = text
            }
        })
        + Event("content_block_delta", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "content_block_delta",
            ["index"] = index,
            ["delta"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "signature_delta",
                ["signature"] = "c2ln"
            }
        })
        + BlockStop(index);

    public const string Ping = "event: ping\ndata: {\"type\": \"ping\"}\n\n";

    public static string End(int output = 9, string stopReason = "end_turn") =>
        Event("message_delta", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "message_delta",
            ["delta"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["stop_reason"] = stopReason,
                ["stop_sequence"] = null
            },
            ["usage"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["output_tokens"] = output
            }
        })
        + Event("message_stop", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "message_stop"
        });

    public static string Error(string type, string message) =>
        Event("error", new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "error",
            ["error"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = type,
                ["message"] = message
            }
        });

    public static string Reply(
        IEnumerable<string> texts,
        IEnumerable<string>? thinking = null,
        int input = 120,
        int output = 9,
        int cacheRead = 0)
    {
        var sb = new StringBuilder();
        sb.Append(Start(input, cacheRead));
        sb.Append(Ping);
        int index = 0;
        if (thinking is not null)
        {
            foreach (string t in thinking)
            {
                sb.Append(Thinking(t, index));
                index++;
            }
        }
        sb.Append(TextBlockStart(index));
        foreach (string t in texts)
            sb.Append(Text(t, index));
        sb.Append(BlockStop(index));
        sb.Append(End(output));
        return sb.ToString();
    }
}

public static class NDJSON
{
    public static string Chunk(string text, string? thinking = null)
    {
        var message = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = "assistant",
            ["content"] = text
        };
        if (thinking is not null)
            message["thinking"] = thinking;

        return SSE.Json(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = "qwen3.6:27b-q4_K_M",
            ["created_at"] = "2026-12-15T12:00:00Z",
            ["message"] = message,
            ["done"] = false
        }) + "\n";
    }

    public static string Done(int prompt = 200, int eval = 12, string reason = "stop") =>
        SSE.Json(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = "qwen3.6:27b-q4_K_M",
            ["message"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["role"] = "assistant",
                ["content"] = ""
            },
            ["done"] = true,
            ["done_reason"] = reason,
            ["prompt_eval_count"] = prompt,
            ["eval_count"] = eval,
            ["total_duration"] = 123_456_789
        }) + "\n";

    public static string Reply(IEnumerable<string> texts) =>
        string.Concat(texts.Select(t => Chunk(t))) + Done();
}

/// <summary>OpenAI Chat Completions SSE chunks.</summary>
public static class OAI
{
    public static string Chunk(IDictionary<string, object?> delta, string? finish = null)
    {
        var obj = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = "chatcmpl-1",
            ["object"] = "chat.completion.chunk",
            ["created"] = 1,
            ["model"] = "gpt-5.4-mini",
            ["choices"] = new[]
            {
                new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["index"] = 0,
                    ["delta"] = delta,
                    ["finish_reason"] = finish
                }
            }
        };
        return $"data: {SSE.Json(obj)}\n\n";
    }

    public static readonly string Role = Chunk(new SortedDictionary<string, object?>(StringComparer.Ordinal)
    {
        ["role"] = "assistant",
        ["content"] = ""
    });

    public static string Text(string text) => Chunk(new SortedDictionary<string, object?>(StringComparer.Ordinal)
    {
        ["content"] = text
    });

    /// <summary>DeepSeek-style <c>reasoning_content</c> and OpenRouter-style <c>reasoning</c> deltas.</summary>
    public static string Reasoning(string text) =>
        Chunk(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["reasoning_content"] = text,
            ["content"] = null
        }) + Chunk(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["reasoning"] = text
        });

    public static string Finish(string reason = "stop") =>
        Chunk(new SortedDictionary<string, object?>(StringComparer.Ordinal), finish: reason);

    public static string Usage(int prompt = 100, int completion = 7, int? cached = null)
    {
        var usage = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["prompt_tokens"] = prompt,
            ["completion_tokens"] = completion,
            ["total_tokens"] = prompt + completion
        };
        if (cached.HasValue)
        {
            usage["prompt_tokens_details"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cached_tokens"] = cached.Value
            };
        }
        return $"data: {SSE.Json(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = "chatcmpl-1",
            ["object"] = "chat.completion.chunk",
            ["choices"] = Array.Empty<object>(),
            ["usage"] = usage
        })}\n\n";
    }

    public const string Done = "data: [DONE]\n\n";

    public static string Error(IDictionary<string, object?> error) =>
        $"data: {SSE.Json(new SortedDictionary<string, object?>(StringComparer.Ordinal) { ["error"] = error })}\n\n";

    public static string Reply(IEnumerable<string> texts, int prompt = 100, int completion = 7, int? cached = null) =>
        Role + string.Concat(texts.Select(Text)) + Finish() + Usage(prompt, completion, cached) + Done;
}

/// <summary>Deterministic RNG for chunk-boundary fuzzing.</summary>
public struct SplitMix64
{
    public ulong State;

    public SplitMix64(ulong state) => State = state;

    public ulong Next()
    {
        State = unchecked(State + 0x9E37_79B9_7F4A_7C15UL);
        ulong z = State;
        z = unchecked((z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL);
        return z ^ (z >> 31);
    }

    public int NextInt(int minInclusive, int maxInclusive)
    {
        ulong span = (ulong)(maxInclusive - minInclusive + 1);
        return minInclusive + (int)(Next() % span);
    }
}

internal static class TestAsyncWait
{
    public static async Task WaitUntilAsync(
        Func<bool> condition,
        string message = "condition",
        int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                AssertEx.Fail($"Timed out waiting for {message}");
            await Task.Delay(2);
        }
    }

    public static Task SettleAsync(int milliseconds = 30) => Task.Delay(milliseconds);
}
