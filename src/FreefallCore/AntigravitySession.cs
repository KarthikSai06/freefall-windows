using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FreefallCore;

/// <summary>One agy process per conversation. Send the next screen only after the previous result.</summary>
public sealed class AntigravitySession(Func<CliLaunchConfig?> configProvider)
    : AccountCliSession(configProvider, "Antigravity", AntigravityCLI.StatusAsync)
{
    private protected override async Task<TurnResult> InvokeAsync(Conversation session, Turn turn, string prompt, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var start = Stopwatch.GetTimestamp();
        try
        {
            var connection = (Connection)(session.Connection ??= new Connection(session.Config));
            // A pending Windows pipe read can outlive cancellation until the child closes its handle.
            using var cancel = timeout.Token.Register(connection.Stop);
            var result = await connection.SendAsync(prompt, turn.Image, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return result with { DurationMs = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds };
        }
        catch (Exception) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Failed("Antigravity timed out after 120 seconds. Check your connection or try a lower effort model.");
        }
    }

    private static TurnResult Failed(string message) => new() { IsError = true, Text = message };

    private sealed class Connection : IDisposable
    {
        private readonly Process _process;
        private readonly Win32JobObject? _job;
        private readonly Task<string?> _diagnostic;
        private readonly CliLaunchConfig _config;
        private int _nextId;
        private string? _sessionId;
        private bool _acceptsImages;

        public Connection(CliLaunchConfig config)
        {
            // Only Freefall should execute actions. Keep permission overrides scoped to this process.
            const string settings = """{"toolPermission":"request-review","permissions":{"deny":["read_file(*)","write_file(*)","command(*)","mcp(*)","read_url(*)","execute_url(*)","download_url(*)"]}}""";
            _config = config;
            // --settings is a global flag. ACP receives no filesystem, terminal or MCP capabilities.
            string[] args = ["--settings", settings, "acp", "--stdio", "--sandbox", "--include-default-customizations=false"];
            var psi = ClaudeProcessLaunch.BuildStartInfo(config.ExecutablePath, args,
                AntigravityCLI.LoginEnvironment(config.Environment), config.WorkingDirectory);
            psi.StandardInputEncoding = new UTF8Encoding(false);
            _process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start agy.");
            _job = Win32JobObject.TryCreateAndAssign(_process);
            _diagnostic = ReadDiagnosticAsync(_process.StandardError);
        }

        // Drain stderr continuously. Keep only the structured error summary, never the full diagnostic log.
        private static async Task<string?> ReadDiagnosticAsync(StreamReader error)
        {
            string? summary = null;
            try
            {
                while (await error.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (!line.StartsWith("AGY_ERROR: ", StringComparison.Ordinal)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line[11..]);
                        summary = Text(doc.RootElement, "short_error")?.TruncatedForDisplay(400);
                    }
                    catch (JsonException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            return summary;
        }

        private async Task InitializeAsync(CancellationToken ct)
        {
            var init = await RequestAsync("initialize", new
            {
                protocolVersion = 1, clientCapabilities = new { },
                clientInfo = new { name = "Freefall", version = typeof(AntigravitySession).Assembly.GetName().Version?.ToString() }
            }, null, ct).ConfigureAwait(false);
            if (!init.TryGetProperty("protocolVersion", out var protocol) || protocol.GetInt32() != 1)
                throw new InvalidOperationException("Unsupported Antigravity protocol. Update agy and try again.");
            _acceptsImages = init.TryGetProperty("agentCapabilities", out var agent)
                && agent.TryGetProperty("promptCapabilities", out var prompts)
                && prompts.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.True;

            var session = await RequestAsync("session/new", new
            {
                cwd = Path.GetFullPath(_config.WorkingDirectory), mcpServers = Array.Empty<object>()
            }, null, ct).ConfigureAwait(false);
            _sessionId = Text(session, "sessionId");
            if (string.IsNullOrWhiteSpace(_sessionId))
                throw new InvalidOperationException("Antigravity did not open a session. Check agy login.");
            if (session.TryGetProperty("modes", out var modes) && Text(modes, "currentModeId") != "default")
                await RequestAsync("session/set_mode", new { sessionId = _sessionId, modeId = "default" }, null, ct)
                    .ConfigureAwait(false);
            if (_config.Model.Length > 0)
                await RequestAsync("session/set_model", new { sessionId = _sessionId, modelId = _config.Model }, null, ct)
                    .ConfigureAwait(false);
        }

        public async Task<TurnResult> SendAsync(string prompt, byte[]? jpeg, CancellationToken ct)
        {
            if (_sessionId is null) await InitializeAsync(ct).ConfigureAwait(false);
            var parts = new List<object> { new { type = "text", text = prompt } };
            if (jpeg is { Length: > 0 })
            {
                if (!_acceptsImages)
                    return Failed("This agy version does not accept images. Update agy or choose Screenshots → Never.");
                // System.Text.Json encodes the bytes as base64 inside the stdin message.
                parts.Add(new { type = "image", mimeType = "image/jpeg", data = jpeg });
            }
            var answer = new StringBuilder();
            var result = await RequestAsync("session/prompt", new { sessionId = _sessionId, prompt = parts }, answer, ct)
                .ConfigureAwait(false);
            return Decode(result, answer.ToString(), _sessionId!);
        }

        private async Task WriteAsync(object packet, CancellationToken ct)
        {
            var line = JsonSerializer.Serialize(packet);
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }

        // AccountCliSession serializes requests. Only the matching response can complete this turn.
        private async Task<JsonElement> RequestAsync(string method, object parameters, StringBuilder? answer, CancellationToken ct)
        {
            int id = ++_nextId;
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct).ConfigureAwait(false);
            while (await _process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var ev = doc.RootElement;
                if (Text(ev, "jsonrpc") != "2.0") continue;
                if (Text(ev, "method") is { } incoming)
                {
                    if (ev.TryGetProperty("id", out var requestId))
                    {
                        if (incoming == "session/request_permission")
                        {
                            await WriteAsync(new { jsonrpc = "2.0", id = requestId,
                                result = new { outcome = new { outcome = "cancelled" } } }, ct).ConfigureAwait(false);
                            throw new InvalidOperationException("Antigravity requested a tool. Freefall stopped this turn.");
                        }
                        await WriteAsync(new { jsonrpc = "2.0", id = requestId,
                            error = new { code = -32601, message = "Unsupported client request" } }, ct).ConfigureAwait(false);
                    }
                    else if (answer is not null && incoming == "session/update" &&
                        ev.TryGetProperty("params", out var data) && Text(data, "sessionId") == _sessionId &&
                        data.TryGetProperty("update", out var update))
                    {
                        switch (Text(update, "sessionUpdate"))
                        {
                            case "agent_message_chunk" when update.TryGetProperty("content", out var part)
                                && Text(part, "type") == "text":
                                answer.Append(Text(part, "text"));
                                break;
                            case "tool_call" or "tool_call_update":
                                throw new InvalidOperationException("Antigravity attempted a tool call. Freefall stopped this turn.");
                        }
                    }
                    continue;
                }
                if (!ev.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number ||
                    !responseId.TryGetInt32(out int value) || value != id) continue;
                if (ev.TryGetProperty("error", out var error))
                    throw new InvalidOperationException(Text(error, "message")?.TruncatedForDisplay(400)
                        ?? "Antigravity reported an error. Check agy login and the selected model.");
                return ev.GetProperty("result").Clone();
            }
            throw new InvalidOperationException(await _diagnostic.WaitAsync(ct).ConfigureAwait(false)
                ?? "Antigravity stopped early. Check agy login and update agy for ACP support.");
        }

        public void Stop()
        {
            _job?.Dispose();
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        public void Dispose()
        {
            Stop();
            // Job closure and Kill are asynchronous. Wait for Windows to release the working directory.
            try { _process.WaitForExit(500); }
            finally { _process.Dispose(); }
        }
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static TurnResult Decode(JsonElement result, string response, string sessionId)
    {
        if (Text(result, "stopReason") != "end_turn" || string.IsNullOrWhiteSpace(response))
            return Failed("Antigravity did not return a complete answer. Check agy login and the selected model.");

        result.TryGetProperty("usage", out var usage);
        int? Tokens(string key) => usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(key, out var n) &&
            n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int val) ? val : null;
        return new TurnResult { Text = response, SessionId = sessionId, Subtype = "success",
            InputTokens = Tokens("inputTokens"), OutputTokens = Tokens("outputTokens"), CacheReadTokens = Tokens("cachedReadTokens") };
    }
}
