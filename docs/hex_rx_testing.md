# HEX RX idle-gap framing tests

HEX RX packet boundaries are variable-length and timeout-only. Tests must never
assume an 11-byte packet, a header, a delimiter, or a baud-specific timeout.

## Current application transport (verified 2026-09-11)

MainViewModel connection and reconnection use `CreateLiveModeReceiveOptions`,
which sets `UseNativeIdleTimeout = false` to support live Terminal/HEX switching
without reopening the port. The active application path therefore uses immediate
transport draining and LogPipeline's receive-timestamp idle grouping. The native
idle behavior documented below is conditional on explicitly enabling that service
option; passing its tests does not prove the application enables native idle.

Preserve the timeout/framing code when improving HEX UI performance. In particular,
do not lower the timeout or change partial-output timing to hide rendering delays.

`LogPipelineLiveTimeoutTests` additionally checks that an open source flushes on
idle, shortening wakes the existing wait and uses elapsed receive time, and
lengthening cancels the previous deadline while preserving pending bytes. These
wall-clock tests allow generous completion deadlines and 2ms of early timer
tolerance, as millisecond-scale rounding is acceptable for this application.
They do not certify physical UART timing.

Review finding: repeated 200ms open-source idle samples reproduced a group closing
at 199.0932ms. This difference is accepted by the user and is not a blocking issue.
Production timeout code was left unchanged. Additional tests cover rapid repeated
configuration, empty-source updates, fresh-byte deadline renewal, and mode changes
with pending bytes. See `timeout_application_review.md` for the separate findings
about reconnect snapshots and same-value Set application.

## Automated tests

Run both maintained test projects:

```powershell
dotnet test SerialMonitor.Core.Tests\SerialMonitor.Core.Tests.csproj -c Release
dotnet test SerialMonitor.WinUI.Tests\SerialMonitor.WinUI.Tests.csproj -c Release -p:Platform=x64
```

`SerialMonitor.Core.Tests` verifies:

- the configured timeout is used unchanged;
- boundaries are created at `gap >= timeout`;
- variable packet sizes from 1 byte through hundreds of kilobytes;
- delayed application transport chunks below the configured timeout, without
  treating those synthetic chunks as physical UART idle inside a packet;
- deterministic 1,000-packet randomized scenarios;
- serial frame-time recommendations without automatically applying them.

`SerialMonitor.WinUI.Tests` verifies:

- real `LogPipeline` grouping and output terminators;
- native idle boundaries survive parser backlog. A full read and its short
  tail can belong to the same logical group.
- byte conservation through pipeline input, HEX acceptance, and HEX emission;
- packets larger than the 64 KiB streaming segment remain one logical line;
- interval reads use the requested inter-byte timeout when enabled;
- terminal mode retains immediate transport draining;
- a driver line-status error prevents the associated short native completion
  from being treated as proven idle;
- HEX text remains an exact byte representation even if the saved terminal
  character encoding is UTF-8, CP949, or ASCII;
- while the app is in HEX mode, only HEX event/highlight/filter rules are active;
  decoded text is retained internally but Terminal rules are deliberately skipped;
- binary input in HEX mode does not raise a character-decoding warning. The
  internal text uses `?` for invalid characters. Terminal mode still reports
  decoding errors, including after a live mode change;
- HEX event, highlight and filter checks search the current bytes directly.
  Only the ends of adjacent segments are needed to check a split pattern.
  Event evidence includes earlier bytes when a match spans that boundary;
- bounded bridge queues apply backpressure and preserve order instead of
  dropping writes when temporarily full.

## Native-boundary implementation invariant

Win32SerialTransport records the completion time of each ReadFile. The live
Terminal/HEX switching path uses immediate draining (up to 64 KiB). For native
interval reads, request at most half the configured interval or 50 ms of data
at 12 bits per character, with a minimum of one byte. Recalculate the length
after waiting for data so a live baud change takes effect on the next read.

A full request does not establish an idle boundary. A short interval read
without a line error can close a HEX group immediately. If the next read has
already begun inside the idle interval, the parser and grouped bridge writer
compare that first observation with the previous completion. The bridge still
limits each group to 100 ms or 1 MiB.
This is host timing. Use a physical analyzer to measure gaps on the wire.

The parser owns the pooled ReceivedByteChunk until Dispose. Read its Memory
only within that lifetime. Raw observers receive independent snapshots and
may retain them. The dedicated serial worker never performs file or UI work.

