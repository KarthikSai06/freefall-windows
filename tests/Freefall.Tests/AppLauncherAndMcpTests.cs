using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Actuation;
using Freefall.App;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using Freefall.UI;
using FreefallCore;

namespace Freefall.Tests;

public sealed class ActuationLauncherAndMcpTests
{
    [Fact]
    public void KeyboardLayoutResolvesWindowsKeysAndRejectsInvalid()
    {
        var layout = ActuationKeyboardLayout.Shared;
        layout.RefreshIfNeeded();

        AssertEx.NotNull(layout.Resolve(KeyCodes.ParseCombo("a")!));
        AssertEx.NotNull(layout.Resolve(KeyCodes.ParseCombo("ctrl+c")!));
        AssertEx.NotNull(layout.Resolve(KeyCodes.ParseCombo("ctrl+shift+t")!));
        AssertEx.NotNull(layout.Resolve(KeyCodes.ParseCombo("enter")!));
        AssertEx.NotNull(layout.Resolve(KeyCodes.ParseCombo("win+r")!));
        AssertEx.Null(layout.Resolve(new KeyCombo(Array.Empty<KeyModifier>(), "not_a_real_key_name")));

        AssertEx.True(layout.TryResolvePrintable('A', out ushort vkUpperA, out _, out bool upperNeedsShift, out _));
        AssertEx.Equal((ushort)'A', vkUpperA);
        AssertEx.True(upperNeedsShift);
        AssertEx.True(layout.TryResolvePrintable('+', out _, out _, out _, out _));
        AssertEx.False(layout.TryResolvePrintable('\u2603', out _, out _, out _, out _));
    }

    [Fact]
    public async Task InputControllerMovesMouseAccuratelyViaSendInput()
    {
        var primary = ScreenGeometry.PrimaryScreen()!.Value;
        Win32Native.GetCursorPos(out var saved);
        try
        {
            var input = new InputController();
            var target = new PointD(primary.PhysicalBounds.X + 260, primary.PhysicalBounds.Y + 210);
            await input.MoveMouseAsync(target, durationSeconds: 0, CancellationToken.None);
            await Task.Delay(30);
            // Retry once if physical hardware mouse jitter shifted it mid-test
            await input.MoveMouseAsync(target, durationSeconds: 0, CancellationToken.None);
            await Task.Delay(30);

            AssertEx.True(Win32Native.GetCursorPos(out var actual));
            AssertEx.True(Math.Abs(actual.X - target.X) <= 3 && Math.Abs(actual.Y - target.Y) <= 3,
                $"Expected cursor near ({target.X},{target.Y}) (virtual={Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN)}x{Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN)}), got ({actual.X},{actual.Y}).");
        }
        finally
        {
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point(saved.X, saved.Y);
        }
    }

    [Fact]
    public void PermissionsManagerReportsWindowsReadinessCleanly()
    {
        var pm = new PermissionsManager();
        AssertEx.Equal(PermissionState.Granted, pm.State(PermissionKind.ScreenRecording));
        AssertEx.Equal(PermissionState.Granted, pm.State(PermissionKind.Accessibility));
        _ = pm.State(PermissionKind.Microphone);
        _ = pm.State(PermissionKind.SpeechRecognition);
        _ = PermissionsManager.IsProcessElevated;
    }

