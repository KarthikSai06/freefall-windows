using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Freefall.Actuation;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using Freefall.UI;
using FreefallCore;

namespace Freefall.App;

/// <summary>
/// Standard Model Context Protocol (MCP 2024-11-05) JSON-RPC 2.0 server over stdin/stdout (`Freefall.exe --mcp`),
/// allowing Codex or any MCP client to observe the Windows screen, actuate UI elements/input,
/// draw overlay annotations, and inspect desktop status directly.
/// </summary>
public sealed class McpServer : IActionExecutorDelegate
{
    private readonly Dispatcher _dispatcher;
    private readonly PerceptionEngine _perception;
    private readonly ActionExecutor _executor;
    private readonly OverlayController _overlay;
    private readonly object _writeLock = new();
    private readonly List<string> _sayBuffer = new();
    private readonly List<string> _failBuffer = new();
    private readonly List<string> _confirmQuestions = new();
    private bool _autoConfirmApproved;

    public McpServer(
        Dispatcher dispatcher,
        PerceptionEngine perception,
        ActionExecutor executor,
        OverlayController overlay)
    {
        _dispatcher = dispatcher;
        _perception = perception;
        _executor = executor;
        _overlay = overlay;
        _executor.Delegate = this;
    }

    public Task RunAsync(CancellationToken ct = default) =>
        RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), ct);

    public async Task RunAsync(Stream stdin, Stream stdout, CancellationToken ct = default)
    {
        var reader = new Utf8FrameReader(stdin);

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            line = line.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(line)) continue;

            bool useContentLength = false;
            string payload = line;

            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                useContentLength = true;
                if (!int.TryParse(line["Content-Length:".Length..].Trim(), out int len) || len <= 0)
                    continue;

                while (true)
                {
                    string? hdr = await reader.ReadLineAsync(ct);
                    if (hdr is null || hdr.Length == 0) break;
                }

                byte[]? body = await reader.ReadExactBytesAsync(len, ct);
                if (body is null) break;
                payload = Encoding.UTF8.GetString(body).TrimStart('\uFEFF');
            }

            JsonNode? msg;
            try { msg = JsonNode.Parse(payload); }
            catch (JsonException)
            {
                WriteResponse(stdout, Error(null, -32700, "Parse error"), useContentLength);
                continue;
            }
            if (msg is not JsonObject req)
            {
                WriteResponse(stdout, Error(null, -32600, "Invalid request"), useContentLength);
                continue;
            }

            var idNode = req["id"]?.DeepClone();
            if (req["method"] is not JsonValue methodNode || !methodNode.TryGetValue<string>(out var method) ||
                string.IsNullOrWhiteSpace(method))
            {
                WriteResponse(stdout, Error(idNode, -32600, "Invalid method"), useContentLength);
                continue;
            }

            // Notifications (no id) require no JSON-RPC reply
            if (idNode is null)
                continue;

            JsonObject response = await HandleRequestAsync(idNode, method, req["params"] as JsonObject);
            WriteResponse(stdout, response, useContentLength);
        }
    }

    private sealed class Utf8FrameReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buf = new byte[65536];
        private int _pos;
        private int _len;

        public Utf8FrameReader(Stream stream) => _stream = stream;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, 0, _buf.Length, ct);
                    if (_len == 0)
                        return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
                }

                int nl = Array.IndexOf(_buf, (byte)'\n', _pos, _len - _pos);
                if (nl >= 0)
                {
                    int count = nl - _pos;
                    if (count > 0) ms.Write(_buf, _pos, count);
                    _pos = nl + 1;
                    byte[] raw = ms.ToArray();
                    int end = raw.Length > 0 && raw[^1] == (byte)'\r' ? raw.Length - 1 : raw.Length;
                    return Encoding.UTF8.GetString(raw, 0, end);
                }

                ms.Write(_buf, _pos, _len - _pos);
                _pos = _len;
            }
        }

        public async Task<byte[]?> ReadExactBytesAsync(int count, CancellationToken ct)
        {
            byte[] dst = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, 0, _buf.Length, ct);
                    if (_len == 0) break;
                }
                int take = Math.Min(count - offset, _len - _pos);
                Buffer.BlockCopy(_buf, _pos, dst, offset, take);
                _pos += take;
                offset += take;
            }
            return offset == count ? dst : null;
        }
    }

    private async Task<JsonObject> HandleRequestAsync(JsonNode id, string method, JsonObject? @params)
    {
        try
        {
            switch (method)
            {
                case "initialize":
                    return Ok(id, new JsonObject
                    {
                        ["protocolVersion"] = "2024-11-05",
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject { ["listChanged"] = false }
                        },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "freefall",
                            ["version"] = Program.Version
                        }
                    });

                case "ping":
                    return Ok(id, new JsonObject());

                case "tools/list":
                    return Ok(id, new JsonObject { ["tools"] = BuildToolsList() });

                case "tools/call":
                    return Ok(id, await CallToolAsync(@params));

                default:
                    return Error(id, -32601, $"Method not found: {method}");
            }
        }
        catch (Exception ex)
        {
            return Error(id, -32603, ex.Message);
        }
    }

    private async Task<JsonObject> CallToolAsync(JsonObject? @params)
    {
        string name = @params?["name"]?.GetValue<string>() ?? "";
        var args = @params?["arguments"] as JsonObject;

        switch (name)
        {
            case "freefall_observe":
            {
                bool? explicitShot = args?["include_screenshot"]?.GetValue<bool>();
                var obs = await InvokeOnDispatcherAsync(() => _perception.ObserveAsync(explicitShot ?? false));
                if (explicitShot is null && (obs.Truncated || obs.Elements.Count <= 6))
                {
                    obs = await InvokeOnDispatcherAsync(() => _perception.ObserveAsync(true));
                }
                return BuildObserveResult(obs);
            }

            case "freefall_act":
            {
                string commands = args?["commands"]?.GetValue<string>() ?? "";
                bool confirmed = args?["confirmed"]?.GetValue<bool>() ?? false;
                bool wantObserve = args?["observe"]?.GetValue<bool>() ?? false;
                bool? explicitShot = args?["include_screenshot"]?.GetValue<bool>();
                if (string.IsNullOrWhiteSpace(commands))
                    return ToolError("commands is required.");

                var output = await InvokeOnDispatcherAsync(async () =>
                {
                    _sayBuffer.Clear();
                    _failBuffer.Clear();
                    _confirmQuestions.Clear();
                    _autoConfirmApproved = confirmed;

                    var screen = _perception.LastObservation ?? await _perception.ObserveAsync(false);
                    var actions = new List<AgentAction>();
                    var parseProblems = new List<string>();
                    string? openedApp = null;
                    bool confirmNext = false;
                    bool observeAfter = wantObserve;
                    bool observeAfterBatch = false;
                    bool? observeShot = explicitShot;

                    foreach (string rawLine in commands.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                    {
                        if (observeAfterBatch) break;
                        var parsed = ActionParser.Parse(rawLine);
                        if (parsed is null) continue;
                        switch (parsed)
                        {
                            case ParseResult.Action a:
                                if (a.Value is AgentAction.Done)
                                {
                                    observeAfterBatch = true;
                                    _sayBuffer.Add("done");
                                    break;
                                }
                                if (a.Value is AgentAction.Look l)
                                {
                                    observeAfterBatch = true;
                                    observeAfter = true;
                                    if (l.Screenshot) observeShot = true;
                                    break;
                                }
                                if (a.Value.IsControl) break;
                                if (!confirmNext && RiskGate.Question(a.Value, screen, openedApp) is { } gateQ)
                                    actions.Add(new AgentAction.Confirm(gateQ));
                                if (a.Value is AgentAction.Confirm) confirmNext = true;
                                else if (a.Value is AgentAction.Open op) { openedApp = op.Target; confirmNext = false; }
                                else if (a.Value.TouchesUI) confirmNext = false;
                                actions.Add(a.Value);
                                break;
                            case ParseResult.Prose p:
                                actions.Add(new AgentAction.Say(p.Text));
                                break;
                            case ParseResult.Invalid inv:
                                parseProblems.Add($"'{inv.Line}': {inv.Reason}");
                                break;
                        }
                    }

                    if (parseProblems.Count == 0)
                    {
                        try
                        {
                            foreach (var act in actions) _executor.Enqueue(act);
                            await _executor.DrainAsync();
                        }
                        finally
                        {
                            _autoConfirmApproved = false;
                            _overlay.SetWorking(false);
                        }
                    }
                    var fb = _executor.TakeFeedback();

                    var lines = new List<string>();
                    if (_confirmQuestions.Count > 0 && !confirmed)
                    {
                        lines.Add($"Confirmation required before continuing: {_confirmQuestions[0]}");
                        lines.Add("Ask the user for approval, then re-run freefall_act with confirmed=true if approved.");
                    }
                    if (_sayBuffer.Count > 0) lines.Add("say: " + string.Join(" | ", _sayBuffer));
                    if (fb.Count > 0) lines.Add("feedback: " + string.Join("; ", fb));
                    if (_failBuffer.Count > 0) lines.Add("failed: " + string.Join("; ", _failBuffer));
                    if (parseProblems.Count > 0) lines.Add("parse errors: " + string.Join("; ", parseProblems));
                    if (lines.Count == 0) lines.Add($"Executed {actions.Count} action(s).");

                    ScreenObservation? finalObs = null;
                    if (observeAfter && !(_confirmQuestions.Count > 0 && !confirmed))
                    {
                        finalObs = await _perception.ObserveAsync(observeShot ?? false);
                        if (observeShot is null && (finalObs.Truncated || finalObs.Elements.Count <= 6))
                            finalObs = await _perception.ObserveAsync(true);
                    }

                    return (Text: string.Join("\n", lines), Blocked: _failBuffer.Count > 0 || parseProblems.Count > 0 || (_confirmQuestions.Count > 0 && !confirmed), Obs: finalObs);
                });

                var content = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = output.Text }
                };
                if (output.Obs is { } postObs)
                {
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = ObservationFormatter.Format(postObs) });
                    if (postObs.ScreenshotJpeg is { Length: > 0 } jpg)
                    {
                        content.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = Convert.ToBase64String(jpg),
                            ["mimeType"] = "image/jpeg"
                        });
                    }
                }

                return new JsonObject
                {
                    ["content"] = content,
                    ["isError"] = output.Blocked
                };
            }

            case "freefall_clear":
            {
                await InvokeOnDispatcherAsync(() =>
                {
                    _overlay.ClearAnnotations();
                    _overlay.HideAgentCursor();
                    _overlay.SetWorking(false);
                    return Task.CompletedTask;
                });
                return new JsonObject
                {
                    ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "Cleared all overlay drawings and cursor badge." } },
                    ["isError"] = false
                };
            }

            case "freefall_status":
            {
                var obs = await InvokeOnDispatcherAsync(() => _perception.ObserveAsync(false));
                var screens = ScreenGeometry.AllScreens();
                var sb = new StringBuilder();
                sb.AppendLine($"Foreground app: {obs.AppName} ({obs.BundleId ?? "unknown"})");
                if (!string.IsNullOrEmpty(obs.WindowTitle)) sb.AppendLine($"Window title: {obs.WindowTitle}");
                sb.AppendLine($"Process elevated (admin/UIPI): {PermissionsManager.IsProcessElevated}");
                sb.AppendLine($"Displays: {screens.Count}");
                foreach (var s in screens)
                    sb.AppendLine($"  - {s.DeviceName}: {s.PhysicalBounds.Width}x{s.PhysicalBounds.Height} @ ({s.PhysicalBounds.X},{s.PhysicalBounds.Y}) scale={s.DpiScale:F2}");
                sb.AppendLine($"Running apps: {string.Join(", ", obs.RunningApps)}");
                return new JsonObject
                {
                    ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = sb.ToString().TrimEnd() } },
                    ["isError"] = false
                };
            }

            default:
                return ToolError($"Unknown tool: {name}");
        }
    }

    // IActionExecutorDelegate
    public void ExecutorWillPerform(AgentAction action, string description) => _overlay.SetWorking(true);
    public void ExecutorDidFail(AgentAction action, string error) => _failBuffer.Add(error);
    public void ExecutorDidSay(string text) => _sayBuffer.Add(text);

    public Task<bool> ExecutorNeedsConfirmationAsync(string message)
    {
        if (_autoConfirmApproved) return Task.FromResult(true);
        _confirmQuestions.Add(message);
        return Task.FromResult(false);
    }

    private async Task<T> InvokeOnDispatcherAsync<T>(Func<Task<T>> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _dispatcher.InvokeAsync(async () =>
        {
            try { tcs.TrySetResult(await func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return await tcs.Task;
    }

    private async Task InvokeOnDispatcherAsync(Func<Task> func)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _dispatcher.InvokeAsync(async () =>
        {
            try { await func(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        await tcs.Task;
    }

    private void WriteResponse(Stream stdout, JsonObject obj, bool useContentLength)
    {
        string json = obj.ToJsonString();
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        lock (_writeLock)
        {
            if (useContentLength)
            {
                byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {utf8.Length}\r\n\r\n");
                stdout.Write(header);
                stdout.Write(utf8);
            }
            else
            {
                stdout.Write(utf8);
                stdout.WriteByte((byte)'\n');
            }
            stdout.Flush();
        }
    }

    private static JsonObject BuildObserveResult(ScreenObservation obs)
    {
        var content = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = ObservationFormatter.Format(obs) }
        };
        if (obs.ScreenshotJpeg is { Length: > 0 } jpg)
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(jpg),
                ["mimeType"] = "image/jpeg"
            });
        }
        return new JsonObject { ["content"] = content, ["isError"] = false };
    }

    private static JsonObject Ok(JsonNode id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static JsonObject ToolError(string message) => new()
    {
        ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = message } },
        ["isError"] = true
    };

    public static string BuildMcpConfigJson(string? executablePath = null)
    {
        string exe = !string.IsNullOrWhiteSpace(executablePath)
            ? executablePath
            : (Environment.ProcessPath ?? "Freefall.exe");
        var root = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["freefall"] = new JsonObject
                {
                    ["command"] = exe,
                    ["args"] = new JsonArray("--mcp")
                }
            }
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonArray BuildToolsList() => new()
    {
        new JsonObject
        {
            ["name"] = "freefall_observe",
            ["description"] = "Observe the active Windows desktop app via UI Automation and optionally capture a JPEG screenshot (1280x720 canvas coords; Freefall's own overlay is excluded from screenshots). Automatically attaches a screenshot when UIA elements are sparse or truncated (e.g. Office ribbons, canvases, custom UI).",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["include_screenshot"] = new JsonObject { ["type"] = "boolean", ["description"] = "Set true to always attach a JPEG screenshot scaled to canvas coordinates, or false to omit unless requested." }
                }
            }
        },
        new JsonObject
        {
            ["name"] = "freefall_act",
            ["description"] = "Execute newline-separated Freefall commands fast in one batch: open \"PowerPoint\", wait 2000, click #id or click x,y (1280x720 canvas coords), double_click, right_click, type \"Line 1\\nLine 2\", set #id \"...\", key ctrl+m, scroll down 5, drag #a #b, circle/arrow/box/highlight/note/draw/clear. Prefer batching multi-command steps (e.g. box + click + wait + type + key) and set observe=true (or add 'look screenshot') to return the updated screen in the same call. Note: after opening a new app or modal, observe before targeting new #id numbers. Checks RiskGate before destructive/send actions; set confirmed=true only after explicit user approval.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("commands"),
                ["properties"] = new JsonObject
                {
                    ["commands"] = new JsonObject { ["type"] = "string", ["description"] = "Newline-separated Freefall commands." },
                    ["confirmed"] = new JsonObject { ["type"] = "boolean", ["description"] = "True only after user explicitly approved any risky/destructive action." },
                    ["observe"] = new JsonObject { ["type"] = "boolean", ["description"] = "If true, observe the active window right after executing commands and include updated UIA + screenshot in the response." },
                    ["include_screenshot"] = new JsonObject { ["type"] = "boolean", ["description"] = "Optional override for screenshot attachment when observe=true." }
                }
            }
        },
        new JsonObject
        {
            ["name"] = "freefall_clear",
            ["description"] = "Clear all Freefall overlay annotations and hide the agent cursor badge.",
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
        },
        new JsonObject
        {
            ["name"] = "freefall_status",
            ["description"] = "Inspect displays, active window, running apps, and elevation/UIPI status on Windows.",
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
        }
    };
}
