# Windows Terminal Shift+Space candidate

Status: cloud candidate, not Windows acceptance. The Host remains .NET Framework 4.8/WPF. No settings, profiles, credentials, installed application, or user data were changed.

## Intended common flow

For an ordinary Windows Terminal launch with one tab, one pane, exactly one CMD or PowerShell (`powershell.exe` or `pwsh.exe`) descendant, a default drive-letter prompt, and the caret at the end of a single screen line:

1. Shift+Space reads the focused `TermControl` through UI Automation. It rejects multiple exposed tabs and requires exactly one pane; a hidden tab strip may expose no `TabItem`, so the process-tree check must still find exactly one supported shell. It requires one degenerate TextPattern selection (caret), checks the foreground HWND, host PID, shell PID/start time, focused runtime ID, prompt, caret, and text again.
2. The existing FastGoTo matching/expansion pipeline produces the replacement. Merely finding a match, starting Node, copying a value, receiving no result, or timing out does not clear the input.
3. Immediately before an actual single-line paste, the original input and target are checked again. One Escape requests the default shell's line clear. The adapter must observe an empty or ASCII-space-only command in the same target before pasting, as UIA may retain blank prompt padding after the visible command is erased. This post-clear check does not trim captured commands or replacements, and nonblank changes or other whitespace are rejected. A failed clear is not retried with additional Escape or Backspace keys.
4. The existing manual-clipboard backup/restore path handles the paste, including guarded failures after a clipboard copy. Capture itself never touches the clipboard, selection, mouse, or focus.
5. Completion does not synthesize Enter. Press Enter yourself to execute. Existing classic CMD/Xshell/WezTerm/Termius execution behavior is unchanged.

Only ordinary single-line insertion and limited caret movement are candidate-supported. Terminal placeholders use the existing Tab pipeline behind target checks, but automatic Tab and Enter-to-Tab remapping are disabled for Windows Terminal. After moving the caret into an existing nonempty suffix, the narrow reader rejects the next operation. Full placeholder/midline/wrapped-input parity remains local follow-up, not completed acceptance.

## Why not mark-mode copy plus two Escapes?

The proposed keyboard sequence is not a universal command-buffer API:

- Terminal's Ctrl+Shift+M toggles mark mode. Shift+Home in mark mode selects toward the screen-line start, potentially including the prompt.
- The default copy action can dismiss the selection. Another Escape can therefore reach the shell.
- PSReadLine Windows-mode Shift+Home selects backwards within its input buffer, and Escape is RevertLine. These bindings can be customized.

The candidate uses read-only UIA rather than synthesizing mark-mode/selection/copy keys. Escape is used only as a checked mutation after replacement text is ready, never as speculative selection cleanup.

Sources:
- https://learn.microsoft.com/en-us/windows/terminal/selection
- https://learn.microsoft.com/en-us/windows/terminal/customize-settings/actions
- https://github.com/microsoft/terminal/blob/main/src/cascadia/TerminalControl/TermControlAutomationPeer.cpp
- https://github.com/microsoft/terminal/blob/main/src/types/ScreenInfoUiaProviderBase.cpp
- https://github.com/microsoft/terminal/blob/main/src/cascadia/TerminalConnection/ConptyConnection.cpp
- https://learn.microsoft.com/en-us/powershell/module/psreadline/about/about_psreadline_functions

## Identity and safety limits

HWND/PID identifies the Terminal host, not an active shell. Titles can be changed/suppressed, and equal titles can survive pane switches. The implementation does not positively cache a shell from a title. Window/name/focus events only invalidate operations; mutation also requires fresh evidence.

The singleton process/tree + UIA topology + default-prompt checks are conservative candidate scope, not a general shell-to-pane authentication API. Default-terminal handoffs, transferred panes, a mixed/ambiguous process tree, nested programs, inaccessible UIA/elevation, multiple tabs/panes, unknown/custom/provider prompts, selection/mark mode, multiline/wrapped input, non-BMP characters, and a nonempty suffix after the caret are rejected. A caret before trailing editable blanks cannot be distinguished from screen padding; supported use requires the caret at the actual input end.

PowerShell requires its normal Windows-mode PSReadLine key bindings. The cloud cannot prove these bindings or the installed Terminal provider's behavior. Do not deploy based only on the synthetic tests.

## Window-condition process matching

The Host's existing `>>>` / `!>>>` matching checks titles and browser URLs; parenthesized expressions also support a full-process-name fallback. For a single unambiguous Windows Terminal session, that fallback additionally recognizes `cmd` for CMD and `powershell` for Windows PowerShell or pwsh. Existing `WindowsTerminal` rules still match the real host. Search process filters use the same aliases.

Shell matching reads only window-owned UIA topology and process ancestry, without reading commands, inspecting prompt text, or requiring Terminal to own keyboard focus. Each matching batch resolves a window once; a later batch resolves it again, and hotkey execution revalidation remains fresh. The real window/process context and the private script headers are unchanged. Ambiguous, nested, transferred or inaccessible sessions receive no shell alias. These aliases do not authorize input or bypass the separate live capture and mutation guards.

