# Changelog

## 0.5.0 · 2026-12-19

- Added Google Gemini API access, a cached model catalog with live refresh and the `--check-gemini` connection test.
- Added a movable compact icon for the command bar. Click **−** or press **Ctrl+M** to keep working while Freefall runs. Approval requests reopen the conversation.
- Updated Antigravity Auto mode to attach a current screenshot for explicit visual requests. Each turn reports image availability. Use `--check-agy-vision --retest` to verify vision before and after a text check in one session.

## 0.4.1 · 2026-12-19

- Added a standalone Windows x64 executable and SHA-256 checksums for both the EXE and ZIP.
- Added Antigravity CLI alongside Codex, OpenAI, OpenRouter and Groq. Freefall can use the account signed in through `agy login` without asking for an API key.
- Added account model selection in Settings and the `--check-agy` and `--list-models agy` commands.
- Added Antigravity screenshot support through a persistent ACP session that respects Auto, Always and Never. Use **Test vision** or `--check-agy-vision` to verify image support with a generated image.

## 0.3.0 · 2026-12-18

First public release of the independent Windows port of [Freefall for macOS](https://github.com/kendrekaran/glide/tree/2df7425d029dea0593d483234bd45fa444cb2ef6).

- Rebuilt the command bar, tray app, settings and overlays with C#, .NET 10 and WPF.
- Added Windows UI Automation for reading controls and Win32 input for mouse and keyboard actions.
- Added ChatGPT sign-in through the Codex CLI alongside OpenAI, OpenRouter and Groq API providers.
- Added a connection test, model selection, progress feedback, pause on user activity and double-Escape cancellation.
- Added Windows DPAPI storage for saved keys, screenshot options and checks for common sensitive actions.
- Included a self-contained Windows x64 build and a stdio MCP server for trusted clients.

The [original macOS changelog](https://github.com/kendrekaran/glide/blob/2df7425d029dea0593d483234bd45fa444cb2ef6/CHANGELOG.md) records the upstream history.
