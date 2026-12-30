using System.Collections;
using System.Diagnostics;
using System.Reflection;

// Exercise the WinUI list, input queue and WebView with generated RX only.
// Run in the isolated search test process with test_search_native.ps1 -Stress.
public static partial class StartupHook
{
    private static async Task SearchPressureAsync(object window, object model)
    {
        var host = Field(window, "_host");
        var monitor = host.GetType().GetProperty("Responsiveness", Members)!.GetValue(host)!;
        var summary = monitor.GetType().GetProperty("Summary", Members)!;
        // Preserve phase boundaries. The monitor maximum can predate the
        // first RX, and the elapsed launch time includes WebView startup.
        using var process = Process.GetCurrentProcess();
        var start = process.StartTime.ToUniversalTime();
        void RecordPhase(string phase) => Checks.Add($"{phase} (cumulative): {summary.GetValue(monitor)} " +
            $"elapsed={(DateTime.UtcNow - start).TotalMilliseconds:F0}ms gc={GC.GetTotalPauseDuration().TotalMilliseconds:F0}ms " +
            $"uiAllocated={GC.GetAllocatedBytesForCurrentThread() / 1048576d:F2}MiB");

        RecordPhase("Before generated RX");
        long Read(string name) => Convert.ToInt64(Get(model, name));
        Task Go(long index) => InvokeAsync(model, "JumpToSearchHitAsync", index);
        Task Next() => InvokeAsync(model, "FindNextFromShortcutAsync", "pressure");
        Task Page(int page) => InvokeAsync(model, "BrowseSearchPageAsync", page);

        Call(Get(model, "Log"), "SetCapacity", 20_000);
        var sample = string.Concat(Enumerable.Repeat("A5 ", 64)) + "00 FF";
        for (var i = 0; i < 80; i++)
        {
            Append(model, i * 100, 100, sample);
            await Task.Delay(12);
        }
        for (var i = 0; i < 200 && Read("XtermPendingCharacterCount") > 0; i++) await Task.Delay(100);
        Check(Read("XtermPendingCharacterCount") == 0, "Initial RX drained");
        Set(model, "SearchText", "A5");
        await InvokeAsync(model, "SearchFromInputAsync", false, "pressure");
        Check(Read("SearchMatchCount") == 512_000, "8,000 rows, 512,000 occurrences");
        await Task.Delay(450);
        RecordPhase("After first search");

        // F3 needs a page rebuild at 64,000. Queue a repeat, then change
        // the user's destination before the UI can publish the new page.
        for (var i = 0; i < 12; i++)
        {
            await Go(64_000);
            await Task.WhenAll(Next(), Next(), Go(500_000));
            Check(Read("CurrentSearchMatchIndex") == 500_000 && Read("SearchResultPageNumber") == 8,
                $"Explicit hit beats earlier F3 requests ({i + 1})");
        }
        await Task.Delay(200);
        await Capture(Field(window, "InspectorTabView"), "search-pressure");
        for (var i = 0; i < 8; i++)
        {
            await Go(64_000);
            var page = i % 2 == 0 ? 5 : 1;
            await Task.WhenAll(Next(), Next(), Page(page));
            Check(Read("SearchResultPageNumber") == page, $"Explicit page {page} beats earlier F3 requests");
        }

        await Task.Delay(450);
        RecordPhase("After queued key races");
        var watch = Stopwatch.StartNew();
        var intervals = new List<double>();
        double longest = 0, at = 0, paused = 0;
        var probing = true;
        async Task ProbeUiAsync()
        {
            // Resume on the same dispatcher. This interval includes scheduler
            // delay as well as the requested 20 ms, not just paint time.
            while (probing)
            {
                var t = watch.Elapsed.TotalMilliseconds;
                var pause = GC.GetTotalPauseDuration();
                await Task.Delay(20);
                var interval = watch.Elapsed.TotalMilliseconds - t;
                intervals.Add(interval);
                if (interval > longest)
                {
                    longest = interval;
                    at = t;
                    paused = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
                }
            }
        }

        async Task FeedAsync()
        {
            for (var i = 0; i < 120; i++)
            {
                Append(model, 8000 + i * 20, 20, sample);
                await Task.Delay(25);
            }
        }

        var oldRows = new List<WeakReference>();
        var operations = new List<double>();
        var probe = ProbeUiAsync();
        var feed = FeedAsync();
        try
        {
            for (var i = 0; i < 60; i++)
            {
                var t = watch.Elapsed.TotalMilliseconds;
                if (i % 10 == 1) await InvokeAsync(model, "RefreshSearchResultsAsync");
                if (i % 3 == 0) await Page(1 + i % 7);
                else await Go(1 + i * 67091L % 511000);
                operations.Add(watch.Elapsed.TotalMilliseconds - t);
                oldRows.Add(new WeakReference(((IEnumerable)Get(model, "SearchResults")).Cast<object>().Last()));
                if (i % 6 == 0) await Task.WhenAll(Enumerable.Range(1, 40).Select(_ => Next()));
                await Task.Delay(38);
            }
            await feed;
            await Task.Delay(300);
        }
        finally
        {
            probing = false;
            await Task.WhenAll(probe, feed);
        }

        static double P95(List<double> values) => values.Order().ElementAt((int)((values.Count - 1) * .95));
        Checks.Add($"20ms UI intervals: n={intervals.Count}, p95={P95(intervals):F1}ms, max={intervals.Max():F1}ms, " +
            $">=250ms={intervals.Count(n => n >= 250)}, longest started at {at:F1}ms, GC pause in interval={paused:F1}ms. " +
            $"Actions: p95={P95(operations):F1}ms, max={operations.Max():F1}ms");
        Check(intervals.Max() < 3000, "No three-second UI pause during mixed RX and navigation");
        RecordPhase("After mixed RX and navigation");
        for (var i = 0; i < 10; i++)
        {
            Set(model, "SearchText", "A5");
            var previous = InvokeAsync(model, "SearchFromInputAsync", false, "cancel");
            Set(model, "SearchText", "FF");
            await Task.WhenAll(previous, InvokeAsync(model, "SearchFromInputAsync", false, "winner"));
            Check(Get(model, "SearchQueryLabel").ToString() == "FF" && Read("SearchMatchCount") == 10_400,
                $"Latest query owns all original and incoming lines ({i + 1})");
        }

        var building = Page(6);
        await InvokeAsync(model, "ClearScreenAsync");
        await building;
        await Task.Delay(300);
        Check(Read("SearchResultVisibleCount") == 0, "Clear cancels a pending page");
        RecordPhase("After query cancellation and clear");
        await CollectAsync();
        Check(oldRows.All(r => !r.IsAlive), "Retired page samples are collectible after clear");
        Check(Read("SearchErrorCount") == 0 && Read("XtermSearchErrorCount") == 0 &&
            Read("SearchTabLayoutErrorCount") == 0 && Read("SearchShortcutErrorCount") == 0 &&
            Read("SearchResultBuildErrorCount") == 0 && Read("SearchResultJumpErrorCount") == 0,
            $"No search errors. {Get(model, "LastXtermSearchError")}");
        await CloseSearchTabsAsync(model);
        RecordPhase("After opening, closing and collecting four tabs");
    }