With native idle enabled, one reader continues sampling the port while a
separate worker publishes completed reads in order. The queue holds up to
16 pooled chunks (at most 1 MiB), plus one in progress on each side. Each
full read keeps its own observation of the next read. A slow subscriber
can delay publication without changing those timestamps. An exclusive
request/response session drains earlier work and uses synchronous delivery
to preserve Modbus response ordering. Immediate reads keep the original path.

`NativeIntervalDeliveryTests.SlowSubscriberPreservesShortTailAndRealIdle`
exercises COM4/COM5 with a blocked subscriber. The test checks a short tail
after a full read, another group after genuine idle, and a full read ending
without an immediate tail. Check both group boundaries and all payload bytes.
If the queue fills or the actual reader is descheduled, several arrivals can
still reach the driver without a read in progress. Host software cannot infer
their individual arrival times from a single queue-depth sample.

## Hardware acceptance matrix

Use a hardware transmitter with stable timing. A Windows sender is not suitable
as the timing reference for millisecond gaps. Capture the same line with the
packet analyzer and record the adapter model and driver version.

The device packets in this acceptance matrix must transmit every byte
continuously. No intentional idle is inserted inside a packet; all listed idle
times are strictly between complete packets.

| Baud | Packet lengths | On-wire packet bytes | Inter-packet idle | Minimum packets |
| --- | --- | --- | --- | ---: |
| 9600 | fixed 11 B | continuous | 4 ms | 10,000 |
| 9600 | random 1-255 B | continuous | 2/3/4/5/10 ms | 10,000 per gap |
| 9600 | random 1-4096 B | continuous | 20/50/100/500 ms | 10,000 per gap |
| 38400 | fixed 11 B | continuous | 4 ms | 10,000 |
| 38400 | random 1-255 B | continuous | 1/2/3/4/5/10 ms | 10,000 per gap |
| 38400 | random 1-4096 B | continuous | 20/50/100/500 ms | 10,000 per gap |
| both | random 1-255 B | continuous; framing-error run | 4/10 ms | 10,000 |

For every run, choose the profile timeout above the largest observed host-side
delivery gap inside the desired group and below the smallest preserved gap
between groups. The continuous UART character arrival interval is only a lower
bound: 9600 8N1 is about 1.042 ms per byte, but that alone does not justify a 2 ms
application timeout for a 4 ms on-wire packet gap. USB buffering and driver/read
thread delays can change or erase those gaps before the application observes
them. If the two host-side ranges overlap, timeout-only grouping cannot reliably
recover every on-wire packet boundary. See `hex_timeout_usb_review.md` for the
20/40 ms delivery simulation and the CNV485U driver investigation.

## Acceptance criteria

- Analyzer packet count equals HEX logical-line count when no serial errors are
  reported.
- Analyzer byte count equals SerialService RX bytes and LogPipeline processed
  bytes.
- `HEX accepted - HEX emitted - HEX pending` remains zero.
- `Frame` and `Parity` errors are recorded but never directly force a boundary.
- The last driver signal records nearby RX byte/chunk counters so analyzer
  captures can be correlated without interpreting the payload.
- An Overrun (CE_OVERRUN or CE_RXOVER) indicates loss. It ends parser and
  rule continuity before the next chunk. RXOver is a separate
  pressure warning. The transport checks the available receive-queue size
  against its reported capacity or uses EV_RX80FULL when capacity is unknown.
  Warnings are limited to one per second per port. They do not invalidate
  captures, sequence checks or Modbus responses by themselves.
- No RX, file, or UI drop counters increase.
- No background exception is reported.

## Known physical limit

The analyzer observes the UART line. A USB-UART adapter may combine several UART
bursts before Windows receives them. If the adapter/driver does not preserve an
idle gap, software cannot reconstruct that lost timing. Always repeat a failed
case with the adapter model and driver version recorded.

## Raw bridge acceptance

Test both directions with pseudo-random binary payloads containing every byte
value, especially `00`, `7F`, `80`, `FE`, and `FF`. Compare SHA-256 hashes and
byte counts at both endpoints. Run once at a steady rate and once in bursts
large enough to create queue pressure. During an active run:

- source and destination byte streams must be identical and ordered;
- bridge dropped chunk/byte counters must remain zero;
- queue pressure may delay the serial receive worker but must not silently
  replace or discard an accepted bridge chunk;
- UI/parser drops in raw-bridge-priority mode do not imply a bridge-byte drop;
  the bridge's own counters are authoritative.
