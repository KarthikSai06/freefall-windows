# Providers on Windows

| Selection | Authentication | Default model |
| --- | --- | --- |
| Codex CLI | ChatGPT sign-in via Codex | CLI default |
| OpenAI | OpenAI API key | `gpt-6.1-terra` |
| OpenRouter | OpenRouter API key | `openai/gpt-6-luna` |
| Groq | Groq API key | `openai/gpt-oss-120b` |

In Settings, choose a provider. For a keyed provider, paste the corresponding key, click **Save**, then **Test connection**. **Refresh models** requests the current catalog. You can enter a model ID manually. Available models and quota depend on the account.

Freefall stores keys using Windows DPAPI. Installed copies use `%LOCALAPPDATA%\Freefall`. Builds inside this repository use `data`. A custom `FREEFALL_DATA_DIR` takes precedence. A previous portable installation with existing settings or keys beside the executable continues to use that folder.

CLI commands can use `FREEFALL_OPENAI_API_KEY`, `FREEFALL_OPENROUTER_API_KEY` or `FREEFALL_GROQ_API_KEY`. The Release tray app uses the encrypted key store. The Codex provider uses the CLI login, with no key entry in Freefall.

Groq GPT-OSS reads Windows accessibility text. Automatic image mode skips screenshots for the bundled text-only models. For other providers, check your screenshot setting and close sensitive windows before starting.

See [Codex authentication](https://developers.openai.com/codex/auth/), [OpenAI models](https://developers.openai.com/api/docs/models), [OpenRouter models](https://openrouter.ai/models) and [Groq models](https://console.groq.com/docs/models).