    private static async Task CloseSearchTabsAsync(object owner)
    {
        var appType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Microsoft.UI.Xaml.Application")).First(t => t is not null)!;
        var app = appType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var host = Field(app, "_host");
        var group = owner.GetType().GetProperty("TabGroup", Members)!.GetValue(owner)!;
        var weak = new List<WeakReference>();
        for (var i = 0; i < 4; i++) weak.AddRange(await CloseSearchTabAsync(host, group, i));
        for (var i = 0; i < 15 && weak.Any(w => w.IsAlive); i++)
        {
            await Task.Delay(350);
            await CollectAsync();
        }
        var alive = weak.Select((item, index) => item.IsAlive ? index : -1).Where(index => index >= 0);
        Check(weak.All(w => !w.IsAlive), $"Four closed tabs released {weak.Count} objects. Survivors {string.Join(", ", alive)}");
    }

    private static Task CollectAsync() =>
        Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); });

    private static async Task<WeakReference[]> CloseSearchTabAsync(object host, object group, int iteration)
    {
        var view = Call(host, "OpenTab", Call(group, "NewTab"))!;
        var vm = Field(view, "_viewModel");
        for (var i = 0; !(bool)Field(view, "_isXtermReady") || (bool)Get(vm, "IsBusy"); i++)
        {
            if (i > 300) throw new TimeoutException("New tab unavailable");
            await Task.Delay(100);
        }
        Check(!(bool)Get(vm, "IsConnected"), "Search stress tab has no device");
        if ((bool)Field(view, "_isInspectorCollapsed")) Call(view, "ToggleInspectorCollapsed");
        var tabs = Field(view, "InspectorTabView");
        var plugin = Field(view, "PluginTabViewItem");
        var guide = Get(plugin, "Content");
        if (iteration >= 2)
        {
            Set(tabs, "SelectedItem", plugin);
            await Task.Delay(400);
            Check(Field(guide, "_activityTimer") is not null, "Visible guide starts its timer");
            Call(guide, "ShowFeedback");
        }
        Set(tabs, "SelectedItem", Field(view, "SearchTabViewItem"));
        await Task.Delay(350);
        Check(Field(guide, "_activityTimer") is null && Field(guide, "_feedbackTimer") is null,
            "Hidden guide has no timer subscriptions");
        Call(Get(vm, "Log"), "SetCapacity", 5000);
        Append(vm, 0, 2500, string.Concat(Enumerable.Repeat("A5 ", 64)) + "00 FF");
        Set(vm, "SearchText", "A5");
        var pending = InvokeAsync(vm, "SearchFromInputAsync", false, "close");
        if (iteration % 2 != 0)
        {
            await pending;
            Call(view, "SearchHitButton_Click", Field(view, "SearchHitButton"), null);
            await Task.Delay(300);
            pending = InvokeAsync(vm, "JumpToSearchHitAsync", 150_000L);
        }
        WeakReference[] weak = [new(view), new(vm), new(Get(vm, "Log")), new(Field(view, "XtermLogWebView")),
            new(Field(view, "Root")), new(guide), new(Field(view, "SearchResultsListView"))];
        await InvokeAsync(host, "CloseTabAsync", view);
        try { await pending; }
        catch (OperationCanceledException) { }
        Check((long)Get(vm, "SearchResultBuildErrorCount") == 0 && (long)Get(vm, "SearchShortcutErrorCount") == 0,
            "Tab shutdown does not register a search failure");
        return weak;
    }
}
