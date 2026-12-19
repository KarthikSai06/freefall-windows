# Freefall for Windows x64

1. If Freefall is running, right-click its tray icon and choose **Quit Freefall**. Run the standalone **Freefall.exe** directly. If you downloaded the ZIP, extract the entire folder and run **Freefall.exe** inside it.
2. In Freefall, choose **Antigravity CLI** for Google or **Codex CLI** for ChatGPT. Install your chosen CLI separately. If you need to sign in, run `agy login` or `codex login` in a terminal, then choose **Re-check** in Freefall. For API access, select **Google Gemini**, **OpenAI**, **OpenRouter** or **Groq** and save your key. Gemini loads the full model list and marks specialized entries in gray. Click **Start** when ready.
3. Open a blank Notepad document. Press **Ctrl+Alt+Space** and ask Freefall to type “Hello from Freefall” into the blank document. Keep the target window open. Using your mouse or keyboard can pause the task.
4. Click **−** or press **Ctrl+M** in the command bar to minimize it to a single icon. Drag to move, click to restore or right-click to stop a task. Freefall reopens for approvals.
5. Press **Esc twice** to stop. Use the gear to change providers, test the connection or disable screenshots.

The selected provider receives instructions, visible control labels and values, and any requested screenshots allowed by your settings. Close sensitive windows first. Always check the destination before approving a message or another action.

For a connection test with no desktop data, open Settings, select your CLI and choose **Test text** for Antigravity or **Test connection** for Codex. Leave the model override empty to use the CLI default. Choose **List available models** to pick an alternative. Antigravity can receive screenshots and may retain conversation history. Choose **Test vision** to check image support without sending desktop data. Under **Behavior → Screenshots**, select **Auto** for images when needed, including direct requests to inspect a picture in Antigravity or Gemini, **Always** for each observation, or **Never** for text only.
