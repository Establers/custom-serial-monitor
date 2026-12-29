using Windows.Foundation;

public static partial class StartupHook
{
    // Same eight-file fixture as the performance sample. The number of
    // surfaces, rather than process memory timings, is the regression gate.
    private static async Task CheckEditorLayoutsAsync(object host, IReadOnlyList<object> tabs)
    {
        var anchor = tabs[0];
        var workspace = Field(host, "_workspace");
        var drop = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
        void Split(object tab) => Call(host, "MoveTab", tab, anchor, Enum.Parse(drop, "Right"), -1);
        void Merge()
        {
            Call(workspace, "Merge");
            Call(host, "RefreshWorkspace");
        }
        int Count() => tabs.Select(tab => Get(tab, "Surface")).Distinct().Count();
        bool Ready(object tab) => (bool)Field(tab, "_ready") && Get(Get(tab, "Surface"), "Current") == tab;
        async Task<string> Eval(object tab, string js)
        {
            var web = Get(Named(tab, "Editor"), "CoreWebView2");
            return await ((IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", js)!).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        const string view = "Monaco.editor.getEditors()[0]";
        Call(host, "Select", anchor);
        await Until(() => Ready(anchor), "Anchor ready");
        await Eval(anchor, view + ".setPosition({lineNumber:101,column:1})");
        await Eval(anchor, "document.dispatchEvent(new KeyboardEvent('keydown',{key:'z',altKey:true}))");
        foreach (var tab in tabs.Skip(1))
        {
            Split(tab);
            await Until(() => Ready(tab) && Ready(anchor) && Count() == 2, "Two panes have independent views");
            Check(await Eval(tab, view + ".getLayoutInfo().isViewportWrapping") == "false",
                "Split neighbor keeps its own word wrap setting");
            Merge();
            await Until(() => Count() == 1, "Pristine tabs share one surface after merge");
            Call(host, "Select", anchor);
            await Until(() => Ready(anchor), "Anchor ready again");
            Check(await Eval(anchor, "remoteEditor.lines()[0]") == "101", "Merge preserves cursor position");
            Check(await Eval(anchor, view + ".getLayoutInfo().isViewportWrapping") == "true",
                "Merge preserves word wrap on the original tab");
        }

        // Have both models carry edits so the transfer cannot use an untouched
        // neighbor. Refuse the snapshot just once without killing the renderer.
        var other = tabs[1];
        foreach (var tab in new[] { other, anchor })
        {
            Call(host, "Select", tab);
            await Until(() => Ready(tab), "Ready for split rollback");
            await Eval(tab, view + ".setPosition({lineNumber:1,column:1});" +
                view + ".trigger('keyboard','type',{text:'X'})");
            await Until(() => (bool)Get(tab, "Dirty"), "Draft ready");
        }
        // Inject the same notification into the terminal and the shared
        // editor without crashing an actual WebView2 process.
        var surface = Get(anchor, "Surface");
        var terminal = Field(Get(Get(anchor, "Owner"), "SourceTab"), "_terminal");
        var kind = surface.GetType().GetMethod("HandleProcessFailure", Members)!.GetParameters()[0].ParameterType;
        foreach (var name in new[] { "GpuProcessExited", "UtilityProcessExited", "FrameRenderProcessExited", "RenderProcessUnresponsive" })
        {
            var failure = Enum.Parse(kind, name);
            Call(surface, "HandleProcessFailure", failure);
            Call(terminal, "HandleProcessFailure", failure);
            Check((bool)Get(terminal, "CanReuse") && (bool)Get(surface, "Usable") &&
                new[] { other, anchor }.All(tab => (bool)Get(tab, "Dirty") && (bool)Get(Named(tab, "SaveButton"), "IsEnabled")),
                name + " preserves the connection and both editable drafts");
        }
        await Eval(anchor, """
            (() => {
              const transfer = remoteEditor.transfer;
              remoteEditor.transfer = () => { remoteEditor.transfer = transfer; return null; };
            })()
            """);
        Split(other);
        await Until(() => Ready(other) && Count() == 1 && !(bool)Field(other, "_failed"),
            "Refused split returns to the original working editor");
        Check((bool)Get(Named(other, "SaveButton"), "IsEnabled"), "Recovered draft can still be saved");
        foreach (var tab in new[] { other, anchor })
        {
            Call(host, "Select", tab);
            await Until(() => Ready(tab), "Recovered model selected");
            Check(await Eval(tab, view + ".getModel().getLineContent(1).startsWith('X')") == "true",
                "Refused split keeps both drafts");
            await Eval(tab, view + ".trigger('keyboard','undo')");
            await Until(() => !(bool)Get(tab, "Dirty"), "Undo history survives failed split");
        }
    }
}