    [Fact]
    public async Task AppLauncherParsesUrlsAndGuardsArbitrarySchemes()
    {
        AssertEx.Equal("https://example.com/", AppLauncher.WebUrlFor("example.com")?.AbsoluteUri);
        AssertEx.Equal("https://docs.python.org/3/", AppLauncher.WebUrlFor("https://docs.python.org/3/")?.AbsoluteUri);
        AssertEx.Null(AppLauncher.WebUrlFor("not a url"));
        AssertEx.Null(AppLauncher.WebUrlFor(@"C:\Windows\notepad.exe"));

        var launcher = new AppLauncher();
        string? asked = null;
        await AssertEx.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await launcher.OpenAsync(
                @"file:///C:/Windows/System32/cmd.exe",
                prompt => { asked = prompt; return Task.FromResult(false); },
                CancellationToken.None);
        });
        AssertEx.NotNull(asked);

        await AssertEx.ThrowsAsync<AppLauncherException>(async () =>
        {
            await launcher.OpenAsync("zzznonexistentapp99999", _ => Task.FromResult(false), CancellationToken.None);
        });

        AssertEx.True(AppLauncher.CandidateQueriesFor("Telegram Desktop").Contains("telegram"));
        AssertEx.True(AppLauncher.CandidateQueriesFor("Telegram").Contains("telegram desktop"));
        var pptCands = AppLauncher.CandidateQueriesFor("power point");
        AssertEx.True(pptCands.Contains("power point"));
        AssertEx.True(pptCands.Contains("powerpoint"));
        AssertEx.True(pptCands.Contains("powerpnt"));
        var wordCands = AppLauncher.CandidateQueriesFor("Word");
        AssertEx.True(wordCands.Contains("word"));
        AssertEx.True(wordCands.Contains("winword"));
    }

    [Fact]
    public async Task McpServerHandlesJsonRpcNewlineAndContentLengthAndTools()
    {
        var settings = new AppSettings(inMemory: true);
        using var perception = new PerceptionEngine(settings);
        using var overlay = new OverlayController();
        var executor = new ActionExecutor(perception, overlay, settings, new InputController(), new AppLauncher());
        perception.Start();
        await Task.Delay(150);

        var mcp = new McpServer(System.Windows.Application.Current.Dispatcher, perception, executor, overlay);

        // Build piped request stream containing Content-Length + newline-delimited requests
        static string Frame(string json) => $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}";

        string reqInit = Frame("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        string reqNotif = """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n";
        string reqPing = """{"jsonrpc":"2.0","id":2,"method":"ping"}""" + "\n";
        string reqList = """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""" + "\n";
        string reqStatus = """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"freefall_status","arguments":{}}}""" + "\n";
        string reqObserve = """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"freefall_observe","arguments":{"include_screenshot":true}}}""" + "\n";
        string reqAct = """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"freefall_act","arguments":{"commands":"circle 180,180 \"Hi\"\nsay \"tested\"\ndone","observe":true,"include_screenshot":true}}}""" + "\n";
        string reqClear = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"freefall_clear","arguments":{}}}""" + "\n";
        string reqUnknown = """{"jsonrpc":"2.0","id":8,"method":"unknown/method"}""" + "\n";

        byte[] inputBytes = Encoding.UTF8.GetBytes(
            reqInit + reqNotif + reqPing + reqList + reqStatus + reqObserve + reqAct + reqClear + reqUnknown);

        using var inputStream = new MemoryStream(inputBytes);
        using var outputStream = new MemoryStream();

        await Task.Run(() => mcp.RunAsync(inputStream, outputStream));

        string rawOut = Encoding.UTF8.GetString(outputStream.ToArray());
        AssertEx.Contains("Content-Length:", rawOut);
        AssertEx.Contains("\"protocolVersion\":\"2024-11-05\"", rawOut);
        AssertEx.Contains("\"freefall_observe\"", rawOut);
        AssertEx.Contains("\"freefall_act\"", rawOut);
        AssertEx.Contains("\"freefall_clear\"", rawOut);
        AssertEx.Contains("\"freefall_status\"", rawOut);
        AssertEx.Contains("\"mimeType\":\"image/jpeg\"", rawOut);
        AssertEx.Contains("tested", rawOut);
        AssertEx.Contains("screen time=", rawOut);
        AssertEx.Contains("Cleared all overlay drawings", rawOut);
        AssertEx.Contains("-32601", rawOut);

        var uiTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() => UiThreadDispatch.Run(null, () =>
            uiTcs.TrySetResult(System.Windows.Application.Current.Dispatcher.CheckAccess())));
        AssertEx.True(await uiTcs.Task, "Expected UiThreadDispatch fallback to execute on active WPF Dispatcher.");

        string mcpSnippet = McpServer.BuildMcpConfigJson(@"D:\freefall\Freefall.exe");
        var parsed = AssertEx.NotNull(JsonNode.Parse(mcpSnippet)?.AsObject());
        AssertEx.Equal(@"D:\freefall\Freefall.exe", parsed["mcpServers"]?["freefall"]?["command"]?.GetValue<string>());
    }
}
