# Terminal control implementation plan

**Goal** — Run the list, read, input and observe loop on an explicitly shared, already running terminal.

**Architecture** — Keep the terminal registry separate from serial discovery. The Windows CLI and local MCP share validation, the existing current-user pipe host, a revocable per-session grant and the existing ConPTY writer. Read xterm cells on demand and check a fresh revision at the write boundary.

**Tech stack** — .NET 11, WinUI 3, WebView2, xterm.js, ConPTY, JSON over named pipes and stdio MCP.

**Spec** — [Approved terminal design](../specs/2026-12-31-terminal-control-design.md)

## Global constraints

- Off at startup and after restart. Window permissions cap per-tab permissions. No Windows terminal operations on shared serial MCP or the Linux serial relay.
- No automatic launch by the terminal API, serial TX, automatic retry, new dependencies or plugin version change.
- Run builds, tests and GUI captures in the configured build workspace. Keep one verified task commit.

## Review focus

Check two simultaneous writers, revocation while queued, manual typing or scrolling during a read, selection changes represented solely by inverse video, and CLI exit back to an ordinary prompt.

### 1. Windows contract and clients

- [x] Add contract tests under `SerialMonitor.Core.Tests` for tool discovery, local read-only and scoped denial. Verify the existing version has no such tools.
- [x] Implement `TerminalProtocol.Validate(string, JsonElement)` in Core. Define `terminal_list`, `terminal_read` and `terminal_input`. Input requires a pinned terminal ID, revision, request ID and either one text line or one key.
- [x] Map `serialctl terminal` and `serial_terminal_*` through `CliTerminal`, `AutomationToolRouter`, `StdioMcpServer` and `ControlCapabilities`. Reject shared calls before discovery.

### 2. Permission and terminal interaction

- [x] Test the grant, queue and stale revision rules in `SerialMonitor.WinUI.Tests`. Use two attempts against one revision and deny the second.
- [x] Wire `LocalTerminalTab` to the window policy, a per-grant `AutomationPipeHost` and a visible permission control. Revoke before teardown and on restrictions.
- [x] Read the live grid, cursor, scroll state, application cursor mode and bounded style ranges through `TerminalSurface` and the bundled xterm document. Guard queued input inside `LocalTerminalSession`.
- [x] Extend native checks to drive an isolated CLI with the built serialctl and MCP. Check unknown help, menu selection, user override and revoked access.

### 3. Compatibility and delivery

- [x] Update Windows and Linux guidance, the SSH skill predecessor hash and compatibility matrix. Sync both plugin trees with `scripts/package_agent_plugin.ps1 -SyncOnly`.
- [x] Run Release build, solution tests, native terminal and SSH regressions, plugin tests and Linux smoke tests. Confirm no cross-target access, inspect screenshots and review the diff independently.
- [x] Commit only the reviewed feature and verify the committed tree.
