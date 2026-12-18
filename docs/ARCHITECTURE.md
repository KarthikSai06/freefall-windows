# Freefall Windows Architecture

Freefall is structured into two libraries/executables on `.NET 10` (`net10.0` + `net10.0-windows`) with **zero third-party NuGet dependencies**:

## 1. `FreefallCore` (`src\FreefallCore\`, `net10.0`)

Platform-neutral core state machine, protocol clients, and parsers:

- **Geometry & Actions**: `Geometry.cs` (display/canvas scaling up to `1024`/`1280`/`1568` px width), `Action.cs`, `KeyCodes.cs` (Windows `VK_*`, extended keys, alias/shift mapping), `ActionParser.cs` (`ActionParser`, `StreamingActionParser`).
- **Observation & Safety**: `Observation.cs` (`ObservationFormatter` supporting WinUI/Win32 UIA roles + password redaction + prompt-injection `<tag` escaping), `RiskGate.cs` (risky buttons, Windows messaging apps, Outlook/Mail send shortcuts, Messaging `Enter` guard), `SystemPrompt.cs` (Windows-adapted system instructions & examples).
- **Model sessions** use CodexSession for isolated ChatGPT CLI calls, AntigravitySession for a persistent signed-in `agy` process, or HTTPModelSession for the three keyed providers. AgentController handles task state, observation, streaming commands, approvals, cancellation and user takeover. ModelSessionRouter shuts down the previous session when switching providers.
- **CLI I/O** uses UTF-8 stdin, concurrent stdout and stderr readers and a timeout. AccountCliSession serializes turns, checks account sign-in and handles interruption. AntigravitySession uses ACP over JSON-RPC, checks image support, and sends optional JPEGs as inline image blocks. It buffers only the current session’s assistant messages and releases them when the matching prompt finishes with `end_turn`. It rejects tool and permission requests. It closes the process on interruption, failure or shutdown. CodexSession accepts completed assistant messages after a successful turn and ignores commentary, tools and unfinished output.

## 2. `Freefall` (`src\Freefall\`, `net10.0-windows` WPF + WinForms Tray)

Native Windows 11/10 desktop implementation:

- **Perception (`src\Freefall\Perception\`)**:
  - `UIACom.cs` + `PerceptionAXSupport.cs` + `PerceptionAXReader.cs`: dedicated MTA worker thread owning `CUIAutomation8Class` (`IUIAutomation2` with 250 ms connection/transaction timeouts, batched `IUIAutomationCacheRequest`, Chromium/Electron wakeup, popup menu discovery `#32768`/`ComboLBox`, UWP child traversal, and 180 ms traversal budget).
  - `PerceptionScreenCapture.cs`: GDI `BitBlt(..., SRCCOPY | CAPTUREBLT)` + cursor sprite capture (`DrawIconEx`) + warm 5 fps frame cache + WPF `JpegBitmapEncoder` (quality 55). Every Freefall window sets `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` so DWM omits Freefall's own overlay & command bar from captures.
- **Actuation (`src\Freefall\Actuation\`)**:
  - `InputController.cs` + `ActuationKeyboardLayout.cs`: layout-aware (`VkKeyScanExW` / `MapVirtualKeyExW`) `SendInput` keyboard shortcuts, UTF-16 chunked typing & >400-char clipboard paste with `ClipboardSnapshot` restore, normalized virtual-desktop mouse glides (~120 Hz), clicks, drags, and chunked wheel/horizontal scrolls — all stamped with `SyntheticInput.EventTag` (`0x46524545`).
  - `ActuationAX.cs` + `ActuationWindows.cs`: UIA `Invoke`/`Toggle` fast-press, password-field detection (`IsPassword`, `ES_PASSWORD`, `EM_GETPASSWORDCHAR`, accessible role), temporary click-through (`WS_EX_TRANSPARENT`) when gliding past own panels, and non-activating focus resignation.
  - `AppLauncher.cs`: Start Menu `.lnk` scan, `App Paths` registry, UWP `shell:AppsFolder` via `IApplicationActivationManager` COM, running-process focusing, aliases, same-tab browser URL opening, and confirmation for arbitrary paths/schemes.
  - `ActionExecutor.cs`: sequential FIFO queue with synchronous-completion safety, approval windows, shortcut guards (`Alt+F4`, `Shift+Del`, Explorer `Del`/`Ctrl+D`, `Win+L`, `Ctrl+Shift+Esc`), and overlay feedback.
- **Overlay & UI (`src\Freefall\UI\`)**:
  - `OverlayController.cs` + `OverlayDrawing.cs`: per-monitor DPI-aware transparent click-through WPF overlays (`WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW`) rendering animated orange edge glow, gliding Freefall cursor badge, click ripples, and all 6 annotations (`circle`, `arrow`, `box`, `highlight`, `note`, `draw` path).
  - `CommandPanelWindow.cs` + `SettingsWindow.cs` + `OnboardingWindow.cs` + `TrayIconController.cs`.
- **System Services (`src\Freefall\System\`)**:
  - `SecretStore.cs` (Windows DPAPI `keys.dpapi`), `GlobalHotKey.cs` (`RegisterHotKey` `MOD_NOREPEAT`), `PermissionsManager.cs`, `ReplySpeaker.cs` (`SAPI.SpVoice`), `SpeechListener.cs` (`winmm.dll` 20 Hz RMS + VAD + `SAPI.SpInprocRecognizer` dictation), `UserActivityMonitor.cs` (`WH_MOUSE_LL` + `WH_KEYBOARD_LL` filtering `SyntheticInput.EventTag`).
- **Entry & MCP (`src\Freefall\App\`)**:
  - `Program.cs`, `AppDelegate.cs`, `ModelSessionRouter.cs`, `McpServer.cs` (`--mcp` stdio server + `--mcp-config`), `DebugCommands.cs`, `DryRun.cs`, `LatencyBench.cs`.
