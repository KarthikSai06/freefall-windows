<div align="center">

# Freefall for Windows

**An independent Windows port of [Freefall for macOS](https://github.com/kendrekaran/glide/tree/2df7425d029dea0593d483234bd45fa444cb2ef6)**

Ask a question about the active window, highlight a control, or let an AI assistant click and type while you watch.

[![Windows CI](https://github.com/KarthikSai06/freefall-windows/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/KarthikSai06/freefall-windows/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/KarthikSai06/freefall-windows?color=de642e)](https://github.com/KarthikSai06/freefall-windows/releases/latest)
[![Windows x64](https://img.shields.io/badge/Windows-10%20%7C%2011%20%C2%B7%20x64-0078d4)](docs/QUICKSTART.md)
[![License](https://img.shields.io/badge/license-MIT-555)](LICENSE)

[**Download for Windows x64**](https://github.com/KarthikSai06/freefall-windows/releases/latest/download/Freefall-Windows-x64.zip) · [Release notes](https://github.com/KarthikSai06/freefall-windows/releases/latest) · [Setup guide](docs/QUICKSTART.md)

<img src="docs/images/command-bar.png" width="640" alt="Freefall command bar showing the request Find the search bar and highlight it, with a stop button and model selector">

</div>

## Try it in Notepad

1. Download the ZIP above, extract the entire folder, and run **Freefall.exe**. The Windows x64 download includes the .NET runtime.
2. Select **Codex CLI** if you already use Codex with ChatGPT. You can also enter an API key for **OpenAI**, **OpenRouter**, or **Groq**. Choose **Start**.
3. Open a blank Notepad document. Press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>Space</kbd> and enter the following request.

   > Type “Hello from Freefall” in this blank document, then stop.

4. Watch the command bar for progress. Press <kbd>Esc</kbd> twice to stop a task. Moving the mouse or typing pauses it by default.

To switch builds, first right-click the tray icon and choose **Quit Freefall**. If the shortcut conflicts with another app, change it in Settings.

## What you can ask

| Goal | Example request |
| --- | --- |
| Find a control | “Circle the search box without clicking it.” |
| Understand a window | “Explain the choices in this dialog. Leave it open.” |
| Navigate an app | “Open Calculator and calculate 18 × 24.” |
| Work with text | “In this empty document, type a three-item packing list.” |

Freefall reads the active window through Windows UI Automation. When controls are hard to identify, a vision-capable model can also use screenshots if your settings allow them. Apps with custom controls and elevated windows can be harder to operate.

## Choose a provider

| Provider | Sign-in | Getting started |
| --- | --- | --- |
| **Codex CLI** | ChatGPT account with Codex access | Install the [Codex CLI](https://developers.openai.com/codex/cli/), run `codex login`, then select **Re-check** in Freefall. |
| **OpenAI** | [OpenAI API key](https://platform.openai.com/api-keys) | Choose a model available to your API project. |
| **OpenRouter** | [OpenRouter API key](https://openrouter.ai/settings/keys) | Pick a model or enter its full OpenRouter ID. |
| **Groq** | [Groq API key](https://console.groq.com/keys) | The default `openai/gpt-oss-120b` works from control labels and text. |

Use **Settings → Test connection** to check access before starting a task. Codex starts an isolated CLI process for each turn and waits for the completed reply. A multi-step task can take several turns. Provider quotas and charges may apply.

[Provider settings](docs/PROVIDERS.md) · [How Codex works](docs/CODEX.md)

## Privacy and control

- Your chosen provider receives your instructions and visible UI text. Screenshots can include other visible windows. Close sensitive material and set **Screenshots → Never** to disable image capture for assistant tasks.
- Freefall stores saved API keys with Windows DPAPI. Codex manages its own ChatGPT sign-in.
- Freefall asks for confirmation before certain actions, including recognized messaging shortcuts. Verify the target and content before approving. The assistant can make mistakes.
- The optional MCP server exposes desktop observation and control to connected clients. Use it only with clients you trust.

See the [security policy](SECURITY.md) for private reporting.

## About the Windows port

We ported [Karan Kendre’s original macOS Freefall](https://github.com/kendrekaran/glide/tree/2df7425d029dea0593d483234bd45fa444cb2ef6) to Windows. The original project is now hosted at [kendrekaran/glide](https://github.com/kendrekaran/glide). This independently maintained port retains the command language, floating assistant, and on-screen annotations. We rebuilt the desktop integration in C# and .NET 10.

| macOS original | Windows port |
| --- | --- |
| Swift and AppKit | C#, WPF and a Windows tray icon |
| macOS Accessibility | Windows UI Automation |
| ScreenCaptureKit | Win32 capture and per-monitor overlays |
| macOS keyboard and mouse events | Win32 `SendInput` |
| Keychain | Windows DPAPI |

## Build from source

Use Windows x64, PowerShell, the .NET 10 SDK, and Python 3 for the offline CLI tests.

```powershell
git clone https://github.com/KarthikSai06/freefall-windows.git
cd freefall-windows
.\scripts\build.ps1 -Configuration Release
dotnet run --project tests/FreefallCore.Tests -c Release --no-build
.\scripts\run.ps1
```

Run `.\scripts\publish.ps1` to produce a self-contained Windows build and ZIP. The script prints both paths. See [Contributing](CONTRIBUTING.md) before running interactive desktop tests.

[Architecture](docs/ARCHITECTURE.md) · [Command-line options](docs/CLI.md) · [Changelog](CHANGELOG.md) · [Report a bug](https://github.com/KarthikSai06/freefall-windows/issues/new/choose)

## License

Released under the [MIT License](LICENSE). The original contributors’ copyright and commit history are preserved.
