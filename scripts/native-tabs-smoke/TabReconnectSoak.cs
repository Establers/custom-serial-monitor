using System.Diagnostics;
using System.Text.Json;

public static partial class StartupHook
{
    // The regular soak keeps all connections open. This variant disconnects
    // during numbered RX, including when the tab is not the selected one.
    private sealed class ReconnectSoak(SoakTab[] tabs)
    {
        private readonly List<WeakReference> _sessions = [];
        public int Tracked => _sessions.Count;
        public int Alive => _sessions.Count(reference => reference.IsAlive);
        public int Rounds { get; private set; }
        public int Reopens { get; private set; }
        public int Rearmed { get; private set; }
        public double NextRound { get; private set; } = 8;

        public async Task RunRoundAsync(Stopwatch clock, string folder)
        {
            // One pass through the four tabs, followed by a simultaneous stop.
            var index = Rounds % (tabs.Length + 1);
            var rearm = Rounds / (tabs.Length + 1) % 2 == 0;
            if (index == tabs.Length) rearm = !rearm;
            Rounds++;
            IEnumerable<int> indices = index == tabs.Length ? Enumerable.Range(0, tabs.Length) : [index];
            var reports = await Task.WhenAll(indices.Select(i => CycleAsync(i, rearm, clock)));
            await File.AppendAllLinesAsync(Path.Combine(folder, "cycles.jsonl"), reports);
            NextRound = Math.Max(NextRound + 4.5, clock.Elapsed.TotalSeconds + 1);
        }

        private async Task<string> CycleAsync(int index, bool rearm, Stopwatch clock)
        {
            var tab = tabs[index];
            var model = tab.Model;
            var transport = Field(model, "_serialService");
            var oldGeneration = Number(transport, "ReceiveSessionGeneration");
            var label = $"Round {Rounds} tab {index + 1}";
            Check((string)Get(model, "SelectedActualPortName") == "MOCK" &&
                (bool)Get(model, "FileLoggingActive") && (bool)Get(model, "IsMockStressRunning"),
                $"{label} recording MOCK");
            if (_sessions.Count < 1024) _sessions.Add(new WeakReference(Field(transport, "_currentReceiveSession")));
            var started = clock.Elapsed;
            await InvokeAsync(model, "DisconnectAsync", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            var closeMs = (clock.Elapsed - started).TotalMilliseconds;
            var generated = tab.Generated;
            var durable = Number(tab.Writer, "DurableLineCount");
            Check(!(bool)Get(model, "IsConnected") && !(bool)Get(model, "IsMockStressRunning") &&
                !(bool)Get(model, "FileLoggingActive") && Number(tab.Writer, "PendingRequestCount") == 0 &&
                durable == Number(tab.Writer, "AcceptedLineCount") && generated == Number(model, "MockLastParsedSequence"),
                $"{label} disconnected and drained through {generated}");
            if (rearm)
            {
                await InvokeAsync(model, "ToggleFileLoggingAsync");
                Check(!(bool)Get(model, "FileLoggingEnabled"), $"{label} logging off");
                await InvokeAsync(model, "ToggleFileLoggingAsync");
                Rearmed++;
            }
            Check((bool)Get(model, "FileLoggingEnabled"), $"{label} recording armed");

            var reconnectAt = clock.Elapsed;
            await ConnectMock(model);
            await Until(() => (bool)Get(model, "FileLoggingActive") && !(bool)Get(model, "IsBusy"), $"{label} log reopened");
            var openMs = (clock.Elapsed - reconnectAt).TotalMilliseconds;
            var generation = Number(transport, "ReceiveSessionGeneration");
            Check(generation > oldGeneration, $"{label} new session");
            await InvokeAsync(model, "StartMockStressAsync");
            await Until(() => tab.Generated > generated && Number(model, "MockLastParsedSequence") > generated,
                $"{label} fresh RX");
            Reopens++;
            return JsonSerializer.Serialize(new
            {
                seconds = clock.Elapsed.TotalSeconds, round = Rounds, tab = index + 1, oldGeneration, generation,
                rearm, closeMs, openMs, firstRxMs = (clock.Elapsed - reconnectAt).TotalMilliseconds, generated, durable
            });
        }

        // Do not perturb the measurements under load. Only check reachability
        // after stopping, reading the real terminals and auditing the log files.
        public static void CollectAfterLoad()
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
    }
}
