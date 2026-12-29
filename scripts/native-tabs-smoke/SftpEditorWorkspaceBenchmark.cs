using System.Diagnostics;
using System.Text.Json;
using Windows.Foundation;

public static partial class StartupHook
{
    // Keep this opt-in; WebView startup and process memory are machine-specific.
    private static async Task<WeakReference[]> MeasureEditorWorkspaceAsync(object host, object tab, string root, bool layout)
    {
        const int count = 8;
        var files = Path.Combine(root, "files", "logs");
        await Task.Run(() =>
        {
            for (var i = 0; i < count; i++)
                CreateEditorSource(Path.Combine(files, $"device{i}.c"), true);
        });
        using var process = Process.GetCurrentProcess();
        var shell = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        long Memory()
        {
            process.Refresh();
            return process.PrivateMemorySize64 / 1048576 + WebPrivateMiB(shell);
        }
        Press(Field(tab, "_files"));
        await Until(() => Field(tab, "_browser") is { } b && Field(b, "_folder") is not null, "Files ready");
        var browser = Field(tab, "_browser");
        await InvokeAsync(browser, "Navigate", "/logs", false);
        var entries = ((Array)Get(Field(browser, "_list"), "ItemsSource")).Cast<object>().Select(row => Get(row, "Entry")).ToArray();
        Check(entries.Length == count, "Eight independent firmware files");
        var editors = new List<object>();
        var opens = new List<long>();
        var switches = new List<long>();
        var editing = new List<long>();
        var closed = new List<WeakReference>();
        async Task<string> Script(object editor, string js)
        {
            var core = Get(Named(editor, "Editor"), "CoreWebView2");
            return await ((IAsyncOperation<string>)Call(core, "ExecuteScriptAsync", js)!).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        async Task Ready(object editor)
        {
            var timer = Stopwatch.StartNew();
            while (!(bool)Field(editor, "_ready") && timer.ElapsedMilliseconds < 10000) await Task.Delay(4);
            Check((bool)Field(editor, "_ready") && Field(host, "_active") == editor, "Selected document ready");
            Check(await Script(editor, "Monaco.editor.getEditors()[0].getModel().getLineCount()") == "10001", "Entire source loaded");
        }
        await Task.Delay(400);
        long baseline = Memory();
        foreach (var entry in entries)
        {
            Call(host, "Select", tab);
            await Task.Delay(100);
            var timer = Stopwatch.StartNew();
            await InvokeAsync(browser, "OpenItemAsync", entry);
            var editor = Field(host, "_active");
            await Ready(editor);
            opens.Add(timer.ElapsedMilliseconds);
            editors.Add(editor);
        }
        await Task.Delay(800);
        var openMiB = Memory() - baseline;
        if (layout)
        {
            await CheckEditorLayoutsAsync(host, editors);
            Call(host, "Select", tab);
            foreach (var editor in editors) await InvokeAsync(host, "CloseTabAsync", editor);
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(Output)!, "editor-benchmark.json"),
                JsonSerializer.Serialize(new { sample = "layout", splitMergeCycles = count - 1, verified = true }));
            return [];
        }
        for (var i = 0; i < count * 2; i++)
        {
            var editor = editors[i % count];
            var timer = Stopwatch.StartNew();
            Call(host, "Select", editor);
            await Ready(editor);
            switches.Add(timer.ElapsedMilliseconds);
            await Task.Delay(60);
        }
        const string view = "Monaco.editor.getEditors()[0]";
        for (var i = 0; i < count; i++)
        {
            var editor = editors[i];
            var timer = Stopwatch.StartNew();
            Call(host, "Select", editor);
            await Ready(editor);
            await Script(editor, $"{view}.trigger('keyboard','type',{{text:'{i}'}})");
            editing.Add(timer.ElapsedMilliseconds);
            await Until(() => (bool)Get(editor, "Dirty"), "Independent dirty flag");
        }
        await Task.Delay(800);
        var editedMiB = Memory() - baseline;
        var surfaces = editors.Select(e => Get(e, "Surface")).Distinct().Count();
        Check(surfaces == 1 && await Script(editors[^1], "Monaco.editor.getModels().length") == count.ToString(),
            "Eight modified files use one WebView with independent models");
        // Switch again before the previous view has acknowledged the model.
        // Check both identity and edits after each burst, not only the tab label.
        for (var pass = 0; pass < count; pass++)
        {
            for (var step = 1; step <= count; step++)
            {
                Call(host, "Select", editors[(pass + step * 3) % count]);
                if (step % 3 != 0) await Task.Delay(4);
            }
            var last = editors[pass];
            await Ready(last);
            Check(await Script(last, view + ".getModel().uri.authority") == JsonSerializer.Serialize(Get(last, "DocumentId")) &&
                await Script(last, $"{view}.getModel().getLineContent(1).startsWith('{pass}')") == "true",
                "Rapid switch restores the selected tab's own dirty model");
        }
        for (var i = 0; i < count; i++)
        {
            var editor = editors[i];
            Call(host, "Select", editor);
            await Ready(editor);
            Check(await Script(editor, $"{view}.getModel().getLineContent(1).startsWith('{i}')") == "true", "Unsaved text belongs to the selected file");
            await Script(editor, view + ".trigger('keyboard','undo')");
            await Until(() => !(bool)Get(editor, "Dirty"), "Undo returns to this file's original");
            closed.Add(new(editor));
            closed.Add(new(Get(Field(editor, "_file"), "Text")));
        }
        Call(host, "Select", tab);
        foreach (var editor in editors) await InvokeAsync(host, "CloseTabAsync", editor);
        editors.Clear();
        await Task.Delay(1200);
        var closedMiB = Memory() - baseline;
        var list = Field(browser, "_list");
        Set(list, "SelectedIndex", -1);
        Set(list, "SelectedIndex", 0);
        await Task.Delay(600);
        var preview = Field(host, "_editorPreview");
        Check(preview is not null, "File selection prepared one empty surface");
        var preparedMiB = Memory() - baseline;
        var warm = Stopwatch.StartNew();
        await InvokeAsync(browser, "OpenItemAsync", entries[0]);
        var reopened = Field(host, "_active");
        await Ready(reopened);
        var warmOpenMs = warm.ElapsedMilliseconds;
        Check(Get(reopened, "Surface") == preview, "Opening uses the prepared surface");
        Call(host, "Select", tab);
        await InvokeAsync(host, "CloseTabAsync", reopened);
        Set(list, "SelectedIndex", 1);
        await Until(() => Field(host, "_editorPreview") is not null, "Prepared another blank surface");
        await Until(() => Field(host, "_editorPreview") is null, "Unused warm-up expires");
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(Output)!, "editor-benchmark.json"),
            JsonSerializer.Serialize(new { baseline, opens, switches, editing, surfaces, openMiB, editedMiB, closedMiB, preparedMiB, warmOpenMs }));
        return closed.ToArray();
    }
}
