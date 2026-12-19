# Providers on Windows

| Selection | Authentication | Default model |
| --- | --- | --- |
| Codex CLI | ChatGPT sign-in via Codex | CLI default |
| Antigravity CLI | Google sign-in via `agy login` | CLI default |
| OpenAI | OpenAI API key | `gpt-6.1-terra` |
| Google Gemini | Google AI Studio API key | `gemini-flash-lite-latest` |
| OpenRouter | OpenRouter API key | `openai/gpt-6-luna` |
| Groq | Groq API key | `openai/gpt-oss-120b` |

In Settings, choose a provider. For a keyed provider, paste the corresponding key, click **Save**, then **Test connection**. **Refresh models** requests the current catalog. You can enter a model ID manually. Available models and quota depend on the account.

Freefall stores keys using Windows DPAPI. Installed copies use `%LOCALAPPDATA%\Freefall`. Builds inside this repository use `data`. A custom `FREEFALL_DATA_DIR` takes precedence. A previous portable installation with existing settings or keys beside the executable continues to use that folder.

CLI commands can use `FREEFALL_OPENAI_API_KEY`, `FREEFALL_GEMINI_API_KEY`, `FREEFALL_OPENROUTER_API_KEY` or `FREEFALL_GROQ_API_KEY`. The Release tray app uses the encrypted key store. Codex and Antigravity use their respective CLI logins without a key in Freefall.

## Google Gemini API

Select **Google Gemini**, then paste a [Google AI Studio key](https://aistudio.google.com/apikey) and choose **Save**. If you already have `GEMINI_API_KEY` or `GOOGLE_API_KEY` in your Windows environment, you can save that key directly using the matching button. The desktop app stores a key only when you choose to save it.

Freefall loads Google's [full model list](https://ai.google.dev/api/models) after saving a key and when you open this provider in Settings. **Refresh models** checks for changes. The latest successful list is available offline. Specialized entries such as embeddings, Live audio and image generation are visible in gray. Use a chat model for Windows tasks. You can paste a model ID with or without the `models/` prefix. Chat and screenshots use Google's [OpenAI-compatible endpoint](https://ai.google.dev/gemini-api/docs/openai).

## Antigravity account setup

1. Install [Antigravity CLI](https://antigravity.google/docs/cli/reference/) and run `agy login --status` in PowerShell. If needed, run `agy login` and finish signing in with Google.
2. Select **Antigravity CLI** in Settings or onboarding. Freefall detects `%LOCALAPPDATA%\agy\bin\agy.exe` and checks PATH. You can also specify the executable under **CLI path** or set `FREEFALL_AGY_PATH`.
3. Choose **Re-check** for sign-in status. **Test text** sends a fixed prompt without observing your desktop. No MCP registration is required.
4. Keep **Model override** empty for the CLI default, or select **List available models** to choose a model from your account. The selection is saved separately from Codex.

Freefall uses [Antigravity’s Agent Client Protocol](https://antigravity.google/docs/cli/acp/) to send instructions, accessible control text and optional JPEG screenshots over the CLI’s standard input. Choose **Test vision** to have the selected model read a generated six-digit image without capturing the desktop.

Under **Behavior → Screenshots**, **Auto** sends a screenshot for direct visual requests such as “What is in this picture?”, when the model requests one or when Windows exposes too few controls. Each turn tells Antigravity whether it received a fresh image or can request one. Testing text or vision leaves this setting unchanged. **Always** sends an image with each observation. **Never** sends only text for desktop tasks. A screenshot can include other windows on the target display. Close sensitive material before testing. Antigravity may save conversations in its own history. Starting a new Freefall conversation opens a fresh CLI session on the next request.

If a model becomes unavailable, clear **Model override** and list the models again. If `agy login --status` or `agy acp` is unavailable, update Antigravity CLI. If your CLI lacks image support, select **Never** until you update it.

## Image support

Groq GPT-OSS reads Windows accessibility text. Automatic image mode skips screenshots for the bundled text-only models. For other providers, check your screenshot setting and close sensitive windows before starting.

See [Codex authentication](https://developers.openai.com/codex/auth/), [OpenAI models](https://developers.openai.com/api/docs/models), [OpenRouter models](https://openrouter.ai/models) and [Groq models](https://console.groq.com/docs/models).
