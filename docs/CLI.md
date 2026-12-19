# Freefall command line

Run these commands from the extracted Freefall folder in PowerShell. Piping through `Out-String` lets PowerShell wait for the Windows GUI executable and display its output.

```powershell
.\Freefall.exe --version | Out-String
.\Freefall.exe --check-codex | Out-String
.\Freefall.exe --list-models codex | Out-String
.\Freefall.exe --check-agy | Out-String
.\Freefall.exe --check-agy-vision | Out-String
.\Freefall.exe --check-agy-vision --retest | Out-String
.\Freefall.exe --list-models agy | Out-String
.\Freefall.exe --list-models gemini | Out-String
.\Freefall.exe --check-gemini --model gemini/gemini-flash-lite-latest | Out-String
```

With Antigravity installed, run `agy login` once if needed. The connection test sends a fixed prompt without a desktop observation. The vision check tests a generated six-digit image and never captures your desktop. Add `--retest` to check two fresh generated images with a text prompt between them in one Antigravity session. For API providers, pass `openai`, `gemini`, `openrouter` or `groq` to `--list-models`.

`--check-gemini` sends a short test prompt without desktop data. Gemini commands check `FREEFALL_GEMINI_API_KEY`, then the saved key, then `GEMINI_API_KEY` and `GOOGLE_API_KEY` for the official endpoint. Never put credentials on the command line.

## Tasks

```powershell
.\Freefall.exe --dry-run "Describe the active window" --model codex | Out-String
.\Freefall.exe --dry-run "Find the search field" --model agy | Out-String
```

A dry run sends a desktop observation to the provider and prints proposed commands. Protect its output as you would a screenshot. The `--run-task` mode performs real desktop actions and declines actions that require confirmation. Use the interactive command bar when approvals are needed.

Supported model selectors are `codex`, `codex/<model>`, `agy`, `agy/<model>`, `openai/<model>`, `gemini/<model>`, `openrouter/<model>`, and `groq/<model>`. A Groq example is `groq/openai/gpt-oss-120b`.

## Integration and diagnostics

- `--dump-screen` lists accessible controls and visible values.
- `--screenshot output.jpg` saves a desktop image.
- `--mcp-config` prints a JSON server entry for the current executable. The `--mcp` server uses standard input and output and can operate the desktop. Connect only trusted clients.

For source builds, substitute `.\scripts\run.ps1` for the executable.