## Asynchronous completion contract

Each terminal completion gets a distinct bounded correlation ID and its own captured snapshot. The existing Node `inputTimingId`/input-result `tag` echo carries this ID without new runtime fields. It is operation correlation, not a credential or a grant of authority. The Host's normal authenticated transport/approval rules remain unchanged.

The current runtime validates the GUID:counter shape in `utils/f-message.js`, keeps it in AsyncLocalStorage, echoes it from `utils/input.js` input results and `utils/f-command.js` scriptSync. Host admission still rechecks the live target and command. A delayed A response cannot use a newer B snapshot. Retired IDs, missing IDs while terminal work is pending, invalidated targets and responses older than 15 seconds fail closed. The map is bounded to 32 pending records; expired/retired IDs retain their recognizable per-process prefix and cannot fall through to ordinary input.

One response transaction per completion is supported. Multi-response scripts, long-running callbacks, scripts using deletion/Enter/mouse operations, or an older runtime that does not echo the correlation ID need separate work. Existing nonterminal diagnostics continue normally; terminal correlation IDs do not create Host timing logs.

## CMD semantic audit

- `F.CommandContent`: separates classic `isCmd` from Windows Terminal host detection; terminal transport includes WT without pretending every pane is CMD.
- `ShiftSpace`: dedicated read/clear path; bypasses `__`, Ctrl+A screen capture, prompt stripping, screen clicks, repeated Backspace; ASCII marker arrows; guarded Tab/caret paths; no automatic Enter; preserves native shell undo.
- `MainWindow`: synthetic command capture returns exact UIA text, not clipboard history; queued paste gate; never uses editor Ctrl+Z retry/redo in WT.
- `CmdBeanHandler`: terminal preparation flags retained, request-bound queue admission, expanded-paste validation before clear, guards implicit Left/Space, skips implicit Tab/Enter, clipboard restoration on failed guarded input.
- `InputHook`: WT keeps native Enter and Ctrl+Z instead of title-keyed placeholder/undo interception.
- `ExeImpl`: WT read RPCs return `Ok=false` on ambiguous capture, without fake selection/copy success.
- `TaskThread`: title/foreground/focus/destroy events invalidate rather than infer shell identity.

Intentionally unchanged: launching cmd.exe/ComSpec/PowerShell, security checks for executable paths, close-window commands, process categories/icons, and classic CMD auto-close logic. Expanding those to an entire Windows Terminal host could close other shells/tabs.

## Checks and required Windows acceptance

Cloud checks:

- `../fast-core/tests/host/tools/check-windows-terminal.ps1` executes the production policy and transaction code using synthetic snapshots/keyboard effects. It never reads or drives a real terminal.
- `../fast-core/tests/host/tools/check-search-title-context.ps1` covers the production title/process matcher, CMD/PowerShell aliases, exclusions, batch-local reuse and the existing browser/domain context rules. It is included in the private Debug regression entry.
- The full local Host Debug build compiles the production adapter against installed .NET Framework 4.8 UIA/WPF references; the separate cloud net48 compilation was only a preliminary check.

On the local PC, follow the current repository instructions and preserve existing user changes/installation. Build `build.ps1 -Configuration Debug` and run the required matching private Host/Core/runtime regressions. Use isolated synthetic commands and no real user command data.

Acceptance matrix:

1. Baseline standalone CMD, existing editor, Xshell/WezTerm behavior unchanged.
2. Terminal default CMD, Windows PowerShell and pwsh, separately: UIA class/PID, one tab/pane enumeration (including a hidden tab strip with zero exposed `TabItem` elements), process ancestry, degenerate range, default prompt and empty-line handling. Confirm the ordinary path is actually recognized.
3. Exact single-line command capture, Chinese/BMP Unicode, leading/trailing spaces. Observe clipboard text/image/file-list preservation. No mouse motion or focus stealing during capture.
4. A valid expansion clears once only when the actual replacement is ready; verify both zero-length and ASCII-space-padded UIA clear results. No match, empty result, copy-only, invalid/multiline result, denied operation, timeout and remapped Esc do not replace the original. Nonblank edits during clear and non-ASCII whitespace still reject replacement. Confirm no automatic Enter.
5. Switch to another window, another pane/tab, equal-title shell, rename title, close/recreate shell, or edit input before reply. Test A then B with A returning late, duplicate replies and lost correlation. No stale clear, paste or key injection.
6. CMD/PS mark selection, custom prompt, PSReadLine custom edit mode, nested cmd/pwsh/python/ssh/WSL, default-terminal takeover and transferred panes. Unsupported cases preserve input and produce a bounded failure.
7. Delayed clipboard copy then focus change before paste must restore the saved manual clipboard. Verify template marker/caret behavior and the explicitly unsupported midline cases before broadening scope.
8. Matching Node runtime preserves correlation with diagnostic timing disabled. Multi-output/alternative-selection flows are not accepted until separately verified or extended.

If actual UIA topology or the process tree does not meet these conditions, correct the narrow detector from observed evidence or leave the case unsupported. Do not enable a title-only destructive fallback.
