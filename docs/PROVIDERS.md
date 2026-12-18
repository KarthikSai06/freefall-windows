# Providers on Windows

| Selection | Authentication | Default model |
| --- | --- | --- |
| Codex CLI | ChatGPT sign-in via Codex | CLI default |
| Antigravity CLI | Google sign-in via `agy login` | CLI default |
| OpenAI | OpenAI API key | `gpt-6.1-terra` |
| OpenRouter | OpenRouter API key | `openai/gpt-6-luna` |
| Groq | Groq API key | `openai/gpt-oss-120b` |

In Settings, choose a provider. For a keyed provider, paste the corresponding key, click **Save**, then **Test connection**. **Refresh models** requests the current catalog. You can enter a model ID manually. Available models and quota depend on the account.

Freefall stores keys using Windows DPAPI. Installed copies use `%LOCALAPPDATA%\Freefall`. Builds inside this repository use `data`. A custom `FREEFALL_DATA_DIR` takes precedence. A previous portable installation with existing settings or keys beside the executable continues to use that folder.

CLI commands can use `FREEFALL_OPENAI_API_KEY`, `FREEFALL_OPENROUTER_API_KEY` or `FREEFALL_GROQ_API_KEY`. The Release tray app uses the encrypted key store. Codex and Antigravity use their respective CLI logins without a key in Freefall.

## Antigravity account setup

1. Install [Antigravity CLI](https://antigravity.google/docs/cli/reference/) and run `agy login --status` in PowerShell. If needed, run `agy login` and finish signing in with Google.
2. Select **Antigravity CLI** in Settings or onboarding. Freefall detects `%LOCALAPPDATA%\agy\bin\agy.exe` and checks PATH. You can also specify the executable under **CLI path** or set `FREEFALL_AGY_PATH`.
3. Choose **Re-check** for sign-in status. **Test connection** sends a fixed prompt without observing your desktop. No MCP registration is required.
4. Keep **Model override** empty for the CLI default, or select **List available models** to choose a model from your account. The selection is saved separately from Codex.

Freefall uses [Antigravity’s Agent Client Protocol](https://antigravity.google/docs/cli/acp/) to send instructions, accessible control text and optional JPEG screenshots over the CLI’s standard input. Choose **Test vision** to have the selected model read a generated six-digit image without capturing the desktop.

Under **Behavior → Screenshots**, **Auto** sends a screenshot when the model asks for one or when Windows exposes too few controls. **Always** sends an image with each observation. **Never** sends only text for desktop tasks. A screenshot can include other windows on the target display. Close sensitive material before testing. Antigravity may save conversations in its own history. Starting a new Freefall conversation opens a fresh CLI session on the next request.

If a model becomes unavailable, clear **Model override** and list the models again. If `agy login --status` or `agy acp` is unavailable, update Antigravity CLI. If your CLI lacks image support, select **Never** until you update it.

## Image support

Groq GPT-OSS reads Windows accessibility text. Automatic image mode skips screenshots for the bundled text-only models. For other providers, check your screenshot setting and close sensitive windows before starting.

See [Codex authentication](https://developers.openai.com/codex/auth/), [OpenAI models](https://developers.openai.com/api/docs/models), [OpenRouter models](https://openrouter.ai/models) and [Groq models](https://console.groq.com/docs/models).
