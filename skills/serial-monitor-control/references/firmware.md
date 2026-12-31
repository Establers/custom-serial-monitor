# Verify a firmware build on Windows

Before using a device, [verify the serial target](serial.md). After programming,
use [fresh RX](serial.md) to verify the build. Review [project notes](firmware-notes.md)
for the approved workflow and validate it against current sources.

## When a firmware project needs the board

Apply this workflow when the task or the project's development instructions call
for on-board verification, even if the user never names Serial Monitor or a COM
port. The coding agent runs the project tools and decides whether the change
works. Serial Monitor coordinates access and supplies TX/RX evidence.

- For a source review, build-only task or offline test, stay offline. An inspection
  of the currently running firmware must preserve that firmware.
- Use the verified project workflow, matching UART and probe, allowed test
  command and expected reply.
  Reuse established project instructions and authorization without asking again.
  If the target or authorization is unclear, finish offline work and ask only
  for the missing decision before changing the device.
- Build and run relevant offline checks first. Record the exact artifact and
  expected build ID. If a script also resets, flashes or opens a port, defer that
  script until the device has been reserved. Stop on build failure.

## Reserve, flash, verify and release

1. **Reserve before device work.** For a development cycle, check GUI support
   for `device-reservations` and the three tools below. Check the matching CLI
   if the host omits tools. Respect read-only access. If reservation support is
   missing, report the gap and stop before flashing or sending. Status-only
   inspection needs no reservation.
2. Call `serial_reserve` with the pinned `instanceId`, primary `port` and current
   `sessionGeneration`. Use `additionalPorts` for other required serial ports.
   Choose a bounded `waitMs` (0–60000) and `ttlSeconds` (1–3600, default 120)
   long enough for programming, boot and cleanup. Only acquisition may wait.
   Verify success and retain the private `data.reservationId` and `expiresAt`.
3. **Enter a try/finally scope immediately after acquisition.** Recheck the
   board and probe after waiting. `serial_reservation_status` is informational.
   A reserved flag alone cannot establish ownership. Pass the same
   top-level `reservationId` on every change, capture, TX and cancellation.
   Renew on the original tab and primary port before expiry via `serial_reserve`
   with that ID and a TTL, omitting wait and additional ports. On a conflict or
   stale ID, stop new work. Other programs and manual actions are independent.
4. **Flash only when authorized.** Match the programmer to the board behind the
   UART. Use the project's existing shell command with the exact artifact and
   target. Check exit status and programmer verification. Do not guess addresses,
   erase settings or repeat an uncertain flash. If a separate probe leaves UART
   usable and boot evidence matters, launch the blocking passive capture as a
   separate task. Confirm your `activeRequestId` with `serial_list_captures`
   before reset. Await the capture before sending. If the flasher needs the
   same COM port, disconnect that port under
   the reservation first, wait for the flasher to exit, then reconnect with
   verified settings. Never hold two COM handles. Report missed boot bytes.
   A reservation coordinates participating automation clients only. It cannot
   grant permission to program a device or lock an external flashing tool.
5. **Verify the running build.** Refresh status and pin the verified connection
   after reset or reconnect. Compare fresh boot RX with the artifact. If more
   evidence is needed and no prior TX is uncertain, send an authorized,
   documented version query once, following the [serial guide](serial.md).
   Compare actual bytes and timing with the expected
   result. Distinguish a mismatch from incomplete evidence. Stop if the target
   changes or programming is uncertain.
6. **Finally, even on failure or cancellation**, let the flasher exit and finish
   or cancel only your own capture/run. Wait for completion. Restore connection
   state you changed when safe. Call `serial_release` on the original tab and
   primary port with your ID and refreshed generation. Check `data.released`.
   If busy, drain your work first. If unreachable, report the outstanding lease
   and expiry. Never release someone else's reservation or publish the ID.

For another authorized iteration, use the evidence to revise code, rebuild and
reserve again. Stop at the requested outcome or project limit. Report build,
flash, board response and cleanup separately. See [CLI examples](cli.md#device-reservations).
