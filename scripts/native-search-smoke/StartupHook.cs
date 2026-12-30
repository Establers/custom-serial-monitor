using System.Collections;
using System.Reflection;
using System.Text.Json;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

// Runs in a separate app process; never connects a device or saves the test profile.
public static partial class StartupHook
{
    private static string Output => Environment.GetEnvironmentVariable("SERIAL_SEARCH_TEST_RESULT")!;
    private static readonly List<string> Checks = new();
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static object Field(object target, string name) => target.GetType().GetField(name, Members)!.GetValue(target)!;
    private static object Get(object target, string name) => target.GetType().GetProperty(name)!.GetValue(target)!;
    private static void Set(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Members)!.Invoke(target, args);
    private static Task InvokeAsync(object target, string name, params object?[] args) => (Task)Call(target, name, args)!;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Checks.Add(name);
    }

    public static void Initialize()
    {
        AppContext.SetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", true);
        _ = Task.Run(AttachAsync);
    }

    private static async Task AttachAsync()
    {
        try
        {
            for (var attempt = 0; attempt < 300; attempt++)
            {
                var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Microsoft.UI.Xaml.Application")).FirstOrDefault(t => t is not null);
                var app = type?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var window = app?.GetType().GetField("_window", Members)?.GetValue(app);
                if (window is not null)
                {
                    var queue = Get(window, "DispatcherQueue");
                    var enqueue = queue.GetType().GetMethods().Single(m => m.Name == "TryEnqueue" && m.GetParameters().Length == 1);
                    Action callback = () => _ = RunAsync(window);
                    enqueue.Invoke(queue, [Delegate.CreateDelegate(enqueue.GetParameters()[0].ParameterType, callback.Target, callback.Method)]);
                    return;
                }
                await Task.Delay(100);
            }
            throw new TimeoutException("Application did not start");
        }
        catch (Exception error) { Finish(error); }
    }

    private static void Finish(Exception? error = null)
    {
        File.WriteAllText(Output, JsonSerializer.Serialize(new { checks = Checks, error = error?.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 2);
    }

    private static async Task<string> Script(object core, string script) => await
        ((IAsyncOperation<string>)Call(core, "ExecuteScriptAsync", script)!).AsTask();

    private static async Task CheckSelection(object window, object model, int index, int total, int? sourceIndex = null)
    {
        await Task.Delay(250);
        Check(Convert.ToInt64(Get(model, "SearchMatchCount")) == total,
            $"Total = {total} (actual {Get(model, "SearchMatchCount")}; error {Get(model, "LastSearchError")}; status {Get(model, "SearchResultStatusText")})");
        Check(Convert.ToInt64(Get(model, "CurrentSearchMatchIndex")) == index, $"Current match = {index}");
        var row = Get(model, "SelectedSearchResult");
        Check(Convert.ToInt64(Get(row, "MatchIndex")) == index, $"Selected row = {index}");
        var list = Field(window, "SearchResultsListView");
        Check(ReferenceEquals(Get(list, "SelectedItem"), row), "List selection follows search position");
        var container = Call(list, "ContainerFromItem", row);
        Check(container is not null, "Selected row is realized after scrolling");
        var transform = Call(container!, "TransformToVisual", list)!;
        var bounds = (Rect)Call(transform, "TransformBounds", new Rect(0, 0,
            Convert.ToDouble(Get(container!, "ActualWidth")), Convert.ToDouble(Get(container!, "ActualHeight"))))!;
        Check(bounds.Bottom > 0 && bounds.Top < Convert.ToDouble(Get(list, "ActualHeight")), "Selected row is in the viewport");
        var core = Get(Field(window, "XtermLogWebView"), "CoreWebView2");
        var expected = $"HIT {sourceIndex ?? index:0000}";
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var source = await Script(core, "(() => { const p = terminal.getSelectionPosition(); return p ? terminal.buffer.active.getLine(p.start.y)?.translateToString() : ''; })()");
            if (source.Contains(expected)) { Checks.Add($"Terminal source = {expected}"); return; }
            await Task.Delay(100);
        }
        throw new InvalidOperationException($"Terminal selection did not reach {expected}");
    }

    private static void Append(object model, int first, int count, string? payload = null)
    {
        var lineType = model.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.LogLine")!;
        var rx = lineType.GetMethod("Rx")!;
        var lines = Array.CreateInstance(lineType, count);
        for (var i = 0; i < count; i++)
        {
            var args = rx.GetParameters().Select(p => p.DefaultValue).ToArray();
            args[0] = payload ?? $"HIT {first + i:0000} payload";
            lines.SetValue(rx.Invoke(null, args), i);
        }
        Call(model, "ApplyLogRenderBatch", lines);
    }

    private static async Task Capture(object element, string name)
    {
        var bitmap = Activator.CreateInstance(element.GetType().Assembly.GetType("Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap")!)!;
        await ((IAsyncAction)bitmap.GetType().GetMethods().Single(m => m.Name == "RenderAsync" && m.GetParameters().Length == 1).Invoke(bitmap, [element])!).AsTask();
        var buffer = await ((IAsyncOperation<IBuffer>)Call(bitmap, "GetPixelsAsync")!).AsTask();
        var pixels = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)(int)Get(bitmap, "PixelWidth"), (uint)(int)Get(bitmap, "PixelHeight"), 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var encoded = new DataReader(stream);
        await encoded.LoadAsync((uint)stream.Size);
        var png = new byte[stream.Size];
        encoded.ReadBytes(png);
        await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(Output)!, name + ".png"), png);
    }

    private static async Task CaptureSearchExamples(object window, object model, object tabs)
    {
        var body = Get(Field(window, "SearchTabViewItem"), "Content");
        // RenderTargetBitmap omits the window backdrop. Match WorkbenchBaseBrush for this isolated tab.
        void SetBackdrop(byte r, byte g, byte b)
        {
            var brushType = tabs.GetType().Assembly.GetType("Microsoft.UI.Xaml.Media.SolidColorBrush")!;
            Set(body, "Background", Activator.CreateInstance(brushType, Windows.UI.Color.FromArgb(255, r, g, b))!);
        }
        SetBackdrop(25, 26, 27);
        Set(model, "CuteBackgroundMode", false);
        var theme = model.GetType().GetProperty("SelectedAppTheme")!;
        theme.SetValue(model, Enum.Parse(theme.PropertyType, "Dark"));
        Set(tabs, "Width", 1100d);
        await InvokeAsync(model, "ClearScreenAsync");
        Call(Get(model, "Log"), "SetCapacity", 10_000);
        Set(model, "SearchText", "A5");
        Set(model, "IsSearchCaseSensitive", false);
        await Task.Delay(400);
        await Capture(body, "search-empty");
        var lineType = model.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.LogLine")!;
        var ctor = lineType.GetConstructors().Single();
        var dir = ctor.GetParameters()[1].ParameterType;
        var start = new DateTimeOffset(DateTime.Today.AddHours(12).AddMinutes(46).AddSeconds(53).AddMilliseconds(559));
        string[] samples = [
            "00 00 00 FF " + string.Concat(Enumerable.Repeat("A5 ", 17)) + "BA AD CA FE " + string.Concat(Enumerable.Repeat("A5 ", 55)) + "F1",
            "00 00 00 FF A5 A5 A5 A5 A5 A5 BA AD CA FE " + string.Concat(Enumerable.Repeat("A5 ", 80)) + "7A",
            "01 03 00 A5 00 08 54 2D",
            "01 03 10 00 18 00 A5 00 20 00 2C 01 A5 07 0C 00 00 11 02 A8 54",
            "EB FF 86 03 CA FE A5 A5 A5 A5 A5 A5 A5 A5 A5 A5 04 7E",
            "10 00 B4 00 01 A5 02 F3",
            "01 06 00 22 00 A5 C8 6B"
        ];
        // 173 hits in the seven examples, then 205 packets with 202 hits
        // and 2,240 with 201. The last occurrence can span two physical rows.
        const long totalHits = 491_823;
        var lines = Array.CreateInstance(lineType, 2452);
        var shortRun = string.Concat(Enumerable.Repeat("A5 ", 99));
        var suffix = "BA AD CA FE " + string.Concat(Enumerable.Repeat("A5 ", 102)) + "D0";
        for (var i = 0; i < lines.Length; i++)
        {
            var args = ctor.GetParameters().Select(p => p.DefaultValue).ToArray();
            args[0] = start.AddMilliseconds(i * 15);
            args[1] = Enum.Parse(dir, i % samples.Length is 2 or 6 ? "Tx" : "Rx");
            args[2] = i < samples.Length ? samples[i] :
                "00 00 00 FF " + shortRun + (i < samples.Length + 205 ? "A5 " : "") + suffix;
            lines.SetValue(ctor.Invoke(args), i);
        }
        Call(model, "ApplyLogRenderBatch", lines);
        var core = Get(Field(window, "XtermLogWebView"), "CoreWebView2");
        var rendered = false;
        for (var i = 0; i < 200 && !rendered; ++i)
        {
            rendered = await Script(core, """
                (() => {
                    const b = terminal.buffer.active;
                    return b.getLine(b.length - 2)?.translateToString(true).endsWith('D0') === true;
                })()
                """) == "true";
            if (!rendered) await Task.Delay(100);
        }
        Check(rendered, "The complete large packet fixture reached the terminal");
        await InvokeAsync(model, "SearchFromInputAsync", false, "search layout");
        Append(model, 1, 1, "01 03 00 00");
        await Task.Delay(800);
        Check(Convert.ToInt64(Get(model, "SearchMatchCount")) == totalHits, "491823 hits across 2452 lines");
        Check(Convert.ToInt32(Get(model, "SearchResultVisibleCount")) == 1000, "Search page bounded to 1000");
        Check(Convert.ToInt32(Get(model, "SearchResultPageCount")) == 3, "Repeated matches grouped by line");
        await Capture(body, "search-dark");
        Set(tabs, "Width", 340d);
        await Task.Delay(400);
        await Capture(body, "search-side");
        Set(tabs, "Width", 560d);
        SetBackdrop(250, 250, 253);
        theme.SetValue(model, Enum.Parse(theme.PropertyType, "Light"));
        await Task.Delay(600);
        await Capture(body, "search-light");
        var first = ((IEnumerable)Get(model, "SearchResults")).Cast<object>().First();
        Check(Get(first, "MessagePreview").ToString() == "00 00 00 FF A5 ×17 BA AD CA FE A5 ×55 F1",
            "Byte runs keep intervening bytes visible");
        Check(Get(first, "MessageText").ToString() == samples[0] && Get(first, "RepeatCountText").ToString() == "×72",
            "Original packet and complete count retained");
        Check((bool)Get(model, "AreSearchResultsStale") && !string.IsNullOrEmpty(Get(model, "SearchPanelNotice").ToString()),
            "New logs mark the snapshot without refreshing");
        var button = Field(window, "SearchPageButton");
        var picker = Get(button, "Flyout");
        picker.GetType().GetMethods().Single(method => method.Name == "ShowAt" &&
            method.GetParameters().Length == 1).Invoke(picker, [button]);
        await Task.Delay(450);
        var input = Field(window, "SearchJumpInput");
        var go = Field(window, "SearchJumpGo");
        Check(Get(input, "Text").ToString() == "1", "Page picker opens on the visible page");
        Set(input, "Text", "4");
        await Task.Delay(100);
        Check(!(bool)Get(go, "IsEnabled"), "Out-of-range page is disabled");
        Set(input, "Text", "3");
        await Task.Delay(100);
        Check((bool)Get(go, "IsEnabled"), "Valid direct page jump");
        Call(window, "SearchJumpGo_Click", go, null);
        for (var i = 0; i < 60 && Convert.ToInt32(Get(model, "SearchResultPageNumber")) != 3; i++)
            await Task.Delay(50);
        Check(Convert.ToInt32(Get(model, "SearchResultPageNumber")) == 3 &&
              Convert.ToInt32(Get(model, "SearchResultVisibleCount")) == 452, "Directly jumped to the partial last page");
        Check(Get(model, "SelectedSearchResult") is null, "Repeated data on different pages does not steal selection");
        Check((bool)Get(model, "AreSearchResultsStale"), "Page browsing preserves stale state");
        await Task.Delay(250);
        await Capture(body, "search-last");
        await InvokeAsync(model, "BrowseSearchPageAsync", 1);
        await InvokeAsync(model, "FindNextFromShortcutAsync", "folded search F3");
        await Task.Delay(250);
        Check(Convert.ToInt64(Get(model, "CurrentSearchMatchIndex")) == 2 &&
              Convert.ToInt32(Get(model, "SearchResultPageNumber")) == 1, "F3 steps through folded matches on their original line");
        var hitButton = Field(window, "SearchHitButton");
        Call(window, "SearchHitButton_Click", hitButton, null);
        await Task.Delay(400);
        Check(Get(input, "Text").ToString() == "2", "Match picker starts at the current occurrence, not the page");
        Set(input, "Text", totalHits.ToString());
        await Task.Delay(100);
        Check((bool)Get(go, "IsEnabled"), "Accept match beyond the page count");
        Call(window, "SearchJumpGo_Click", go, null);
        for (var i = 0; i < 100 && Convert.ToInt64(Get(model, "CurrentSearchMatchIndex")) != totalHits; i++)
            await Task.Delay(50);
        Check(Convert.ToInt64(Get(model, "CurrentSearchMatchIndex")) == totalHits &&
              Convert.ToInt32(Get(model, "SearchResultPageNumber")) == 3, "Match number opens the right page");
        var last = ((IEnumerable)Get(model, "SearchResults")).Cast<object>().Last();
        Check(ReferenceEquals(last, Get(model, "SelectedSearchResult")), "Last match selects the last line");
        var lastSelected = false;
        for (var i = 0; i < 100 && !lastSelected; ++i)
        {
            lastSelected = await Script(core, """
                (() => {
                    const b = terminal.buffer.active;
                    const end = terminal.getSelectionPosition()?.end;
                    if (!end || end.y < b.length - 5 || terminal.getSelection() !== 'A5') return false;
                    let tail = b.getLine(end.y).translateToString(true, end.x);
                    if (b.getLine(end.y + 1)?.isWrapped) tail += b.getLine(end.y + 1).translateToString(true);
                    return tail.trim() === 'D0';
                })()
                """) == "true";
            if (!lastSelected) await Task.Delay(100);
        }
        Check(lastSelected, $"The last A5 before D0 is selected in the source. {Get(model, "LastXtermSearchError")}");
        await Capture(body, "search-last-hit");
        await InvokeAsync(model, "FindNextFromShortcutAsync", "folded wrap");
        Check(Convert.ToInt64(Get(model, "CurrentSearchMatchIndex")) == 1 &&
              Convert.ToInt32(Get(model, "SearchResultPageNumber")) == 1, "F3 wraps to the first match after a direct jump");
    }

    private static async Task RunAsync(object window)
    {
        try
        {
            var model = Field(window, "_viewModel");
            await InvokeAsync(model, "InitializeAsync");
            for (var i = 0; !(bool)Field(window, "_isXtermReady") || (bool)Get(model, "IsBusy"); i++)
            {
                if (i > 300) throw new TimeoutException("Terminal not ready");
                await Task.Delay(100);
            }
            Check(!(bool)Get(model, "IsConnected"), "Test process has no device connection");
            if ((bool)Field(window, "_isInspectorCollapsed")) Call(window, "ToggleInspectorCollapsed");
            var tabs = Field(window, "InspectorTabView");
            if (Environment.GetEnvironmentVariable("SERIAL_SEARCH_STRESS") != "1")
                await CheckFirstUseAsync(window, tabs);
            Set(tabs, "SelectedItem", Field(window, "SearchTabViewItem"));
            Set(model, "IsSearchCaseSensitive", false);
            Set(model, "IsSearchWholeWord", false);
            Set(model, "IsSearchRegularExpression", false);
            Set(model, "IsTerminalDirectInputEnabled", false);
            var mode = model.GetType().GetProperty("SelectedRxDisplayMode")!;
            mode.SetValue(model, Enum.Parse(mode.PropertyType, "Terminal"));
            Call(Get(model, "Log"), "SetCapacity", 10_000);
            Call(Get(model, "Log"), "SetViewFilter", new object?[] { null });
            await InvokeAsync(model, "ClearScreenAsync");
            await Task.Delay(250);
            if (Environment.GetEnvironmentVariable("SERIAL_SEARCH_STRESS") == "1")
            {
                await SearchPressureAsync(window, model);
                Finish();
                return;
            }
            Append(model, 1, 300);
            Set(model, "SearchText", "HIT");
            await InvokeAsync(model, "SearchFromInputAsync", false, "native regression");
            await CheckSelection(window, model, 1, 300);
            CheckSearchBindings(window);
            var rows = ((IEnumerable)Get(model, "SearchResults")).Cast<object>().ToArray();
            await InvokeAsync(model, "JumpToSearchResultAsync", rows[149]);
            Append(model, 301, 50);
            Check(Convert.ToInt64(Get(model, "SearchMatchCount")) == 300, "Incoming logs do not automatically rebuild results");
            await InvokeAsync(model, "RefreshSearchResultsAsync");
            await CheckSelection(window, model, 150, 350);
            // Execute the actual Search button command, including its async gate.
            var command = Get(model, "SearchVisibleLogCommand");
            Call(command, "Execute", new object?[] { null });
            while ((bool)Field(command, "_isExecuting")) await Task.Delay(20);
            await CheckSelection(window, model, 1, 350);
            await InvokeAsync(model, "FindNextFromShortcutAsync", "native F3");
            await CheckSelection(window, model, 2, 350);
            await InvokeAsync(model, "SearchFromInputAsync", true, "native Shift+Enter");
            await CheckSelection(window, model, 350, 350);
            Append(model, 351, 1_000);
            await InvokeAsync(model, "SearchFromInputAsync", true, "native Shift+Enter");
            await CheckSelection(window, model, 1_350, 1_350);
            Append(model, 1_351, 50);
            await InvokeAsync(model, "RefreshSearchResultsAsync");
            await CheckSelection(window, model, 1_350, 1_400);
            Check(Convert.ToInt32(Get(model, "SearchResultPageNumber")) == 2, "Refresh keeps the selected log on a later page");
            Set(model, "IsSearchCaseSensitive", true);
            await InvokeAsync(model, "RefreshSearchResultsAsync");
            await CheckSelection(window, model, 1, 1_400);
            Check(Convert.ToInt32(Get(model, "SearchResultPageNumber")) == 1, "Changed conditions restart on page one");
            Set(model, "CuteBackgroundMode", false);
            var theme = model.GetType().GetProperty("SelectedAppTheme")!;
            theme.SetValue(model, Enum.Parse(theme.PropertyType, "Light"));
            foreach (var width in new[] { 340d, 560d })
            {
                Set(tabs, "Width", width);
                await Task.Delay(350);
                Check(Math.Abs(Convert.ToDouble(Get(tabs, "ActualWidth")) - width) < 1, $"Inspector width = {width}");
                await Capture(tabs, $"search-{width}");
            }
            await Capture(Field(window, "Root"), "search-window");
            await InvokeAsync(model, "ClearScreenAsync");
            Append(model, 1, 300);
            await InvokeAsync(model, "SearchFromInputAsync", false, "native trim setup");
            rows = ((IEnumerable)Get(model, "SearchResults")).Cast<object>().ToArray();
            await InvokeAsync(model, "JumpToSearchResultAsync", rows[149]);
            Call(Get(model, "Log"), "SetCapacity", 200);
            Append(model, 301, 50);
            await InvokeAsync(model, "RefreshSearchResultsAsync");
            await CheckSelection(window, model, 1, 200, sourceIndex: 151);
            Set(model, "SearchText", "NO_MATCH_IN_THIS_FIXTURE");
            await InvokeAsync(model, "SearchFromInputAsync", false, "native empty search");
            await Task.Delay(350);
            Check(Convert.ToInt64(Get(model, "SearchMatchCount")) == 0, "Empty search clears result count");
            var core = Get(Field(window, "XtermLogWebView"), "CoreWebView2");
            Check(await Script(core, "terminal.hasSelection()") == "false", "Empty search clears old source highlight");
            await InvokeAsync(model, "ClearScreenAsync");
            var longMessage = new string('x', 500) + " context ERROR device response timeout";
            Append(model, 1, 1, longMessage);
            // Search displayed data, not a fixture still queued behind Clear.
            var rendered = false;
            for (var attempt = 0; attempt < 50 && !rendered; attempt++)
            {
                rendered = await Script(core,
                    "Array.from({length: terminal.buffer.active.length}, (_, i) => terminal.buffer.active.getLine(i).translateToString()).join('').includes('ERROR')") == "true";
                if (!rendered) await Task.Delay(100);
            }
            Check(rendered, "Long fixture has reached the terminal renderer");
            Set(model, "SearchText", "ERROR");
            await InvokeAsync(model, "SearchFromInputAsync", false, "native long preview");
            await Task.Delay(350);
            var preview = Get(model, "SelectedSearchResult");
            Check(Get(preview, "MessageText").ToString() == longMessage, "Long preview keeps the complete tooltip payload");
            Check(Get(preview, "MessagePreview").ToString()!.IndexOf("ERROR", StringComparison.Ordinal) is >= 0 and <= 13,
                "Long preview places the match near the start");
            var sourceSelection = await Script(core, "terminal.getSelection()");
            Check(sourceSelection == "\"ERROR\"",
                $"Long preview selects the original source offset (actual {sourceSelection}; {Get(model, "LastXtermSearchError")})");
            await Capture(tabs, "search-long-message");
            var log = Get(model, "Log");
            var rebuilds = 0;
            EventHandler onRebuild = (_, _) => rebuilds++;
            log.GetType().GetEvent("TextRebuilt")!.AddEventHandler(log, onRebuild);
            Set(model, "ShowTimestampInLogView", false);
            for (int i = 0; i < 50 && rebuilds == 0; i++) await Task.Delay(50);
            Check(rebuilds == 1, "Time hidden once");
            await InvokeAsync(model, "SearchFromInputAsync", false, "hidden format");
            var options = ((IEnumerable)Get(model, "TimestampDisplayFormatOptions")).Cast<object>().ToArray();
            Set(model, "SelectedTimestampDisplayFormatOption", options[^1]);
            await Task.Delay(450);
            Check(rebuilds == 1 && !(bool)Get(model, "AreSearchResultsStale"), "Format change while hidden preserves the search and log view");
            Set(model, "ShowTimestampInLogView", true);
            for (int i = 0; i < 50 && rebuilds < 2; i++) await Task.Delay(50);
            Check(rebuilds == 2, "Re-enable timestamps once");
            var snapshot = ((IEnumerable)Call(log, "GetVisibleSearchContentSnapshot")!).Cast<object>().ToArray();
            Check(snapshot.Length == 1 && System.Text.RegularExpressions.Regex.IsMatch(
                Get(snapshot[0], "FullText").ToString()!, @"^\[\d{2}:\d{2}:\d{2}\] "), "Restored log uses the latest format");
            log.GetType().GetEvent("TextRebuilt")!.RemoveEventHandler(log, onRebuild);
            await CaptureSearchExamples(window, model, tabs);
            Finish();
        }
        catch (Exception error) { Finish(error); }
    }
}
