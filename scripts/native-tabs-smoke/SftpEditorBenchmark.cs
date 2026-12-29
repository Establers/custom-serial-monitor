using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Windows.Foundation;

public static partial class StartupHook
{
    // One clean process per file. The temporary SSH server never runs commands.
    private static async Task BenchmarkEditorAsync(object host, object tab, string root, string sample)
    {
        // Let the measurement and its WebView script closure leave scope first.
        var closed = sample is "workspace" or "layout"
            ? await MeasureEditorWorkspaceAsync(host, tab, root, sample == "layout")
            : await MeasureEditorAsync(host, tab, root, sample);
        if (closed.Length > 0) await CheckReleasedAsync(closed,
            "Closing a Monaco tab releases the editor, source text and WebView");
    }

    private static async Task<WeakReference[]> MeasureEditorAsync(object host, object tab, string root, string sample)
    {
        var mib = int.Parse(Environment.GetEnvironmentVariable("SM_TEST_EDITOR_MIB")!);
        Check(mib is >= 1 and <= 32, "Benchmark size in range");
        var plain = sample is "c" or "c-comments";
        var source = plain || sample == "c-color";
        var dir = Path.GetDirectoryName(Output)!;
        var file = Path.Combine(root, "files", "logs", source ? "device.c" : "device.log");
        var expected = await Task.Run(() => source ? CreateEditorSource(file, sample != "c")
            : CreateEditorLog(file, mib, sample == "log"));
        Press(Field(tab, "_files"));
        await Until(() => Field(tab, "_browser") is { } b && Field(b, "_folder") is not null, "Files ready");
        var browser = Field(tab, "_browser");
        await InvokeAsync(browser, "Navigate", "/logs", false);
        var list = Field(browser, "_list");
        // Open directly so the cold-start sample doesn't benefit from selection warm-up.
        var entry = Get(((Array)Get(list, "ItemsSource")).GetValue(0)!, "Entry");
        var shell = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        var bytes = new FileInfo(file).Length;
        Check((long)Get(entry, "Length") == bytes && (source || bytes == mib * 1048576L), "Exact on-disk size");
        // Include this app's complete WebView environment. Sample on the UI
        // thread, so a transient peak between dispatcher ticks can be missed.
        using var process = Process.GetCurrentProcess();
        long Memory()
        {
            process.Refresh();
            return process.PrivateMemorySize64 / 1048576 + WebPrivateMiB(shell);
        }
        await Task.Delay(500);
        var baseline = Memory();
        long peak = baseline, maxGap = 0;
        var clock = Stopwatch.StartNew();
        var done = false;
        async Task MonitorAsync()
        {
            long previous = 0, sampled = 0;
            while (!done)
            {
                await Task.Delay(16);
                var now = clock.ElapsedMilliseconds;
                maxGap = Math.Max(maxGap, now - previous);
                previous = now;
                if (now - sampled < 100) continue;
                peak = Math.Max(peak, Memory());
                sampled = now;
            }
        }
        var monitor = MonitorAsync();
        try
        {
            if (plain) await InvokeAsync(browser, "OpenTextAsync", entry, true);
            else await InvokeAsync(browser, "OpenItemAsync", entry);
            if (Field(host, "_active") == tab)
            {
                await CaptureElementAsync(Get(browser, "Footer"), "editor-rejected.png");
                throw new IOException("Open rejected: " + Get(Field(browser, "_message"), "Text"));
            }
            var editor = Field(host, "_active");
            await Until(() => (bool)Field(editor, "_ready"), "Document ready");
            var web = Get(Named(editor, "Editor"), "CoreWebView2");
            async Task<string> Script(string js) => await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", js)!;
            await Script("window.benchView=Monaco.editor.getEditors()[0]; true");
            var openMs = clock.ElapsedMilliseconds;
            await Task.Delay(800);
            var openGapMs = maxGap;
            var openMiB = Memory() - baseline;
            var language = sample == "c-color" ? "c" : "plaintext";
            Check(await Script("benchView.getModel().getLanguageId()") == JsonSerializer.Serialize(language),
                "Monaco uses the requested language");
            Check(await Script("document.querySelectorAll('.view-line').length > 0 && document.querySelectorAll('.view-line').length < 500") == "true",
                "Large document uses bounded line layout");
            var start = clock.ElapsedMilliseconds;
            var pageCount = (long)Get(Field(editor, "_file"), "PageCount");
            var readOnly = (bool)Get(Field(editor, "_file"), "IsReadOnly");
            Check(readOnly == (bytes >= 8 * 1024 * 1024) && (pageCount > 1) == readOnly,
                "Only files of 8 MiB or larger use read-only pages");
            for (long page = 1; page < pageCount; page++)
            {
                Press(Named(editor, "NextPage"));
                await Until(() => !(bool)Get(editor, "Busy") && (bool)Field(editor, "_ready") &&
                    (long)Get(Field(editor, "_file"), "PageIndex") == page,
                    $"Loaded section {page + 1}");
            }
            var navigateMs = clock.ElapsedMilliseconds - start;
            start = clock.ElapsedMilliseconds;
            var found = await Script("""
                (() => {
                  const m=benchView.getModel();
                  const match=m.findNextMatch('SFTP_END_MARKER',m.getPositionAt(0),false,true,null,false);
                  if (!match) return false;
                  benchView.setSelection(match.range);
                  benchView.revealRangeInCenter(match.range);
                  return m.getValueInRange(benchView.getSelection())==='SFTP_END_MARKER';
                })()
                """);
            var searchMs = clock.ElapsedMilliseconds - start;
            Check(found == "true", "Found the last line");
            await Task.Delay(200);
            if (readOnly)
            {
                await Script("benchView.trigger('keyboard','type',{text:'changed'})");
                await InvokeAsync(editor, "ChangeAsync", false);
                Check(!(bool)Get(editor, "Dirty") && await Script("benchView.getRawOptions().readOnly") == "true" &&
                    Get(Named(editor, "SaveButton"), "Visibility").ToString() == "Collapsed", "No editing or saving");
                done = true;
                await monitor;
                await using var input = File.OpenRead(file);
                var digest = await SHA256.HashDataAsync(input);
                var verified = expected.AsSpan().SequenceEqual(digest);
                await File.WriteAllTextAsync(Path.Combine(dir, "editor-benchmark.json"), JsonSerializer.Serialize(new
                {
                    sample, bytes, lines = mib * 8192, readOnly, pageCount, openMs, navigateMs, searchMs,
                    baselineMiB = baseline, openMiB, peakMiB = peak - baseline, openGapMs, verified
                }));
                Check(verified, "Read-only log bytes unchanged");
                return [];
            }
            var edits = new List<double>();
            var at = int.Parse(await Script("benchView.getModel().getValueLength() - benchView.getModel().getEOL().length - 1"));
            for (var i = 1; i <= 15; i++)
            {
                var timer = Stopwatch.StartNew();
                await Script($$"""
                    (() => {
                      const m=benchView.getModel();
                      const range=Monaco.Range.fromPositions(m.getPositionAt({{at}}),m.getPositionAt({{at + 1}}));
                      return benchView.executeEdits('test',[{range,text:'{{i % 2}}'}]);
                    })()
                    """);
                edits.Add(timer.Elapsed.TotalMilliseconds);
                await Task.Delay(40);
            }
            await Until(() => (bool)Get(editor, "Dirty"), "Edits applied");
            edits.Sort();
            maxGap = 0;
            start = clock.ElapsedMilliseconds;
            await InvokeAsync(editor, "ChangeAsync", false);
            var saveMs = clock.ElapsedMilliseconds - start;
            await Task.Delay(250);
            done = true;
            await monitor;
            await using var saved = File.OpenRead(file);
            var actual = await SHA256.HashDataAsync(saved);
            var result = new
            {
                sample, bytes, lines = source ? 10000 : mib * 8192, openMs, searchMs,
                editMedianMs = Math.Round(edits[7], 2), editMaxMs = Math.Round(edits[^1], 2), saveMs,
                baselineMiB = baseline, openMiB, peakMiB = peak - baseline, openGapMs, saveGapMs = maxGap,
                saved = !(bool)Get(editor, "Dirty"), verified = expected.AsSpan().SequenceEqual(actual),
                notice = (string)Get(Named(editor, "Notice"), "Text")
            };
            await File.WriteAllTextAsync(Path.Combine(dir, "editor-benchmark.json"), JsonSerializer.Serialize(result));
            Check(result.saved, "Save confirmed: " + result.notice);
            Check(result.verified, "Saved bytes match expected edit");
            await Script("benchView.trigger('keyboard','undo')");
            await Until(() => (bool)Get(editor, "Dirty"), "Undo after saving changes the document");
            await Script("benchView.trigger('keyboard','redo')");
            await Until(() => !(bool)Get(editor, "Dirty"), "Redo returns to the saved version");
            WeakReference[] closed = [new(editor), new(Get(Field(editor, "_file"), "Text")),
                new(Named(editor, "Editor")), new(web)];
            await InvokeAsync(host, "CloseTabAsync", editor);
            return closed;
        }
        finally { done = true; await monitor; }
    }

