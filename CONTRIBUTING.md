# Contributing to Freefall for Windows

This repository maintains the Windows port. For changes to the original macOS app, see [the upstream project](https://github.com/kendrekaran/glide).

## Build and test

Use Windows 10 or 11 x64, the .NET 10 SDK, PowerShell and Python 3 on PATH. Work on a branch from `main`.

```powershell
.\scripts\build.ps1 -Configuration Release
dotnet run --project tests/FreefallCore.Tests -c Release --no-build
```

The core suite uses local fixtures and loopback servers. It needs no account or real API keys. CI runs this suite on Windows.

The full test script, `.\scripts\test.ps1 -Configuration Release`, also runs **interactive Windows tests**. These can capture the screen, move the pointer, send input to test windows, open a temporary Notepad document and initialize audio devices. Use an unlocked test desktop with private windows closed. Leave the mouse and keyboard idle during the run.

For a live provider check, the Windows test executable accepts `--agy-live`, `--codex-live` or `--groq-live`. These opt-in tests use your provider quota and send a synthetic observation of a temporary test field. The Groq test supports a hidden key prompt.

## Pull requests

- Keep provider and parsing logic in `src/FreefallCore` and Windows integration in `src/Freefall`.
- Add a regression test for changed behavior. Include the Windows version and test steps for UI changes.
- Explain any change to confirmation, screen capture, credential handling or cancellation.
- Use synthetic examples and remove private data from reports, recordings and logs.
- Report security issues through the [security policy](SECURITY.md).
