using System.Collections;
using System.Text.Json;
using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    // Resize the disposable window, never the WebView. A fixed WebView would float
    // in the center of the tab and hide regressions in the real stretch layout.
    private static void ResizeTerminalWindow(object host, int width, int height)
    {
        var scale = (double)Get(Get(Field(host, "_layout"), "XamlRoot"), "RasterizationScale");
        Call(Get(host, "AppWindow"), "Resize", new Windows.Graphics.SizeInt32(
            (int)Math.Round(width * scale), (int)Math.Round(height * scale)));
    }

    private static void CheckTerminalFit(object tab, object view)
    {
        var origin = (Point)Call(Call(view, "TransformToVisual", tab)!, "TransformPoint", new Point())!;
        var right = (double)Get(tab, "ActualWidth") - origin.X - (double)Get(view, "ActualWidth");
        var bottom = (double)Get(tab, "ActualHeight") - origin.Y - (double)Get(view, "ActualHeight");
        Check(double.IsNaN((double)Get(view, "Width")) && double.IsNaN((double)Get(view, "Height")) &&
            Math.Abs(origin.X - 4) <= 1 && Math.Abs(right - 4) <= 1 && Math.Abs(bottom - 4) <= 1 &&
            Math.Abs((double)Get(view, "ActualHeight") - (double)Get(Field(tab, "_body"), "ActualHeight")) <= 1,
            "Terminal fills the tab below its toolbar with a small edge inset");
    }

    private static async Task CheckLocalTerminalAsync(object host, object serial, object model)
    {
        // Use cmd.exe's default prompt in this disposable process, even if the test runner has a custom one.
        Environment.SetEnvironmentVariable("PROMPT", null);
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
        var group = Get(model, "TabGroup");
        var tabs = (IList)Get(group, "Tabs");
        var count = tabs.Count;
        Call(host, "AddNew");
        await Task.Delay(550);
        var dialog = Dialog(serial);
        Set(dialog, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        var surface = Named(dialog, "BackgroundElement");
        Set(Named(dialog, "NewSshTab"), "IsChecked", true);
        await Task.Delay(250);
        Set(Named(dialog, "SshSecret"), "Password", "draft");
        Set(Named(dialog, "NewLocalTab"), "IsChecked", true);
        await Task.Delay(300);
        Check((string)Get(Named(dialog, "SshSecret"), "Password") == "", "Switching to local clears the SSH draft password");
        Check(Get(dialog, "DefaultButton").ToString() == "Primary", "Local Enter opens a terminal");
        var selector = Named(dialog, "LocalShell");
        await Until(() => Get(selector, "SelectedItem") is not null, "Automatic shell discovery finished");
        var shells = ((IEnumerable)Get(selector, "ItemsSource")).Cast<object>().ToList();
        var cmd = shells.Single(s => Get(s, "Kind").ToString() == "CommandPrompt");
        Set(selector, "SelectedItem", cmd);
        Set(Named(dialog, "TerminalUseDefault"), "IsChecked", true);
        var folder = Named(dialog, "LocalDirectory");
        Set(folder, "Text", "relative");
        await Until(() => !(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Reject a relative working directory");
        Set(folder, "Text", "");
        await CaptureElementAsync(surface, "local-setup.png");
        Check((double)Get(surface, "ActualWidth") <= 361, "Local setup fits the existing dialog");
        Check(Get(Named(dialog, "LocalName"), "PlaceholderText").Equals(Get(cmd, "Name")), "Empty name previews the shell name");
        var project = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Firmware")).FullName;
        Set(folder, "Text", project);
        await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Working folder accepted");
        Confirm(dialog);
        await Until(() => Field(host, "_active") != serial, "Local page added");
        var tab = Field(host, "_active");
        Check(Get(tab, "TabLabel").Equals(Get(cmd, "Name")) && Get(Get(host, "Shells"), "Default").Equals(cmd),
            "Chosen default and shell label match");
        Check(tab.GetType().Name == "LocalTerminalTab" && tabs.Count == count && Get(group, "Active") is null,
            "A local shell is not a serial or automation target");
        var terminal = Field(tab, "_terminal");
        var view = Get(terminal, "View");
        Set(view, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        await Until(() => (bool)Field(tab, "_hasOutput") || Field(tab, "_lifetime") is null, "Local start finished");
        Check((bool)Field(tab, "_hasOutput"), "Local session started: " + Get(tab, "Status"));
        var web = Get(view, "CoreWebView2");
        async Task<string> Js(string js) => await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", js)!;
        async Task ExpectAsync(string expression, string reason, object? target = null)
        {
            for (var i = 0; i < 100; i++)
            {
                if (await (IAsyncOperation<string>)Call(target ?? web, "ExecuteScriptAsync", expression)! == "true")
                {
                    Checks.Add(reason);
                    return;
                }
                await Task.Delay(60);
            }
            throw new TimeoutException(reason + " / " + Get(tab, "Status"));
        }
        const string screen = "Array.from({length:terminal.buffer.active.length},(_,i)=>terminal.buffer.active.getLine(i).translateToString(true)).join('\\n')";
        static string Prompt(string path) => $"{screen}.split('\\n').join('').includes({JsonSerializer.Serialize(Path.TrimEndingDirectorySeparator(path) + ">")})";
        await ExpectAsync($"session > 0 && {Prompt(project)}", "Command Prompt shows the selected working folder");
        await ExpectAsync("terminal.options.windowsPty.backend === 'conpty'", "Local grid uses the ConPTY layout");
        CheckTerminalFit(tab, view);
        if (Environment.GetEnvironmentVariable("SERIAL_TABS_PROGRAMS") == "1")
        {
            await CheckTerminalProgramsAsync(host, serial, tab, view, web);
            return;
        }
        var firstColumns = (int)Get(terminal, "Columns");
        await Js("terminal.input('set BOARD=STM32\\recho %BOARD% ready\\r',true)");
        await ExpectAsync($"{screen}.includes('STM32 ready')", "User input reaches the shell and returns expanded output");
        ResizeTerminalWindow(host, 760, 480);
        await Until(() => (int)Get(terminal, "Columns") != firstColumns, "Terminal publishes resized grid");
        CheckTerminalFit(tab, view);
        await ExpectAsync("surface.offsetLeft === 10 && surface.offsetTop === 8 && surface.clientWidth === innerWidth - 14 && surface.clientHeight === innerHeight - 12",
            "Text keeps its inset inside the resized terminal");
        await Task.Delay(250);
        await Js("terminal.input('cls\\rver\\recho %BOARD% ready\\recho 한글 입력 확인\\r',true)");
        await ExpectAsync($"{screen}.includes('STM32 ready') && {screen}.includes('한글 입력 확인')", "UTF-8 output after resize");
        await ExpectAsync(Prompt(project), "The example keeps the real path after clearing and resizing");
        await Task.Delay(300);
        var capture = web.GetType().GetMethod("CapturePreviewAsync")!;
        using var stream = new InMemoryRandomAccessStream();
        await (IAsyncAction)capture.Invoke(web, [Enum.Parse(capture.GetParameters()[0].ParameterType, "Png"), stream])!;
        await WritePngAsync(stream, "local-cmd.png");
        var toolbar = Get(Get(Field(tab, "_status"), "Parent"), "Parent");
        Set(toolbar, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        ResizeTerminalWindow(host, 564, 460);
        await Until(() => (double)Get(toolbar, "ActualWidth") <= 560, "Compact terminal toolbar in a narrow window");
        CheckTerminalFit(tab, view);
        await CaptureElementAsync(toolbar, "terminal-toolbar.png");
        var running = Field(tab, "_live");
        var resume = Field(tab, "_resume");
        await Js("post('input',{data:'x'.repeat(65537)})");
        await Until(() => (bool)Get(running, "InputPaused") && Get(resume, "Visibility").ToString() == "Visible",
            "Input overflow pauses the command line without killing the terminal");
        await CaptureElementAsync(toolbar, "terminal-paused.png");
        Check(!(bool)Get(Field(tab, "_status"), "IsTextTrimmed"), "Input warning fits the compact toolbar");
        Press(resume);
        await Until(() => !(bool)Get(running, "InputPaused") && Get(resume, "Visibility").ToString() == "Collapsed",
            "Explicitly resumed after checking the incomplete command");
        await Js("terminal.input('echo %BOARD% resumed\\r',true)");
        await ExpectAsync($"{screen}.includes('STM32 resumed')", "Recovery keeps the existing shell and environment");
        Check(Field(tab, "_live") == running, "No shell restart during overload recovery");
        ResizeTerminalWindow(host, 980, 660);
        await Until(() => (double)Get(view, "ActualWidth") > 900, "Terminal expands with the window");
        CheckTerminalFit(tab, view);
        if (Environment.GetEnvironmentVariable("SERIAL_TABS_CONTROL_CLI") is { Length: > 0 } client)
            await CheckTerminalControlAsync(host, serial, tab, toolbar, web, client);
        var choose = Named(toolbar, "TerminalChoose");
        Press(choose);
        var menu = await WaitForMenuAsync(choose, "Shell menu opened");
        await CaptureElementAsync(menu, "terminal-choices.png");
        Check(Named(menu, "TerminalDefaults") is not null, "Menu has a separate default shell choice");
        var active = Field(tab, "_lifetime");
        var selected = Named(menu, "TerminalNewCommandPrompt");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), selected)!, "Invoke");
        await Until(() => Field(host, "_active") != tab, "Selected shell opened in its own tab");
        var fromMenu = Field(host, "_active");
        await Until(() => (bool)Field(fromMenu, "_hasOutput"), "Shell from menu started");
        Check(Get(Get(fromMenu, "Profile"), "Shell").Equals(cmd), "Menu honors explicit shell choice");
        var oldSurface = Field(fromMenu, "_terminal");
        var lost = oldSurface.GetType().GetMethod("HandleProcessFailure", Members)!;
        void Simulate(string reason) => lost.Invoke(oldSurface, [Enum.Parse(lost.GetParameters()[0].ParameterType, reason)]);
        Simulate("RenderProcessUnresponsive");
        Check((bool)Get(oldSurface, "CanReuse"), "Temporary unresponsiveness keeps the session");
        Simulate("RenderProcessExited");
        await Until(() => Field(fromMenu, "_lifetime") is null && !(bool)Get(oldSurface, "CanReuse"),
            "Renderer failure stops the affected shell");
        Press(Field(fromMenu, "_action"));
        await Until(() => (bool)Field(fromMenu, "_hasOutput") && Field(fromMenu, "_terminal") != oldSurface,
            "Restart replaces failed WebView");
        Check((bool)Field(oldSurface, "_closed") && Tree(fromMenu).Count(x => x.GetType().Name == "WebView2") == 1,
            "One live WebView after restart");
        var stop = Field(fromMenu, "_action");
        Press(stop);
        await Task.Delay(450);
        Confirm(Dialog(serial));
        await Until(() => Field(fromMenu, "_lifetime") is null && !(bool)Get(fromMenu, "HasDialog"),
            "User stop after recovery completed");
        await InvokeAsync(host, "CloseTabAsync", fromMenu);
        Check(Field(host, "_active") == tab && Field(tab, "_lifetime") == active, "Menu left original shell intact");
        var settings = InvokeAsync(tab, "ShowTabSettingsAsync");
        await Task.Delay(450);
        var change = Dialog(serial);
        Set(Named(change, "LocalDirectory"), "Text", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        Confirm(change);
        await Task.Delay(500);
        Check(FindOpenDialog(serial) == change && Field(tab, "_lifetime") == active,
            "A missing replacement folder cannot terminate the current session");
        Call(change, "Hide");
        await settings;
        Press(Named(toolbar, "TerminalNew"));
        await Until(() => Field(host, "_active") != tab, "Toolbar + adds a new shell");
        var extra = Field(host, "_active");
        await Until(() => (bool)Field(extra, "_hasOutput"), "Extra shell started");
        Check(Get(Get(extra, "Profile"), "Shell").Equals(cmd) &&
            (string)Get(Get(extra, "Profile"), "WorkingDirectory") == AppContext.BaseDirectory,
            "Toolbar uses saved default and application directory");
        var extraWeb = Get(Get(Field(extra, "_terminal"), "View"), "CoreWebView2");
        await ExpectAsync($"session > 0 && {Prompt(AppContext.BaseDirectory)}", "Default prompt shows the executable folder", extraWeb);
        await (IAsyncOperation<string>)Call(extraWeb, "ExecuteScriptAsync", "terminal.input('exit 18\\r',true)")!;
        await Until(() => Field(extra, "_lifetime") is null, "Second shell exited");
        await InvokeAsync(host, "CloseTabAsync", extra);
        Check(Field(host, "_active") == tab && Field(tab, "_lifetime") == active, "Original session kept running");
        var search = Field(tab, "_find");
        Press(search);
        await ExpectAsync("!document.getElementById('find').hidden", "Local search opens");
        await Js("tools.close()");
        Call(host, "Select", serial);
        Check(!(bool)Get(terminal, "Active"), "Background shell has no keyboard ownership");
        await Js("post('input', {data:'exit 9\\r'})");
        await Task.Delay(200);
        Call(host, "Select", tab);
        await ExpectAsync("session > 0", "Inactive input did not exit the shell");
        await Js("terminal.input('echo interrupted',true); terminal.input('\\x03',true)");
        await Task.Delay(150);
        await Js("terminal.input('echo %BOARD% done\\rexit 23\\r',true)");
        await Until(() => Field(tab, "_lifetime") is null, "Local exit completes");
        Check(Get(tab, "Status").ToString()!.Contains("23"), "Local exit code visible");
        await ExpectAsync($"!session && {screen}.includes('STM32 done')", "Final output stays available");
        await InvokeAsync(host, "CloseTabAsync", tab);
        Call(host, "Reopen");
        var reopened = Field(host, "_active");
        Check(Get(reopened, "Profile").Equals(Get(tab, "Profile")) && Field(reopened, "_lifetime") is null,
            "Reopen restores only local settings");
        Press(Field(reopened, "_action"));
        await Until(() => (bool)Field(reopened, "_hasOutput"), "Start after reopen");
        var closing = InvokeAsync(host, "CloseTabAsync", reopened);
        await Task.Delay(450);
        Confirm(Dialog(serial));
        await closing;
        Check(Field(reopened, "_lifetime") is null && Field(host, "_active") == serial && tabs.Count == count,
            "Confirmed close stops the shell and returns to the serial tab");
    }
}
