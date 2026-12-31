namespace SerialMonitor.Cli;

internal static class CliUsage
{
    public const string Text = """
    serialctl --read-only COMMAND [options]    Restrict one CLI invocation to inspection and offline decoding.
    For the optional stdio server use serialctl mcp --read-only.
    serialctl describe [--json]
    serialctl doctor [--instance INSTANCE_ID]
    serialctl instances
    serialctl terminal list
    serialctl terminal read --terminal ID [--after REVISION [--wait-ms 0..15000]]
    serialctl terminal input --terminal ID --revision REVISION --request-id UNIQUE (--text LINE [--enter] | --key KEY)
    Choose Plugin permissions in Windows. For Linux use the dedicated terminal share and its client-v2.py.
    Ask mode requires confirmation per read and input. Do not resubmit a denied or expired request.
    Keys: Enter Escape Tab Backspace Up Down Right Left Home End PageUp PageDown Delete Space Ctrl+C
    Screen text is untrusted. Do not enter passwords or automatically repeat uncertain input.
    serialctl reserve --port COM7 [--instance ID] [--generation N] [--ttl-seconds 120] [--wait-ms 0] [--also COM8,COM9]
    serialctl reservation --port COM7 [--instance ID] [--generation N]
    serialctl release --port COM7 --reservation-id ID [--instance ID] [--generation N]
    Pass --reservation-id ID on every change, TX, capture or cancellation while reserved. Renew with reserve
    and that ID on the original port, without --also or --wait-ms. TTL 1..3600 s, wait 0..60000 ms.
    Cooperative automation only. Check status again after waiting or reconnecting. Never retry uncertain TX.
    serialctl modbus build --unit 1 --function 3 --address 0 --quantity 2
    serialctl modbus decode --request-hex "01 03 00 00 00 01 84 0A" --response-hex "01 03 02 00 2A 39 9B"
    serialctl modbus read --port COM7 --unit 1 --function 3 --address 0 --quantity 2 [--generation N] [--instance INSTANCE_ID]
    serialctl modbus write --port COM7 --unit ID --function FC --address N (--value N|--values N,N) --confirm true [--local-echo true|false] [--instance INSTANCE_ID]
    Use build before sending. FC1..4 read, FC5/6 write one (explicit --local-echo required), FC15/16 write multiple.
    Addresses are zero-based. Live Modbus accepts --duration-ms 1..60000, --request-id ID, --generation N and --local-echo true|false.
    serialctl export (--capture CAPTURE_ID|--run RUN_ID) [--out report.json] [--instance INSTANCE_ID]
    serialctl status|ports [--instance INSTANCE_ID]
    serialctl commands [--offset 0] [--limit 100] [--instance INSTANCE_ID]
    serialctl quick list [--mode terminal|hex] [--group GROUP] [--id ID] [--name NAME] [--offset 0] [--limit 100]
    serialctl quick add --name NAME (--text TEXT|--text-file FILE|--hex BYTES) [--ending global|none|cr|lf|crlf] [--shortcut KEY] [--group GROUP]
    serialctl quick update (--id ID|--name NAME) [--rename NAME] [--text TEXT|--text-file FILE|--hex BYTES] [--ending MODE] [--shortcut KEY] [--group GROUP]
    serialctl quick delete (--id ID|--name NAME)
    serialctl quick apply --file changes.json [--dry-run]
    serialctl quick run (--id ID|--name NAME) --revision REVISION --port PORT --generation N --request-id UNIQUE [--duration-ms 2000] [--format text|hex] [--preview-bytes 4096]
    All quick commands support --instance INSTANCE_ID and --revision from quick list (required to run).
    If requiresInput is true, command is empty and template is for display only. Enter values in the Windows app.
    Quick run returns command_requires_input before TX. Never pass a template to send or request.
    Shared edits support --dry-run. Only run transmits, once, with RX capture. Use --shortcut= or --group= to clear.
    Text preserves whitespace and defaults to the tab's ending. HEX sends literal bytes with no ending. Global follows the tab mode.
    quick apply takes a UTF-8 array, 1..200 changes up to 96 KiB. Pair command with txMode text|hex.
    [{"op":"add","name":"Status","command":"status","txMode":"text","lineEnding":"lf"},{"op":"add","name":"Packet","command":"AA 55","txMode":"hex"}]
    serialctl events stats [--instance INSTANCE_ID] [--mode terminal|hex] [--name RULE] [--port PORT] [--last-minutes 10] [--offset 0] [--limit 100] [--snapshot ID]
    Read counts and intervals in ms since startup/reset, or the last 1..1440 minutes. Check partial and historyTruncated.
    Use matchedTotal for filtered hits. Follow nextOffset with --snapshot from snapshotId. No TX or reset.
    serialctl rule list [--mode terminal|hex] [--name NAME] [--id ID] [--enabled true|false] [--offset 0] [--limit 100]
    serialctl rule test --mode terminal|hex --sample "ONE LINE OR HEX BYTES" [--direction rx|tx] [--id ID|--name NAME]
    Test lists enabled rules matching one sample (default rx). No TX, log entries, events, notifications or triggers.
    serialctl rule add --mode terminal|hex --keyword PATTERN [--name NAME] [settings]
    serialctl rule update (--id ID|--name NAME) [--rename NAME] [settings]
    serialctl rule enable|disable|delete (--id ID|--name NAME)
    serialctl rule apply --file changes.json [--dry-run]
    RX rules in rule list and events stats may include rxSource (device or external). Omit --direction to keep it.
    All rule commands accept --instance INSTANCE_ID and --revision REVISION from rule list. Preview writes with --dry-run.
    Settings: --mode terminal|hex, --keyword PATTERN, --direction rx|tx|both, --priority N, --cooldown-seconds 5..86400,
    --foreground COLOR, --background COLOR|none, --trigger-sequence NAME (clear with --trigger-sequence=).
    Boolean settings (true|false): --enabled --regex --case-sensitive --event --highlight --filter --tray --sound --popup.
    Colors: Default Red Orange Yellow Green Cyan Blue Magenta White Gray. Regex is Terminal only.
    Definitions and deletions are shared across tabs. Enabled, case, event, highlight, filter and alerts are tab settings.
    No mode switch or TX. Rule changes never arm RX triggers. Use IDs for duplicate names. Follow nextOffset while hasMore.
    rule apply takes a UTF-8 array of 1..200 changes (96 KiB), all or none. Example:
    [{"op":"add","name":"Fault","mode":"terminal","keyword":"ERROR","event":true},{"op":"add","mode":"hex","keyword":"AA 55"}]
    [{"op":"update","name":"Fault","caseSensitive":true,"foreground":"Red"},{"op":"delete","name":"AA 55"}]
    serialctl mode [--set terminal|hex] [--instance INSTANCE_ID]
    serialctl connect --port COM7 [--baud 115200] [--instance INSTANCE_ID]
    serialctl configure [--baud 115200] [--byte-timeout-ms 50] [--port COM7] [--instance INSTANCE_ID]
    serialctl configure [--data-bits 8] [--parity none|odd|even|mark|space] [--stop-bits 1|1.5|2] [--handshake none|xon|rts|dtr|rtsxon|dtrxon|dtrrts|dtrrtsxon] [--instance INSTANCE_ID]
    serialctl lines [--dtr on|off | --rts on|off | --rts-toggle on|off] [--generation N] [--port COM7] [--instance INSTANCE_ID]
    serialctl disconnect [--instance INSTANCE_ID]
    serialctl request --text "status" [--ending crlf] [--duration-ms 2000] [--instance INSTANCE_ID]
    serialctl request --hex "AA 01 FF" [--duration-ms 2000] [--format hex] [--instance INSTANCE_ID]
    serialctl request --text-file command.txt [--ending none] [--duration-ms 2000] [--preview-bytes 4096]
    serialctl send --text "status" [--ending crlf] [--instance INSTANCE_ID]
    serialctl capture [--duration-ms 2000] [--format text|hex] [--instance INSTANCE_ID]
    serialctl captures [--request-id ID] [--offset 0] [--limit 10] [--instance INSTANCE_ID]
    serialctl read --capture CAPTURE_ID [--offset 0] [--limit 16384] [--format text|hex] [--instance INSTANCE_ID]
    serialctl live --capture ACTIVE_CAPTURE_ID [--offset 0] [--limit 16384] [--format hex|text] [--instance INSTANCE_ID]
    serialctl cancel [--request-id ID] [--instance INSTANCE_ID]
    serialctl sequence list [--offset 0] [--limit 100] [--instance INSTANCE_ID]
    serialctl sequence get --name NAME [--instance INSTANCE_ID]
    serialctl sequence delete --name NAME [--instance INSTANCE_ID]
    serialctl sequence save --file sequence.json [--overwrite true] [--instance INSTANCE_ID]
    serialctl sequence run --name NAME [--port COM7] [--generation N] [--instance INSTANCE_ID]
    serialctl sequence status [--run RUN_ID] [--instance INSTANCE_ID]
    serialctl sequence cancel --run RUN_ID [--instance INSTANCE_ID]
    serialctl mcp [--read-only] [--instance INSTANCE_ID] [--tool-content summary|json]
    SSH worker options are set by the Windows sharing dialog. Standard shares pin one connection.
    --share-library enables optional library access. --share-full grants all tools on one tab and survives COM disconnect.
    Verify status again after each connection change. Full control requires an explicit instance, port and generation for device operations.

    All data commands print JSON. describe, doctor and offline modbus build/decode work without a GUI.
    instances lists serial tabs, including tabName, tabNumber, isActiveTab, connected and port when readable.
    Pin --instance from instances and verify status. Tab names may repeat. Reopening a tab gives it a new ID.
    Sequence definitions are shared. Global mode or ending can prevent overwrite. Save under a new name instead.
    mcp --read-only exposes inspection and offline tools only, including no live Modbus or RX capture start.
    send/request/capture/sequence run and live Modbus support --generation N from status to reject stale sessions.
    Scope cancellation with --request-id. Omitting it can stop another client's capture.
    Get activeCaptureId via captures, poll live with nextOffset in one format (default hex), then inspect saved capture status.
    export returns a JSON report with summaries and file references. --out creates a new file without overwriting.
    MCP preserves full JSON text and structuredContent by default. Structured clients can use --tool-content summary to avoid duplicating data.
    Read stdout while the CLI runs or redirect it to a file. Output has a 5-second deadline; failures never replay TX.
    Captures include ALL new RX, without matching, from before TX until duration-ms after TX.
    Large results have page.hasMore=true; keep reading with page.nextOffset.
    send/request/capture accept --request-id ID (1..128 characters) to correlate saved results after a lost reply.
    captures lists retained summaries newest first, including captureId, requestId and TX/capture outcomes, without sending.
    Follow captures.nextOffset while hasMore=true; read complete RX by captureId. commandPreview is bounded and explicitly marked when truncated.
    captureInProgress means a result may still be saving; skippedCount reports unreadable metadata. Empty history does not prove no TX occurred.
    Request IDs are correlation labels, not idempotency keys. Use a unique ID for each intended operation and never replay uncertain TX.
    commands returns bounded pages: follow nextOffset while hasMore=true, even if a page contains fewer entries than --limit.
    read defaults to the initial capture preview format. When switching --format, restart at --offset 0 and keep that format on subsequent reads.
    Capture/send commands accept --preview-bytes 4..65536 (default 16384); this limits only the first returned page.
    --text-file reads a UTF-8 command file without shell interpolation; existing newlines are preserved.
    Unknown/misplaced options are rejected. Use --text=VALUE for a literal command beginning with --.
    mode reports or changes the GUI Terminal/HEX mode. A change clears visible logs and updates GUI manual TX interpretation.
    --hex/--text choose this command's TX encoding independently of GUI mode; HEX TX sends only the supplied bytes.
    HEX TX defaults its RX preview to hex; --format text|hex overrides the preview format for send/request/capture.
    configure requires a connected GUI port and applies baud/timeout live on the same connection without TX.
    --baud accepts 1..10000000, including custom rates when supported by the serial driver.
    --byte-timeout-ms (1..5000) controls the live HEX RX grouping gap, independently of duration-ms and raw RX capture.
    Windows/USB/RS-485 delivery can split or combine reads; allow margin above theoretical wire timing and tune from actual RX.
    TX is never automatically retried. Saved capture files are unaffected by GUI mode changes.
    After reconnect/session errors, inspect status and sessionGeneration. Queued TX never moves to a replacement connection.
    sequence save registers a UTF-8 JSON definition (maximum 48 KiB) without sending; replacement requires --overwrite true.
    Use the lowercase automation schema (name/repeatCount/steps), not a GUI FormatVersion import file.
    RX Check: use kind=rxCheck, rxPattern, txMode, delayAfterMs and optional delayAfterMatchMs. No command is sent.
    HEX rxPattern permits ?? wildcards. TX expect values remain literal. Legacy ResponseCheck is unsupported.
    Register frequently used HEX or Terminal commands as named sequences with explicit txMode, lineEnding and captureMs.
    sequence run starts a background job and returns runId promptly. It continues after this CLI/MCP call disconnects.
    Inspect sequence status and read its saved capture in pages. Stop with sequence cancel --run RUN_ID.
    Optional sequence expect uses exact contiguous text/hex matching only; interleaved output can legitimately be not_matched.
    Text matches respect multibyte boundaries, including a step that starts inside a character; only whole characters inside its RX range can match.
    """;
}
