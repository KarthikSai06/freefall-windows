# Freefall with a ChatGPT account

Freefall uses the [Codex CLI](https://developers.openai.com/codex/cli/) installed on your PC. Run `codex login status` to check the current authentication method. If needed, run `codex login` and choose **Sign in with ChatGPT**. Complete sign-in in your browser. Freefall does not read your login tokens.

Choose **Codex CLI** in onboarding or Settings. Leave the path blank for detection or provide the full path to `codex.exe`. Use **Re-check** after signing in. **Test connection** sends a fixed prompt with no desktop observation. Use **List available models** to view CLI model names. Enter a bare model name in Settings or use `--model codex/<model>` on the command line.

When migrating from an unavailable provider, Freefall reopens setup. Check that the intended provider is selected before starting a task.

Each [noninteractive Codex turn](https://developers.openai.com/codex/noninteractive/) uses a separate read-only, ephemeral CLI process. The instruction and observation travel over stdin. A requested screenshot is attached as a temporary JPEG and removed when the turn ends. The last eight exchanges and current instruction provide context in memory. Only a completed final assistant reply can drive the Freefall command parser. The command bar shows elapsed time while waiting.

The independent MCP server remains available for compatible clients using `Freefall.exe --mcp`. It exposes `freefall_status`, `freefall_observe`, `freefall_act` and `freefall_clear`. Codex sign-in in Freefall requires no MCP registration.
