using System.Collections;
using Windows.Foundation;

public static partial class StartupHook
{
    private static async Task CheckSplitDirectionsAsync(object host, List<object> tabs, nint app)
    {
        var layout = Field(host, "_workspace");
        var items = (IDictionary)Field(host, "_items");
        var workspace = Field(host, "_pages");
        var preview = Field(host, "_preview");
        var drop = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
        var original = tabs[0];
        var moving = tabs[1];
        var vm = Field(moving, "_viewModel");
        var commands = Get(vm, "Commands");
        var draft = (string)Get(commands, "CurrentCommandText");
        var terminal = Get(Field(moving, "XtermLogWebView"), "CoreWebView2");
        var serial = Field(vm, "_serialService");
        var generation = Get(serial, "ReceiveSessionGeneration");
        var received = (long)Get(serial, "ReceivedByteCount");
        int Count() => ((IList)Field(host, "_bars")).Count;
        Rect Bounds(object element) => (Rect)Call(Call(element, "TransformToVisual", workspace)!,
            "TransformBounds", new Rect(0, 0, (double)Get(element, "ActualWidth"), (double)Get(element, "ActualHeight")))!;
        void Undo()
        {
            Call(layout, "Undo");
            Call(host, "RefreshWorkspace");
        }

        foreach (var (direction, x, y) in new[] { ("Left", .10, .50), ("Right", .90, .50),
                     ("Top", .50, .14), ("Bottom", .50, .90) })
        {
            Rect shown = default;
            if (app != 0)
            {
                await DragGroupAsync(app, items[moving]!, original, x, y, inspectDrop: () =>
                {
                    Check(Get(preview, "Visibility").ToString() == "Visible" &&
                        Get(Field(host, "_dropTarget"), "Side").ToString() == direction, "Drop preview " + direction);
                    shown = Bounds(preview);
                });
            }
            else Call(host, "MoveTab", moving, original, Enum.Parse(drop, direction), -1);
            await Until(() => Count() == 2 && Field(host, "_active") == moving, "Select moved tab " + direction);
            await Task.Delay(300);
            var a = Bounds(original);
            var b = Bounds(moving);
            var seam = direction switch
            {
                "Left" => b.Right - a.Left, "Right" => a.Right - b.Left,
                "Top" => b.Bottom - a.Top, _ => a.Bottom - b.Top
            };
            Check(Math.Abs(seam) < 1 && Get(preview, "Visibility").ToString() == "Collapsed",
                "Adjacent panes after " + direction);
            if (app != 0)
                Check(Math.Abs(shown.X - b.X) < 1 && Math.Abs(shown.Y - b.Y) < 1 &&
                    Math.Abs(shown.Width - b.Width) < 1 && Math.Abs(shown.Height - b.Height) < 1,
                    "Preview matches the new pane " + direction);
            Check((string)Get(Field(moving, "CommandTextBox"), "Text") == draft &&
                (bool)Get(vm, "IsConnected") && Equals(Get(serial, "ReceiveSessionGeneration"), generation) &&
                ReferenceEquals(terminal, Get(Field(moving, "XtermLogWebView"), "CoreWebView2")),
                "Same editor, session and terminal after " + direction);
            if (direction == "Left")
            {
                Check((string)Get(vm, "SelectedActualPortName") == "MOCK", "Test TX stays on MOCK");
                Set(commands, "CurrentCommandText", "SPLIT-TX");
                Call(Get(vm, "SendCommand"), "Execute", new object?[] { null });
                await Until(() => (int)Get(vm, "LastTxByteCount") >= 8 && (string)Get(commands, "CurrentCommandText") == "",
                    "MOCK send completed in the new pane");
                Set(commands, "CurrentCommandText", draft);
            }
            if (app != 0)
                await DragGroupAsync(app, items[moving]!, original, .5, .5);
            else Call(host, "MoveTab", moving, original, Enum.Parse(drop, "Center"), -1);
            Check(Count() == 1 && Field(host, "_active") == moving, "Merge prunes empty group " + direction);
            Undo();
            Undo();
            await Task.Delay(300);
            Check(Count() == 1 && Field(host, "_active") == original, "Restore original layout " + direction);
        }
        Call(host, "Select", moving);
        await Task.Delay(600);
        var content = await (IAsyncOperation<string>)Call(terminal, "ExecuteScriptAsync",
            "Array.from({length:terminal.buffer.active.length},(_,i)=>terminal.buffer.active.getLine(i).translateToString(true)).join('')")!;
        Check(content.Contains("SPLIT-TX") && content.Contains("MOCK") && (long)Get(serial, "ReceivedByteCount") > received,
            "TX and continuing RX survive repeated split and merge");
        Call(host, "Select", original);
    }
}
