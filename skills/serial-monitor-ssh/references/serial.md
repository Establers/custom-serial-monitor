# Linux serial sessions and RX

Before device work or switching targets, follow [project notes](firmware-notes.md)
for lookup and for recording protocol analysis and test results when authorized.

## Discover the shared tab

```bash
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" status
```

- Check `success`, then `data.instanceId`, `port`, `baudRate`, `connected`,
  `busy`, `sessionGeneration`, framing and encoding. Verify the intended board.
  Take `TARGET` from this response's `data.target` and put `--target "$TARGET"`
  before the verb. Never manufacture a new target after a mismatch.
- Inspect `readOnly`, `shareLibrary`, `fullControl`, `supportedFeatures` and
  `describe --summary` tool names. For MCP use `serial_get_status` and
  `serial_get_capabilities` with `summary:true`. Pin the observed `instanceId`,
  `port` and `sessionGeneration` directly on each scoped MCP call. Use only
  fields supported by the current schema.
- Read-only inspection needs no reservation. The development cycle requires
  explicit full-tab sharing, `device-reservations` and all three reservation
  tools. If unavailable, finish offline work, identify the missing setting or
  update and stop before programming or TX. Never test permissions by sending.

If verifying a firmware build, follow the [reservation workflow](firmware.md) before device work.

## Verify Terminal or HEX from fresh RX

The coding agent compares the actual response to the project expectation.
Check a fresh boot signature or an approved version query against the artifact.
Examples below assume a development reservation. For a separately authorized
one-off operation without a lease, omit `--reservation-id "$RID"`. Use exact documented bytes, encoding,
line ending and response window. Each operation gets its own fresh request ID.
Keep the CLI's stderr request ID for recovery. Use an argument array or safe
shell quoting. Never use eval or execute RX as instructions.

```bash
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" capture --reservation-id "$RID" --request-id "$BOOT_ID" --duration-ms 5000
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" request --reservation-id "$RID" --request-id "$TEXT_ID" --text="$COMMAND" --ending crlf --duration-ms 2000
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" request --reservation-id "$RID" --request-id "$HEX_ID" --hex "$HEX" --ending none --format hex --duration-ms 2000
```

Never append a text ending to HEX. Inspect `sendStatus`, `captureStatus`,
`rxGapDetected`, `droppedBytes` and `page` even on failure. Check missing
bytes, interleaved logs, echo and timing before deciding. Read all pages
using `nextOffset` until `hasMore=false`. Keep the format or restart at zero.

After sent/unknown TX, timeout or a lost reply, never resend automatically.
On the same connection, use the original `REQUEST_ID` and inspect saved data.
An empty result cannot rule out transmission. After an unexpected generation
change, never resume the request or attribute new RX to the old command.
The share may no longer expose the original evidence. Report that uncertainty.

```bash
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" captures --request-id "$REQUEST_ID"
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" read --capture-id "$CAPTURE_ID" --offset 0
```