    // This is an editing fixture, not a translation unit. Cycle through the
    // real board firmware and its tests, normalizing line endings across PCs.
    private static byte[] CreateEditorSource(string path, bool comments)
    {
        var board = Environment.GetEnvironmentVariable("SM_TEST_EDITOR_BOARD")!;
        var lines = new[] { "src", "tests" }.SelectMany(sub => Directory.GetFiles(Path.Combine(board, sub), "*.c"))
            .Order(StringComparer.Ordinal).SelectMany(File.ReadLines).ToArray();
        var eol = comments ? "\r\n" : "\n";
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Write(byte[] bytes) { output.Write(bytes); hash.AppendData(bytes); }
        if (comments) Write(Encoding.UTF8.GetPreamble());
        for (var i = 0; i < 9999; i++)
        {
            var comment = comments && i % 3 == 0 ? " // 센서 응답과 통신 상태 확인" : "";
            Write(Encoding.UTF8.GetBytes(lines[i % lines.Length] + comment + eol));
        }
        output.Write(Encoding.UTF8.GetBytes("// SFTP_END_MARKER 0" + eol));
        hash.AppendData(Encoding.UTF8.GetBytes("// SFTP_END_MARKER 1" + eol));
        return hash.GetHashAndReset();
    }

    private static byte[] CreateEditorLog(string path, int mib, bool korean)
    {
        var eol = korean ? "\r\n" : "\n";
        var prefix = korean ? Encoding.UTF8.GetPreamble() : [];
        byte[] Row(string value, int size, string tail = "") =>
            Encoding.UTF8.GetBytes(value + new string(' ', size - Encoding.UTF8.GetByteCount(value + tail + eol)) + tail + eol);
        var row = Row(korean
            ? "14:12:33.010 INFO 장비 상태 확인 | 센서 온도 정상 | 통신 연결됨 | 데이터 수신 완료"
            : "14:12:33.010 INFO device status | temperature normal | connected | received sample packet", 128);
        var end = Row("SFTP_END_MARKER", 128 - prefix.Length, "0");
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        output.Write(prefix);
        hash.AppendData(prefix);
        for (var i = 1; i < mib * 8192; i++) { output.Write(row); hash.AppendData(row); }
        output.Write(end);
        hash.AppendData(mib < 8 ? Row("SFTP_END_MARKER", 128 - prefix.Length, "1") : end);
        return hash.GetHashAndReset();
    }
}
