<div align="center">

# Freefall for Windows

**An independent Windows port of [Freefall for macOS](https://github.com/kendrekaran/glide/tree/2df7425d029dea0593d483234bd45fa444cb2ef6)**

Ask a question about the active window, highlight a control, or let an AI assistant click and type while you watch.

[![Windows CI](https://github.com/KarthikSai06/freefall-windows/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/KarthikSai06/freefall-windows/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/KarthikSai06/freefall-windows?color=de642e)](https://github.com/KarthikSai06/freefall-windows/releases/latest)
[![Windows x64](https://img.shields.io/badge/Windows-10%20%7C%2011%20%C2%B7%20x64-0078d4)](docs/QUICKSTART.md)
[![License](https://img.shields.io/badge/license-MIT-555)](LICENSE)

[**Download Freefall.exe**](https://github.com/KarthikSai06/freefall-windows/releases/latest/download/Freefall.exe) · [Windows x64 ZIP](https://github.com/KarthikSai06/freefall-windows/releases/latest/download/Freefall-Windows-x64.zip) · [Release notes](https://github.com/KarthikSai06/freefall-windows/releases/latest) · [Setup guide](docs/QUICKSTART.md)

<img src="docs/images/command-bar.png" width="640" alt="Freefall command bar showing the request Find the search bar and highlight it, with stop, model selection and minimize controls">

</div>

## Get started on Windows

**New in [v0.5.0](https://github.com/KarthikSai06/freefall-windows/releases/tag/v0.5.0)** · Use Google Gemini with an API key, minimize the command bar to a floating icon while a task runs, and retest Antigravity vision across multiple turns.

1. Run the standalone **Freefall.exe** on Windows 10 or 11 x64. If you chose the ZIP, extract the entire folder and run **Freefall.exe** inside it. Both downloads include the .NET runtime.
2. Select **Antigravity CLI** for your Google account or **Codex CLI** for ChatGPT. Both use the CLI sign-in on this PC. You can also enter an API key for **OpenAI**, **Google Gemini**, **OpenRouter**, or **Groq**. Choose **Start**.
3. Open a blank Notepad document. Press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>Space</kbd> and enter the following request.

   > Type “Hello from Freefall” in this blank document, then stop.

4. Watch the command bar for progress. Press <kbd>Esc</kbd> twice to stop a task. Moving the mouse or typing pauses it by default.

### Keep your screen clear

<img src="docs/images/compact.png" width="46" alt="Freefall’s floating icon with an orange activity ring">

Select **−** at the right edge of the command bar, or press **Ctrl+M** while typing in it. Freefall shrinks to a floating icon while the task continues. Drag the icon to move it, click to restore the conversation, or right-click and choose **Stop task**. Approval requests reopen the bar. Your draft stays in place.

To switch builds, first right-click the tray icon and choose **Quit Freefall**. If the shortcut conflicts with another app, change it in Settings.

## Use Antigravity CLI (agy)

1. Install [Google Antigravity CLI](https://antigravity.google/docs/cli/reference/). In PowerShell, run `agy login --status`. If you need to sign in, run `agy login` and follow the browser prompts.
2. Open **Settings → AI provider** and select **Antigravity CLI**. Choose **Re-check**. If detection fails, set **CLI path** to the full path of `agy.exe`.
3. Leave **Model override** blank to use your account default, or choose **List available models** and pick one. Freefall remembers your Antigravity selection separately from Codex.
4. Choose **Test text** to check sign-in and **Test vision** to check image support. The vision test sends a generated image of six digits. Your desktop stays private during both checks.

Freefall uses a single [Agent Client Protocol session](https://antigravity.google/docs/cli/acp/) for consecutive turns. The first response can take longer while the CLI starts. You can use this provider without registering an MCP server.

### Control when Freefall sends screenshots

Freefall reads the active window through Windows UI Automation. Screenshots help a vision-capable model interpret icons, charts and custom controls that Windows cannot describe. Choose **Settings → Behavior → Screenshots**.

| Setting | What gets sent |
| --- | --- |
| **Auto** (default) | A screenshot when the model requests one, accessibility is unavailable, or Windows finds too few controls. Antigravity and Google Gemini also get an image for explicit visual requests such as “Describe this picture.” |
| **Always** | A screenshot with each observation, including follow-up steps. |
| **Never** | Your instructions and accessible UI text only. |

A screenshot can show other windows on the same display. Close sensitive material before starting. To try vision, open a chart and ask “What is the highest point on this chart? Leave the window unchanged.”

## What you can ask

| Goal | Example request |
| --- | --- |
| Find a control | “Circle the search box without clicking it.” |
| Understand a window | “Explain the choices in this dialog. Leave it open.” |
| Navigate an app | “Open Calculator and calculate 18 × 24.” |
| Work with text | “In this empty document, type a three-item packing list.” |

Apps with custom controls and elevated windows can be harder to operate.

## Choose a provider

| Provider | Sign-in | Getting started |
| --- | --- | --- |
| **Codex CLI** | ChatGPT account with Codex access | Install the [Codex CLI](https://developers.openai.com/codex/cli/), run `codex login`, then select **Re-check** in Freefall. |
| **Antigravity CLI** | Google account with Antigravity access | Install [Antigravity CLI](https://antigravity.google/docs/cli/reference/), run `agy login`, then select **Re-check**. No API key is needed. |
| **OpenAI** | [OpenAI API key](https://platform.openai.com/api-keys) | Choose a model available to your API project. |
| **Google Gemini** | [Google AI Studio API key](https://aistudio.google.com/apikey) | Save your key to load Google's model catalog. Start with `gemini-flash-lite-latest`. |
| **OpenRouter** | [OpenRouter API key](https://openrouter.ai/settings/keys) | Pick a model or enter its full OpenRouter ID. |
| **Groq** | [Groq API key](https://console.groq.com/keys) | The default `openai/gpt-oss-120b` works from control labels and text. |

In **Settings → Google Gemini**, use **Refresh models** to update the list. Freefall keeps the full catalog visible, including specialized entries in gray. The command bar lists models for chat tasks. Use **Test connection** to check access to your selection. Provider quotas and charges may apply. Codex starts an isolated process for each turn and waits for the completed reply. A multi-step task can take several turns.

[Provider settings](docs/PROVIDERS.md) · [How Codex works](docs/CODEX.md)

## Privacy and control

- Your chosen provider receives your instructions and visible UI text. Screenshots can include other visible windows. Close sensitive material and set **Screenshots → Never** to disable image capture for assistant tasks.
- Freefall stores saved API keys with Windows DPAPI. Codex and Antigravity manage their own sign-ins. Antigravity may retain conversations in its history.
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

Run `.\scripts\publish.ps1` to produce the standalone EXE, a self-contained ZIP, and a SHA-256 checksum file for each download. The script prints the output paths. See [Contributing](CONTRIBUTING.md) before running interactive desktop tests.

[Architecture](docs/ARCHITECTURE.md) · [Command-line options](docs/CLI.md) · [Changelog](CHANGELOG.md) · [Report a bug](https://github.com/KarthikSai06/freefall-windows/issues/new/choose)

## License

Released under the [MIT License](LICENSE). The original contributors’ copyright and commit history are preserved.
