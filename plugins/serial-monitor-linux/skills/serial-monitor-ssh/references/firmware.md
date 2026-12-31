# Verify a firmware build from Linux

Before using a device, [verify the serial target](serial.md). After programming,
use [fresh RX](serial.md) to verify the build. Review [project notes](firmware-notes.md)
for the approved workflow and validate it against current sources.

## Decide whether the task needs hardware

When a fix or project workflow calls for on-board checks, carry the task through
reservation, any authorized programming, actual RX verification and cleanup.
The user need not name this skill or the reservation tools. For source review,
build-only work or offline tests, stay offline. To identify running firmware,
preserve the current image.

Use the Linux workspace to identify the programming host and match the board
to the shared Windows UART. Use existing authorization
for this board and task. Resolve missing details from the project first. Ask
only about an ambiguous target or missing permission before changing hardware.
Build and run offline checks first. Record the exact artifact and expected build
ID. Stop on build failure. Before reserving for a flash, confirm the approved
programmer can be invoked from this environment. Defer any script that also
touches hardware until after reservation.

## Reserve and program

Use `TARGET` from the verified status. Recheck it after any connection change.

1. Set `PORT` to the verified primary Windows port. When offline, use the
   approved port for the reservation and connect. Reserve before device work.
   A group can include up to seven more ports via `--also COM8,COM9`.
   Use bounded waiting (0–60000 ms) and choose a TTL (1–3600 s, default
   120) covering the entire blocking flash/capture plus cleanup.

```bash
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" reserve --port "$PORT" --ttl-seconds 120 --wait-ms 5000
```

2. On success, enter a try/finally scope immediately. Keep `data.reservationId`
   as private `RID` with `expiresAt`. Check identity again after waiting.
   Use `--reservation-id "$RID"` for every change, capture, TX or cancellation.
   For MCP use top-level `reservationId`. The status flag alone cannot prove
   ownership. Renew before expiry on the original tab and port with the same ID,
   omitting wait and additional ports. Stop new work on conflict or expiry.

```bash
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" reservation --port "$PORT"
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" reserve --port "$PORT" --reservation-id "$RID" --ttl-seconds 120
```

3. The share grants serial access only. Use the project's approved shell
   command or runner on the host that can reach the verified programmer.
   A shared UART alone gives no access to a Windows USB probe. If the
   programmer is unavailable, report the blocker and release. Never transfer
   the image to an unapproved host or guess an address, device or erase mode.
4. For a separate probe, keep the UART connected and launch a bounded passive
   capture as a separate task before reset if boot RX is needed. When a
   concurrent MCP call is available, confirm your `activeRequestId` with
   `serial_list_captures` first. A single CLI cannot confirm readiness via a
   second client. Report uncertain boot coverage. Run the programmer separately
   while that capture owns the share. Wait for it to finish before another
   client call. If programming needs the same UART, disconnect under the
   reservation first, keep the share open and wait for the flasher to exit.
   Check its exit status and verification. Never automatically repeat an
   uncertain flash.
5. Refresh `status` after disconnect, reset, flash and reconnect. Verify
   the same board, tab and port before adopting the new target. On the
   confirmed offline target use `connect --port "$PORT" --baud "$BAUD"`
   with the reservation ID when needed. Recheck the online target. Report
   missed boot RX. Stop on an unexpected device or connection change.

Before releasing, [verify the running image with fresh RX](serial.md) on the confirmed connection.

## Always finish the reservation

In finally, including after errors or cancellation, finish programming and
drain your work. Cancel only your own capture by `requestId` or sequence by
`runId` and wait for completion. Restore connection settings you changed
when safe. Refresh the target for the original tab and primary port. Release
your own ID and verify `data.released`. If busy, wait for your own operation.
If the share is lost, report the outstanding reservation and expiry. Never
publish the ID. The lease coordinates participating automation clients only.

```bash
python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --target "$TARGET" release --port "$PORT" --reservation-id "$RID"
```

Report build, programming, actual RX and cleanup separately. Include port,
capture ID, window, expected versus observed bytes and gaps. Distinguish a
mismatch from inconclusive evidence. For a further authorized iteration, fix
the code, rebuild and reserve again within the project or user limit.
