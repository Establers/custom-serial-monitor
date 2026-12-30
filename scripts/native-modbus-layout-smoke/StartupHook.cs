using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Foundation;
using Windows.Graphics;

// Runs native layout assertions in a disposable portable-app child process.
// Default fixtures need no desktop input. The opt-in dialog-keyboard fixture
// waits for operator input; neither path connects COM ports or saves profiles.
public static partial class StartupHook
{
    private static string Output => Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_RESULT")!;
    private static readonly List<object> Results = [];
    private static readonly List<string> Issues = [];
    private static readonly HashSet<string> SeenIssues = [];
    private static readonly Dictionary<string, object> TrimmedText = [];
    private static object? Startup;
    private static long? FinalWrittenByteCount;
    private static string Case = "startup";
    private static object Host = null!, Root = null!;
    private static Type FindType(string name) => AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetType(name, false)).First(t => t is not null)!;
    private static object New(string name, params object?[] args) => Activator.CreateInstance(FindType(name), args)!;
    private static object? P(object o, string name) => o.GetType().GetProperty(name)?.GetValue(o);
    private static double N(object o, string name) => System.Convert.ToDouble(P(o, name) ?? 0);
    private static void S(object o, string name, object? value)
    {
        var p = o.GetType().GetProperty(name)!;
        if (value is not null && !p.PropertyType.IsInstanceOfType(value))
            value = p.PropertyType.IsEnum ? Enum.Parse(p.PropertyType, value.ToString()!) : System.Convert.ChangeType(value, Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType);
        p.SetValue(o, value);
    }
    private static object? Call(object o, string name, params object?[] args)
    {
        var method = o.GetType().GetMethods().First(m => m.Name == name && m.GetParameters().Length == args.Length &&
            m.GetParameters().Select((p, i) => args[i] is null || p.ParameterType.IsInstanceOfType(args[i])).All(x => x));
        return method.Invoke(o, args);
    }
    private static object Field(object o, string name) => o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(o)!;
    private static IEnumerable<object> Tree(object parent)
    {
        yield return parent;
        var helper = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper");
        var count = (int)helper.GetMethod("GetChildrenCount")!.Invoke(null, [parent])!;
        for (var i = 0; i < count; i++)
            foreach (var child in Tree(helper.GetMethod("GetChild")!.Invoke(null, [parent, i])!)) yield return child;
    }
    private static void Issue(string text)
    {
        if (SeenIssues.Add(Case + ": " + text)) Issues.Add(Case + ": " + text);
    }
    private static void Save(string? fatal = null)
    {
        if (Startup is null) Issue("required application startup state was not captured before layout fixtures");
        File.WriteAllText(Output + ".tmp", JsonSerializer.Serialize(new { startup = Startup, finalSerialWrittenByteCount = FinalWrittenByteCount, cases = Results, issues = Issues, trimmedText = TrimmedText.Values, fatal }, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(Output + ".tmp", Output, true);
    }
    private static T StartupProperty<T>(object source, string name) => P(source, name) is T value
        ? value : throw new InvalidOperationException($"Application startup property {source.GetType().Name}.{name} is missing or has an unexpected type.");
    private static void VerifyStartup(object mainModel)
    {
        var protocol = P(mainModel, "Protocol") ?? throw new InvalidOperationException("Application startup has no Protocol view-model.");
        var monitor = P(mainModel, "Modbus") ?? throw new InvalidOperationException("Application startup has no Modbus view-model.");
        var analyzer = P(protocol, "Analyzer") ?? throw new InvalidOperationException("Application startup has no protocol analyzer.");
        var serial = Field(mainModel, "_serialService");
        var connected = StartupProperty<bool>(mainModel, "IsConnected");
        var selectedViewIndex = StartupProperty<int>(protocol, "SelectedViewIndex");
        var selectedProtocolIndex = StartupProperty<int>(protocol, "SelectedProtocolIndex");
        var isRegisterMonitorSelected = StartupProperty<bool>(protocol, "IsRegisterMonitorSelected");
        var analyzerEnabled = StartupProperty<bool>(analyzer, "Enabled");
        var modbusBusy = StartupProperty<bool>(monitor, "IsBusy");
        var writtenByteCount = StartupProperty<long>(serial, "WrittenByteCount");
        var passed = !connected && selectedViewIndex == 0 && selectedProtocolIndex == 0 &&
            !isRegisterMonitorSelected && !analyzerEnabled && !modbusBusy && writtenByteCount == 0;
        Startup = new
        {
            passed, connected, selectedViewIndex, selectedProtocolIndex, isRegisterMonitorSelected,
            analyzerEnabled, modbusBusy, writtenByteCount,
            deviceViewLabel = P(protocol, "ModbusReadWriteViewLabel"),
            packetViewLabel = P(protocol, "ModbusPacketViewLabel")
        };
        if (!passed)
            throw new InvalidOperationException("Application startup must select the disabled protocol view with analysis off, no active Modbus operation and zero written serial bytes.");
    }
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER") is "rule-colors" or "protocol-insights" or "protocol-requests" or "monitor-setup")
            AppContext.SetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", true);
        _ = Task.Run(AttachAsync);
    }

    private static async Task AttachAsync()
    {
        try
        {
            for (var i = 0; i < 300; i++)
            {
                var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Microsoft.UI.Xaml.Application", false)).FirstOrDefault(t => t is not null);
                var app = type?.GetProperty("Current")?.GetValue(null);
                var window = app?.GetType().GetField("_window", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(app);
                if (window is not null)
                {
                    var queue = P(window, "DispatcherQueue")!;
                    var enqueue = queue.GetType().GetMethods().First(m => m.Name == "TryEnqueue" && m.GetParameters().Length == 1);
                    Action action = () => _ = Run(window);
                    enqueue.Invoke(queue, [Delegate.CreateDelegate(enqueue.GetParameters()[0].ParameterType, action.Target, action.Method)]);
                    return;
                }
                await Task.Delay(100);
            }
            throw new TimeoutException("Application window was not constructed.");
        }
        catch (Exception e) { Save(e.ToString()); Environment.Exit(2); }
    }

    private static object MonitorSettings()
    {
        var settings = New("SerialMonitor.WinUI.Models.ModbusMonitorSettings");
        S(settings, "UnitId", 247); S(settings, "Function", 3); S(settings, "Address", 65400);
        S(settings, "Quantity", 80); S(settings, "IntervalMs", 60000); S(settings, "TimeoutMs", 10000);
        var itemsProperty = settings.GetType().GetProperty("Items")!;
        var items = (IList)Activator.CreateInstance(itemsProperty.PropertyType)!;
        var itemType = itemsProperty.PropertyType.GetGenericArguments()[0];
        for (var i = 0; i < 20; i++)
        {
            var item = Activator.CreateInstance(itemType)!;
            S(item, "Address", 65400 + i); S(item, "Name", "긴 항목 이름 / long register name " + new string('X', 48) + i);
            items.Add(item);
        }
        S(settings, "Items", items);
        return settings;
    }
    private static object PollingSettings()
    {
        var settings = New("SerialMonitor.WinUI.Models.ModbusPollingSettings");
        var groups = (IList)P(settings, "Groups")!;
        var groupType = groups.GetType().GetGenericArguments()[0];
        for (var i = 0; i < 20; i++)
        {
            var group = Activator.CreateInstance(groupType)!;
            S(group, "Id", "layout-group-" + i); S(group, "Name", "긴 그룹 이름 / long device group " + new string('G', 48) + i);
            S(group, "Settings", MonitorSettings()); groups.Add(group);
        }
        S(settings, "SelectedGroupId", "layout-group-0");
        return settings;
    }
    private static object CommandSettings()
    {
        var type = FindType("SerialMonitor.WinUI.Models.ModbusCommandSettings");
        var settings = JsonSerializer.Deserialize(File.ReadAllText(Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_COMMANDS")!), type)!;
        var commands = (IList)P(settings, "Commands")!;
        var first = commands[0]!;
        S(first, "Name", "긴 명령 이름 / long command " + new string('C', 48));
        S(settings, "SelectedCommandId", P(first, "Id"));
        var steps = (IList)P(first, "Steps")!;
        var prototype = steps[0]!;
        while (steps.Count < 32)
        {
            var step = Call(prototype, "Clone")!;
            S(step, "Name", "긴 단계 이름 / long command step " + new string('S', 48) + steps.Count);
            steps.Add(step);
        }
        return settings;
    }
    private static string Lines => string.Join("\n", Enumerable.Range(0, 40).Select(i => $"{i}=긴 상태 이름 / long decoded status {new string('V', 32)}"));
    private static async Task Settle(object element)
    {
        Call(element, "UpdateLayout");
        await Task.Delay(100);
        Call(element, "UpdateLayout");
    }
    private static bool Visible(object e)
    {
        if (N(e, "ActualWidth") <= 0 || N(e, "ActualHeight") <= 0) return false;
        var parent = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetParent")!;
        for (object? current = e; current is not null; current = parent.Invoke(null, [current]))
            if (P(current, "Visibility")?.ToString() == "Collapsed") return false;
        return true;
    }
    private static Size MeasureText(object source, string text, double width)
    {
        var probe = New("Microsoft.UI.Xaml.Controls.TextBlock");
        S(probe, "Text", text);
        foreach (var p in new[] { "FontSize", "FontFamily", "FontWeight", "FontStyle" })
            if (P(source, p) is { } value) S(probe, p, value);
        if (P(source, "TextWrapping") is { } wrapping) S(probe, "TextWrapping", wrapping);
        if (N(source, "LineHeight") > 0) S(probe, "LineHeight", N(source, "LineHeight"));
        Call(probe, "Measure", new Size(width, double.PositiveInfinity));
        return (Size)P(probe, "DesiredSize")!;
    }
    private static void CheckTextAndButtons(object root)
    {
        foreach (var e in Tree(root).Where(Visible))
        {
            if (FindType("Microsoft.UI.Xaml.Controls.ComboBox").IsInstanceOfType(e) &&
                P(e, "Padding") is { } selectorPadding && Math.Abs(N(selectorPadding, "Left") - 5) > 0.01)
                Issue($"dropdown left padding {N(selectorPadding, "Left"):F1} != 5 DIP");
            string? savedName = null;
            if (e.GetType().Name == "ListViewItem" && P(e, "Content") is { } item)
                savedName = (P(item, "Summary") ?? P(item, "DisplayName")) as string;
            if (e.GetType().Name == "ComboBox" && P(e, "SelectedItem") is { } selected && P(e, "DisplayMemberPath") is string path && path.Length > 0)
                savedName = P(selected, path) as string;
            if (e.GetType().Name == "ComboBox" && P(e, "SelectedItem") is string option &&
                MeasureText(e, option, double.PositiveInfinity).Width > N(e, "ActualWidth") - 40 + 2)
            {
                var tooltip = HasTooltip(e, option);
                TrimmedText[Case + ":" + option] = new { name = Case, text = option, tooltip };
                if (!tooltip) Issue("long selected option has no full-text tooltip: " + option);
            }
            if (savedName?.Contains("긴 ", StringComparison.Ordinal) == true)
            {
                var needed = MeasureText(e, savedName, double.PositiveInfinity);
                var available = N(e, "ActualWidth") - (e.GetType().Name == "ComboBox" ? 40 : 12);
                if (needed.Width > available + 2)
                {
                    var tooltip = HasTooltip(e, savedName) || (e.GetType().Name == "ListViewItem" && Tree(e).Any(child => HasTooltip(child, savedName)));
                    TrimmedText[Case + ":" + savedName] = new { name = Case, text = savedName, tooltip };
                    if (!tooltip) Issue("saved name exceeds its visible row without a full-text tooltip: " + savedName[..Math.Min(90, savedName.Length)]);
                }
            }
            if (e.GetType().Name == "TextBlock" && P(e, "Text") is string text && text.Length > 0)
            {
                // Geometry alone can pass when a headerless control's inherited
                // HeaderTemplate renders its entire view-model as extra text.
                // Check the real visual output as well as its measured bounds.
                if (text.StartsWith("SerialMonitor.WinUI.ViewModels.", StringComparison.Ordinal))
                    Issue("internal view-model type rendered in the UI: " + text);
                if (N(e, "MaxLines") > 0 || P(e, "TextTrimming")?.ToString() != "None")
                {
                    var natural = MeasureText(e, text, double.PositiveInfinity);
                    if (P(e, "IsTextTrimmed") is true || natural.Width > N(e, "ActualWidth") + 2)
                    {
                        var tooltip = HasTooltip(e, text);
                        TrimmedText[Case + ":" + text] = new { name = Case, text, tooltip };
                        if (text.Contains("긴 ", StringComparison.Ordinal) && !tooltip)
                            Issue("ellipsized saved name has no full-text tooltip: " + text[..Math.Min(90, text.Length)]);
                    }
                    continue;
                }
                var wrap = P(e, "TextWrapping")?.ToString() != "NoWrap";
                // ActualWidth is layout-rounded. Avoid wrapping a final glyph
                // again just because the rounded width lost a fraction of a DIP.
                var needed = MeasureText(e, text, wrap ? N(e, "ActualWidth") + 2 : double.PositiveInfinity);
                if (!wrap && needed.Width > N(e, "ActualWidth") + 2)
                    Issue($"text width {N(e, "ActualWidth"):F1} < {needed.Width:F1}: {text[..Math.Min(90, text.Length)]}");
                if (needed.Height > N(e, "ActualHeight") + 2)
                    Issue($"text height {N(e, "ActualHeight"):F1} < {needed.Height:F1}: {text[..Math.Min(90, text.Length)]}");
            }
            if (e.GetType().Name == "Button" && P(e, "Content") is string label && label.Length > 0)
            {
                var needed = MeasureText(e, label, double.PositiveInfinity);
                var padding = P(e, "Padding")!; var border = P(e, "BorderThickness")!;
                var available = N(e, "ActualWidth") - N(padding, "Left") - N(padding, "Right") - N(border, "Left") - N(border, "Right");
                if (needed.Width > available + 2) Issue($"button label width {available:F1} < {needed.Width:F1}: {label}");
                if (needed.Height > N(e, "ActualHeight") + 2) Issue("button label height: " + label);
            }
        }
    }
    private static bool HasTooltip(object element, string? requiredText = null)
    {
        var tooltip = FindType("Microsoft.UI.Xaml.Controls.ToolTipService").GetMethod("GetToolTip")!;
        var parent = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetParent")!;
        object? current = element;
        for (var depth = 0; current is not null && depth < 64; depth++, current = parent.Invoke(null, [current]))
            if (tooltip.Invoke(null, [current]) is { } value)
            {
                var text = (P(value, "Content") ?? value).ToString();
                if (!string.IsNullOrWhiteSpace(text) && (requiredText is null || text.Contains(requiredText, StringComparison.Ordinal))) return true;
            }
        return false;
    }
    private static async Task<List<object>> CheckScrolls(object root)
    {
        var measurements = new List<object>();
        foreach (var scroll in Tree(root).Where(e => e.GetType().Name == "ScrollViewer" && Visible(e)).ToArray())
        {
            var name = P(scroll, "Name")?.ToString() ?? "";
            if (N(scroll, "ScrollableWidth") > 2 && P(scroll, "HorizontalScrollBarVisibility")?.ToString() == "Disabled")
                Issue($"horizontal overflow in {name}: {N(scroll, "ScrollableWidth"):F1}");
            if (N(scroll, "ScrollableWidth") > 2 && P(scroll, "HorizontalScrollBarVisibility")?.ToString() is "Auto" or "Visible")
            {
                Call(scroll, "ChangeView", (double?)N(scroll, "ScrollableWidth"), null, null, true);
                await Settle(scroll);
                // TextBox may bring its caret back into view after ChangeView.
                // Exercise its public selection API before judging an internal viewport.
                object? caretOwner = null;
                var selectionStart = 0; var selectionLength = 0;
                if (Math.Abs(N(scroll,"HorizontalOffset")-N(scroll,"ScrollableWidth")) > 2)
                {
                    caretOwner = Tree(root).FirstOrDefault(e => e.GetType().Name == "TextBox" && Tree(e).Contains(scroll));
                    if (caretOwner is not null)
                    {
                        selectionStart = (int)P(caretOwner,"SelectionStart")!;
                        selectionLength = (int)P(caretOwner,"SelectionLength")!;
                        Call(caretOwner,"Focus",Enum.Parse(FindType("Microsoft.UI.Xaml.FocusState"),"Programmatic"));
                        Call(caretOwner,"Select",((string)P(caretOwner,"Text")!).Length,0);
                        await Settle(scroll);
                    }
                }
                if (Math.Abs(N(scroll, "HorizontalOffset") - N(scroll, "ScrollableWidth")) > 2) Issue("cannot reach horizontal scroll end in " + name);
                measurements.Add(new { name, horizontal = true, viewport = N(scroll, "ViewportWidth"), extent = N(scroll, "ExtentWidth"), reached = N(scroll, "HorizontalOffset") });
                if (caretOwner is not null) Call(caretOwner,"Select",selectionStart,selectionLength);
                Call(scroll, "ChangeView", (double?)0, null, null, true);
                await Settle(scroll);
            }
            var end = N(scroll, "ScrollableHeight");
            if (end <= 1) continue;
            Call(scroll, "ChangeView", null, (double?)end, null, true);
            await Settle(scroll);
            if (Math.Abs(N(scroll, "VerticalOffset") - N(scroll, "ScrollableHeight")) > 2)
                Issue($"cannot reach scroll end in {name}: {N(scroll, "VerticalOffset"):F1}/{N(scroll, "ScrollableHeight"):F1}");
            var content = P(scroll, "Content");
            if (content is not null && P(content, "Children") is IEnumerable children)
            {
                var last = children.Cast<object>().LastOrDefault(Visible);
                if (last is not null)
                {
                    var transform = Call(last, "TransformToVisual", scroll)!;
                    var bounds = (Rect)Call(transform, "TransformBounds", new Rect(0, 0, N(last, "ActualWidth"), N(last, "ActualHeight")))!;
                    if (bounds.Bottom > N(scroll, "ActualHeight") + 2)
                        Issue($"last content remains below {name} at scroll end: {bounds.Bottom:F1}/{N(scroll, "ActualHeight"):F1}");
                }
            }
            measurements.Add(new { name, viewport = N(scroll, "ViewportHeight"), extent = N(scroll, "ExtentHeight"), reached = N(scroll, "VerticalOffset") });
            CheckTextAndButtons(root);
            if (name == "EditorScroll" && Case.StartsWith("items-long-", StringComparison.Ordinal))
                await CaptureDialog(root, Case + "-value-names");
            Call(scroll, "ChangeView", null, (double?)0, null, true);
            await Settle(scroll);
        }
        return measurements;
    }
    private static async Task CheckNumericInputs(object root)
    {
        var invalidPaste = Case.Contains("-error", StringComparison.Ordinal);
        foreach (var input in Tree(root).Where(e => e.GetType().Name == "TextBox" && Visible(e) && P(e, "AcceptsReturn") is false).ToArray())
        {
            var text = P(input, "Text")?.ToString() ?? "";
            if (!Regex.IsMatch(text, @"^[+-]?(?:0[xX][0-9A-Fa-f]{1,8}|[0-9]{1,10})$")) continue;
            Call(input, "Focus", Enum.Parse(FindType("Microsoft.UI.Xaml.FocusState"), "Programmatic"));
            await Settle(input);
            var viewport = Tree(input).FirstOrDefault(e => e.GetType().Name == "ScrollViewer" && P(e, "Name")?.ToString() == "ContentElement");
            if (viewport is not null && N(viewport, "ExtentWidth") > N(viewport, "ViewportWidth") + 2)
            {
                // Invalid pastes are not length-limited. Verify the caret can
                // reveal their end instead of requiring an arbitrarily wide field.
                if (invalidPaste && P(input, "IsReadOnly") is false)
                {
                    S(input, "SelectionStart", text.Length); S(input, "SelectionLength", 0);
                    await Settle(input);
                    if (N(viewport, "HorizontalOffset") + 2 < N(viewport, "ScrollableWidth") || P(input, "Text")?.ToString() != text)
                        Issue("invalid numeric paste cannot be reached intact: " + text);
                }
                else Issue($"focused numeric input clips {text}: {N(viewport, "ExtentWidth"):F1}/{N(viewport, "ViewportWidth"):F1}");
            }
        }
    }
    private static string? FieldCaption(object input)
    {
        var properties = FindType("Microsoft.UI.Xaml.Automation.AutomationProperties");
        var label = properties.GetMethod("GetLabeledBy")!.Invoke(null, [input]);
        return label is not null ? P(label, "Text")?.ToString() : properties.GetMethod("GetName")!.Invoke(null, [input])?.ToString();
    }
    private static List<object> CheckFormGrids(object root)
    {
        var measurements = new List<object>();
        var gridType = FindType("Microsoft.UI.Xaml.Controls.Grid");
        int Cell(object element, string property) => (int)gridType.GetMethod("Get" + property)!.Invoke(null, [element])!;
        Rect Bounds(object element, object relativeTo) => (Rect)Call(Call(element, "TransformToVisual", relativeTo)!,
            "TransformBounds", new Rect(0, 0, N(element, "ActualWidth"), N(element, "ActualHeight")))!;
        var getParent = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetParent")!;
        object FormScope(object element)
        {
            for (var current = getParent.Invoke(null, [element]); current is not null && !ReferenceEquals(current, root); current = getParent.Invoke(null, [current]))
                if (current.GetType().Name == "Expander") return current;
            return root;
        }
        var rails = new Dictionary<object, (double Left, double Width)>();
        foreach (var grid in Tree(root).Where(e => e.GetType().Name == "Grid" && P(e, "Tag")?.ToString() == "CompactFormGrid" && Visible(e)))
        {
            var columns = ((IEnumerable)P(grid, "ColumnDefinitions")!).Cast<object>().ToArray();
            var left = Bounds(grid, root).Left;
            var scope = FormScope(grid);
            if (!rails.TryGetValue(scope, out var rail)) rails[scope] = rail = (left, N(grid, "ActualWidth"));
            if (Math.Abs(left - rail.Left) > 2) Issue($"form left rail differs: {left:F1}/{rail.Left:F1}");
            if (Math.Abs(N(grid, "ActualWidth") - rail.Width) > 2) Issue("form right rails do not align");
            var stacked = columns.Length == 1;
            var expectedLabelWidth = root.GetType().Name == "LogRuleDialog" ? 92 : 128;
            if (!stacked && Math.Abs(N(columns[0], "ActualWidth") - expectedLabelWidth) > 1)
                Issue($"form label column is not {expectedLabelWidth} DIP");
            if (P(grid, "Name")?.ToString() == "TargetSettingsForm")
            {
                var items = Tree(root).FirstOrDefault(e => P(e, "Name")?.ToString() == "ItemsButton");
                var groups = Tree(root).FirstOrDefault(e => P(e, "Name")?.ToString() == "GroupsButton");
                if (items is not null && groups is not null)
                {
                    var formBounds = Bounds(grid, root);
                    if (Math.Abs(formBounds.Left - Bounds(items, root).Left) > 1 || Math.Abs(formBounds.Right - Bounds(groups, root).Right) > 1)
                        Issue("target settings inputs do not align with the footer buttons");
                }
            }
            if (Math.Abs(N(grid, "ColumnSpacing") - 8) > 1 || Math.Abs(N(grid, "RowSpacing") - 4) > 1)
                Issue("form spacing differs from the shared grid");
            var children = ((IEnumerable)P(grid, "Children")!).Cast<object>().Where(Visible).ToArray();
            var inputEdges = new List<object>();
            foreach (var input in children.Where(e => e.GetType().Name is "TextBox" or "ComboBox" or "ToggleSwitch"))
            {
                var column = Cell(input, "Column");
                var needsFullWidth = P(input, "AcceptsReturn") is true || P(grid, "Name")?.ToString() == "DiagnosticRow";
                if (stacked != needsFullWidth) Issue($"unexpected label placement for {FieldCaption(input)}");
                var labelRow = Cell(input, "Row") - (stacked ? 1 : 0);
                var labelColumn = column - (stacked ? 0 : 1);
                var label = children.FirstOrDefault(e => e.GetType().Name == "TextBlock" &&
                    Cell(e, "Column") == labelColumn && Cell(e, "Row") == labelRow);
                if (label is null) { Issue($"missing adjacent label for {FieldCaption(input)}"); continue; }
                var fieldBounds = Bounds(input, grid); var labelBounds = Bounds(label, grid);
                if (stacked)
                {
                    if (Math.Abs(labelBounds.Left) > 1 || Math.Abs(fieldBounds.Left) > 1 ||
                        Math.Abs(fieldBounds.Top - labelBounds.Bottom - 4) > 1 || Math.Abs(fieldBounds.Width - rail.Width) > 1)
                        Issue($"stacked field must fill the form 4 DIP below its label: {P(label, "Text")}");
                }
                else
                {
                    var expectedLeft = columns.Take(column).Sum(c => N(c, "ActualWidth")) + column * 8;
                    // TextBlock.ActualWidth reports the ink width, not its allocated column.
                    var labelLeft = expectedLeft - 8 - N(columns[labelColumn], "ActualWidth");
                    if (Math.Abs(fieldBounds.Left - expectedLeft) > 1 || Math.Abs(labelBounds.Left - labelLeft) > 1 ||
                        labelBounds.Right > fieldBounds.Left - 7)
                        Issue($"form input or label exceeds its column: {P(label, "Text")}");
                    if (Math.Abs(fieldBounds.Top + fieldBounds.Height / 2 - labelBounds.Top - labelBounds.Height / 2) > 1)
                        Issue($"form label is not vertically centered: {P(label, "Text")}");
                }
                var span = Cell(input, "ColumnSpan");
                var allocatedWidth = columns.Skip(column).Take(span).Sum(c => N(c, "ActualWidth")) + (span - 1) * 8;
                if (fieldBounds.Width > allocatedWidth + 2)
                    Issue("form input exceeds its allocated column");
                if (input.GetType().Name is "TextBox" or "ComboBox" && Math.Abs(fieldBounds.Width - allocatedWidth) > 1)
                    Issue($"form input does not reach its column's right edge: column {column}, {fieldBounds.Width:F1}/{allocatedWidth:F1}");
                if (P(input, "Header") is not null) Issue("paired form input still has a separate native header");
                if (input.GetType().Name is "TextBox" or "ComboBox" && P(input, "AcceptsReturn") is not true && Math.Abs(N(input, "ActualHeight") - 24) > 1)
                    Issue($"compact input height differs from 24 DIP: {N(input, "ActualHeight"):F1}");
                var automation = FieldCaption(input);
                if (string.IsNullOrWhiteSpace(automation) || automation != P(label, "Text")?.ToString()) Issue("form input lost its accessible label");
                if (input.GetType().Name is "TextBox" or "ComboBox")
                    inputEdges.Add(new { column, label = automation, width = fieldBounds.Width, allocatedWidth, rightGap = allocatedWidth - fieldBounds.Width });
            }
            measurements.Add(new { left, width = N(grid, "ActualWidth"), stacked, firstColumn = N(columns[0], "ActualWidth"), fields = inputEdges.Count, inputEdges });
        }
        return measurements;
    }
    private static object CheckClosedViewCaption(object view)
    {
        var model = P(view, "DataContext") ?? throw new InvalidOperationException("Default Protocol view has no data context.");
        var expected = StartupProperty<string>(model, "ModbusReadWriteViewLabel");
        var selector = Field(view, "PresentationSelector");
        var selectedIndex = StartupProperty<int>(selector, "SelectedIndex");
        var dropDownOpen = StartupProperty<bool>(selector, "IsDropDownOpen");
        if (selectedIndex != 2 || StartupProperty<int>(model, "SelectedViewIndex") != 2)
            Issue("default-view selector does not select the device-monitor view");
        if (dropDownOpen) Issue("default-view selector was already open before its closed caption was inspected");
        if (string.IsNullOrWhiteSpace(expected)) Issue("default-view expected caption is empty");
        Rect Bounds(object element) => (Rect)Call(Call(element, "TransformToVisual", view)!, "TransformBounds",
            new Rect(0, 0, N(element, "ActualWidth"), N(element, "ActualHeight")))!;
        object Geometry(Rect bounds) => new { left = bounds.Left, top = bounds.Top, width = bounds.Width, height = bounds.Height };
        var selectorBounds = Bounds(selector);
        var getParent = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetParent")!;
        bool InClosedSelector(object element)
        {
            // Popup items can retain nonzero layout geometry while closed.
            // Only accept text in the visible selection presenter itself.
            object? current = element;
            var insideSelector = false;
            for (var depth = 0; current is not null && depth < 128; depth++, current = getParent.Invoke(null, [current]))
            {
                if (current.GetType().Name is "ComboBoxItem" or "Popup" or "PopupRoot") return false;
                if (P(current, "Visibility")?.ToString() == "Collapsed" || P(current, "Opacity") is double opacity && opacity <= 0) return false;
                if (ReferenceEquals(current, selector)) insideSelector = true;
                if (ReferenceEquals(current, view)) return insideSelector;
            }
            return false;
        }
        var captions = new List<object>();
        foreach (var text in Tree(selector).Where(e => e.GetType().Name == "TextBlock" &&
            P(e, "Text") is string actual && actual == expected && Visible(e) && InClosedSelector(e)))
        {
            var bounds = Bounds(text);
            var left = Math.Max(0, Math.Max(bounds.Left, selectorBounds.Left));
            var top = Math.Max(0, Math.Max(bounds.Top, selectorBounds.Top));
            var right = Math.Min(N(view, "ActualWidth"), Math.Min(bounds.Right, selectorBounds.Right));
            var bottom = Math.Min(N(view, "ActualHeight"), Math.Min(bounds.Bottom, selectorBounds.Bottom));
            var visibleBounds = new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
            var needed = MeasureText(text, expected, double.PositiveInfinity);
            if (P(text, "IsTextTrimmed") is true || visibleBounds.Width <= 0 || visibleBounds.Height <= 0 ||
                visibleBounds.Width + 2 < needed.Width || visibleBounds.Height + 2 < needed.Height) continue;
            captions.Add(new { text = P(text, "Text"), bounds = Geometry(bounds), visibleBounds = Geometry(visibleBounds) });
        }
        if (dropDownOpen || !Visible(selector) || captions.Count == 0)
            Issue("closed default-view selector has no visible device-monitor caption: " + expected);
        return new { expected, selectedIndex, dropDownOpen, selectorBounds = Geometry(selectorBounds), captions };
    }
    private static async Task<object> CheckViewOptionAvailability(object view)
    {
        var model = P(view, "DataContext") ?? throw new InvalidOperationException("Protocol view has no data context.");
        var selector = Field(view, "PresentationSelector");
        var source = P(model, "PresentationOptions") ?? throw new InvalidOperationException("Protocol view has no presentation options.");
        var options = ((IEnumerable)source).Cast<object>().ToArray();
        if (options.Length != 5)
        {
            Issue("presentation availability requires five stable source options");
            return new { optionCount = options.Length };
        }
        var original = options.Select(option => StartupProperty<bool>(option, "IsEnabled")).ToArray();
        if (original.Any(enabled => !enabled)) Issue("idle presentation options were not all enabled before the binding probe");
        var monitor = P(model, "Modbus") ?? throw new InvalidOperationException("Presentation availability probe has no Modbus view-model.");
        var admission = monitor.GetType().GetField("_operationAdmitted", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Presentation availability probe cannot find the monitor admission flag.");
        if (admission.GetValue(monitor) is not bool originalAdmission || originalAdmission || StartupProperty<bool>(monitor, "IsBusy"))
            throw new InvalidOperationException("Presentation availability probe requires an idle monitor with no admitted operation.");
        var phases = new List<object>();
        async Task Capture(string phase, bool[] expected, bool expectedBusy = false)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            object?[] containers = [];
            bool?[] actual = [];
            bool[] sourceEnabled = [];
            bool[] visible = [];
            for (var attempt = 0; attempt < 30; attempt++)
            {
                await Settle(selector);
                containers = Enumerable.Range(0, 5).Select(index => Call(selector, "ContainerFromIndex", index)).ToArray();
                actual = containers.Select(container => container is null ? (bool?)null : StartupProperty<bool>(container, "IsEnabled")).ToArray();
                visible = containers.Select(container => container is not null && Visible(container)).ToArray();
                sourceEnabled = options.Select(option => StartupProperty<bool>(option, "IsEnabled")).ToArray();
                if ((expectedBusy || StartupProperty<bool>(selector, "IsDropDownOpen") && visible.All(value => value)) &&
                    actual.Select((value, index) => value == expected[index]).All(value => value) && sourceEnabled.SequenceEqual(expected)) break;
            }
            var currentSource = P(model, "PresentationOptions");
            var currentOptions = currentSource is IEnumerable entries ? entries.Cast<object>().ToArray() : [];
            var stableSource = ReferenceEquals(source, currentSource) && currentOptions.Length == options.Length &&
                currentOptions.Select((option, index) => ReferenceEquals(option, options[index])).All(value => value);
            var selectedIndex = StartupProperty<int>(selector, "SelectedIndex");
            var modelSelectedViewIndex = StartupProperty<int>(model, "SelectedViewIndex");
            var dropDownOpen = StartupProperty<bool>(selector, "IsDropDownOpen");
            var modbusBusy = StartupProperty<bool>(monitor, "IsBusy");
            phases.Add(new
            {
                phase, expected, sourceEnabled, containerIsEnabled = actual, containersVisible = visible,
                stableSource, selectedIndex, modelSelectedViewIndex, dropDownOpen, modbusBusy, waitMilliseconds = timer.ElapsedMilliseconds
            });
            if (!stableSource) Issue("presentation options changed identity during availability phase " + phase);
            if (containers.Any(container => container is null) || !expectedBusy && (!dropDownOpen || visible.Any(value => !value)))
                Issue("five visible native presentation containers were not realized during availability phase " + phase);
            if (!sourceEnabled.SequenceEqual(expected)) Issue("source presentation availability did not match phase " + phase);
            if (actual.Where((value, index) => value != expected[index]).Any())
                Issue("native presentation container IsEnabled did not follow source phase " + phase);
            if (selectedIndex != 2 || modelSelectedViewIndex != 2)
                Issue("presentation selection changed during availability phase " + phase);
            if (modbusBusy != expectedBusy) Issue("monitor busy state did not match availability phase " + phase);
        }
        try
        {
            S(selector, "IsDropDownOpen", true);
            await Capture("idle", [true, true, true, true, true]);
            // Hold the real busy calculation across the app's periodic Refresh.
            // Admission alone runs no service operation and sends no bytes.
            admission.SetValue(monitor, true);
            Call(monitor, "Refresh");
            await Capture("protocol-options-disabled", [false, false, false, false, false], expectedBusy: true);
            admission.SetValue(monitor, originalAdmission);
            Call(monitor, "Refresh");
            S(selector, "IsDropDownOpen", true);
            await Capture("restored", [true, true, true, true, true]);
        }
        finally
        {
            admission.SetValue(monitor, originalAdmission);
            S(selector, "IsDropDownOpen", false);
            Call(monitor, "Refresh");
            if (StartupProperty<int>(selector, "SelectedIndex") != 2 || StartupProperty<int>(model, "SelectedViewIndex") != 2)
            {
                Issue("presentation selection changed before availability cleanup");
                S(model, "SelectedViewIndex", 2);
                S(selector, "SelectedIndex", 2);
            }
            await Settle(selector);
        }
        var closed = !StartupProperty<bool>(selector, "IsDropDownOpen");
        var finalSelectedIndex = StartupProperty<int>(selector, "SelectedIndex");
        if (!closed || finalSelectedIndex != 2 || StartupProperty<int>(model, "SelectedViewIndex") != 2)
            Issue("presentation availability probe did not leave the device view selected with its popup closed");
        return new { simulatedAdmissionOnly = true, originalAdmission, original, phases, closed, finalSelectedIndex };
    }
    private static async Task<object> CheckGroupNavigation(object dialog)
    {
        var model = P(dialog, "Model")!;
        var list = Field(dialog, "GroupList");
        var groups = (IList)P(model, "Groups")!;
        var getAutomationName = FindType("Microsoft.UI.Xaml.Automation.AutomationProperties").GetMethod("GetName")!;
        object? unitInput = null;
        var states = new List<object>();
        object? Group(object? entry) => entry is null ? null : P(entry, "Group");
        string? Id(object? entry) => Group(entry) is { } group ? P(group, "Id")?.ToString() : null;
        bool SelectionMatches() => ReferenceEquals(P(list, "SelectedItem"), P(model, "SelectedGroup"));
        void Check(bool condition, string message) { if (!condition) Issue("group navigation: " + message); }
        void Capture(string phase)
        {
            Check(unitInput is not null && P(unitInput, "Text")?.ToString() == P(model, "UnitText")?.ToString(),
                "visible unit input differs from the draft during " + phase);
            states.Add(new
            {
                phase, groupCount = groups.Count, modelSelectedId = Id(P(model, "SelectedGroup")),
                listSelectedId = Id(P(list, "SelectedItem")), selectionMatches = SelectionMatches(),
                name = P(model, "NameText"), unit = P(model, "UnitText"), unitInputText = unitInput is null ? null : P(unitInput, "Text"),
                error = P(model, "Error"), draftDirty = Field(model, "_draftDirty")
            });
        }
        async Task Turns() { await Settle(dialog); await Settle(dialog); }
        for (var attempt = 0; attempt < 20 && (P(dialog, "IsLoaded") is not true || !Visible(list) || !SelectionMatches()); attempt++)
            await Settle(dialog);
        if (P(dialog, "IsLoaded") is not true || !Visible(list) || groups.Count < 2 || P(model, "SelectedGroup") is null)
        {
            Issue("group navigation dialog/list was not ready with two groups");
            return new { ready = false, states };
        }
        unitInput = Tree(dialog).FirstOrDefault(element => element.GetType().Name == "TextBox" &&
            getAutomationName.Invoke(null, [element])?.ToString() == P(model, "UnitLabel")?.ToString());
        var count = groups.Count;
        var firstId = Id(groups[0]);
        var second = groups[1]!;
        S(model, "NameText", "Navigation saved first");
        S(list, "SelectedItem", second); // Exercise the actual TwoWay ListView binding.
        await Turns();
        Check(P(Group(groups[0])!, "Name")?.ToString() == "Navigation saved first" && Id(groups[0]) == firstId,
            "valid name edit was not included before selecting another row");
        Check(ReferenceEquals(P(model, "SelectedGroup"), second) && SelectionMatches(), "valid navigation left model and list selection different");
        Capture("valid-navigation");

        S(model, "UnitText", "248");
        S(list, "SelectedItem", groups[0]);
        await Turns();
        var invalidError = P(model, "Error")?.ToString();
        Check(P(model, "UnitText")?.ToString() == "248" && !string.IsNullOrEmpty(invalidError), "invalid navigation lost its field or validator error");
        Check(ReferenceEquals(P(model, "SelectedGroup"), second) && SelectionMatches(), "invalid navigation did not restore the rejected visible selection");
        Capture("invalid-navigation-restored");
        Call(model, "NewGroup");
        await Turns();
        Check(groups.Count == count && P(model, "UnitText")?.ToString() == "248" &&
            P(model, "Error")?.ToString() == invalidError && ReferenceEquals(P(model, "SelectedGroup"), second) && SelectionMatches(),
            "New discarded an invalid draft or its selected group");
        Capture("invalid-new-rejected");

        S(model, "UnitText", "2");
        S(model, "NameText", "Navigation saved second");
        Call(model, "NewGroup");
        await Turns();
        Check(P(Group(groups[1])!, "Name")?.ToString() == "Navigation saved second" &&
            P(P(Group(groups[1])!, "Settings")!, "UnitId") is 2, "New did not include the corrected group");
        Check(groups.Count == count && P(model, "SelectedGroup") is null && P(list, "SelectedItem") is null &&
            Field(model, "_draftDirty") is false && P(model, "Error")?.ToString() == "", "New did not leave a clean unselected draft");
        Capture("corrected-new-included");
        Call(model, "NewGroup");
        Call(model, "NewGroup");
        await Turns();
        Check(groups.Count == count && Field(model, "_draftDirty") is false && P(model, "SelectedGroup") is null && SelectionMatches(),
            "repeated untouched New created phantom groups");
        Capture("untouched-new-repeat");

        // Invoke the production Unloaded handler, without claiming an actual
        // visual unload, before an already queued restore callback can execute.
        S(list, "SelectedItem", groups[1]);
        await Turns();
        S(model, "UnitText", "248");
        S(list, "SelectedItem", groups[0]);
        if (Field(dialog, "_restoreQueued") is not true)
            dialog.GetType().GetMethod("GroupSelection_Changed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, [list, null]);
        var queued = Field(dialog, "_restoreQueued") is true;
        var beforeGeneration = (int)Field(dialog, "_selectionGeneration");
        var visibleBeforeUnloadHandler = P(list, "SelectedItem");
        var differedBeforeUnloadHandler = !SelectionMatches();
        dialog.GetType().GetMethod("Dialog_Unloaded", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(dialog, [dialog, New("Microsoft.UI.Xaml.RoutedEventArgs")]);
        var afterGeneration = (int)Field(dialog, "_selectionGeneration");
        await Turns();
        var staleCallbackLeftSelection = ReferenceEquals(P(list, "SelectedItem"), visibleBeforeUnloadHandler);
        Check(queued && afterGeneration == beforeGeneration + 1 && Field(dialog, "_restoreQueued") is false && staleCallbackLeftSelection,
            "Unloaded generation did not invalidate the queued selection callback");
        var unloadGeneration = new
        {
            handlerInvokedByReflection = true, actualVisualUnload = false, queued, beforeGeneration, afterGeneration,
            differedBeforeUnloadHandler, staleCallbackLeftSelection
        };
        Capture("unloaded-handler-generation");
        S(model, "UnitText", "2");
        Call(model, "NewGroup");
        await Turns();
        return new { ready = true, offlinePrivateDialog = true, states, unloadGeneration };
    }
    private static async Task<object?> CheckDialogFooter(object root)
    {
        if (P(root, "DefaultButton") is not { } originalDefault) return null;
        if (Case.StartsWith("dialog-footer-confirm-", StringComparison.Ordinal) && originalDefault.ToString() != "Primary")
            Issue("Product deletion and restore must default to confirmation");
        if (root.GetType().Name == "ModbusDeviceEditorDialog" &&
            (originalDefault.ToString() != "Primary" || P(Field(root, "JsonEditor"), "AcceptsReturn") is not true))
            Issue("The product editor must default to Save and allow newlines in JSON");
        async Task Turns() { await Task.Delay(20); Call(root, "UpdateLayout"); }
        var buttons = Tree(root).Where(e => e.GetType().Name == "Button" && Visible(e) &&
            P(e, "Name")?.ToString() is "PrimaryButton" or "SecondaryButton" or "CloseButton").ToArray();
        if (buttons.Length == 0) Issue("dialog footer has no visible buttons");
        var commandSpace = Tree(root).First(e => P(e, "Name")?.ToString() == "CommandSpace");
        var padding = P(commandSpace, "Padding")!;
        if (new[] { "Left", "Top", "Right", "Bottom" }.Any(side => Math.Abs(N(padding, side) - 12) > 0.1))
            Issue("dialog footer padding differs from the shared 12 DIP inset");
        var measurements = new List<object>();
        var vsm = FindType("Microsoft.UI.Xaml.VisualStateManager").GetMethod("GoToState")!;
        foreach (var defaultButton in new[] { "None", "Primary", "Secondary", "Close" })
        {
            S(root, "DefaultButton", defaultButton);
            await Turns();
            foreach (var button in buttons)
            {
                var name = P(button, "Name")!.ToString()!;
                if (P(button, "IsEnabled") is true)
                    Call(button, "Focus", Enum.Parse(FindType("Microsoft.UI.Xaml.FocusState"), "Keyboard"));
                await Turns();
                vsm.Invoke(null, [root, defaultButton == "None" ? "NoDefaultButton" : defaultButton + "AsDefaultButton", false]);
                await Turns();
                foreach (var state in new[] { "Normal", "PointerOver", "Pressed", "Disabled" })
                {
                    vsm.Invoke(null, [button, state, false]);
                    Call(root, "UpdateLayout");
                    var width = N(button, "ActualWidth"); var height = N(button, "ActualHeight");
                    if (Math.Abs(height - 24) > 1) Issue($"{name} height changes from 24 DIP ({defaultButton}/{state}: {height})");
                    if (buttons.Any(other => Math.Abs(N(other, "ActualWidth") - width) > 1 || Math.Abs(N(other, "ActualHeight") - height) > 1))
                        Issue($"dialog footer buttons differ in size ({defaultButton}/{state})");
                    if (!ReferenceEquals(P(button, "Style"), P(root, name + "Style")))
                        Issue($"{name} style replaced on focus/default change ({defaultButton}/{state})");
                    measurements.Add(new { name, defaultButton, state, width, height });
                    if (defaultButton == "Close" && name == "CloseButton" && state == "Pressed" &&
                        (Case.StartsWith("sensor-value",StringComparison.Ordinal) || Case.Contains("confirm-Dark",StringComparison.Ordinal)))
                        await CaptureDialog(root,Case+"-cancel-pressed");
                }
                vsm.Invoke(null, [button, P(button, "IsEnabled") is true ? "Normal" : "Disabled", false]);
            }
        }
        S(root, "DefaultButton", originalDefault);
        await Turns();
        return measurements;
    }
    private static async Task CaptureDialog(object root, string name)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") != "1") return;
        var surface = Tree(root).First(e => P(e,"Name")?.ToString() == "BackgroundElement");
        await CaptureElement(surface, name);
    }
    private static async Task CaptureElement(object surface, string name)
    {
        var bitmap = New("Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap");
        await (IAsyncAction)Call(bitmap,"RenderAsync",surface)!;
        var pixels = await (IAsyncOperation<Windows.Storage.Streams.IBuffer>)Call(bitmap,"GetPixelsAsync")!;
        using var reader = Windows.Storage.Streams.DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)(int)P(bitmap,"PixelWidth")!, (uint)(int)P(bitmap,"PixelHeight")!,96,96,bytes);
        await encoder.FlushAsync();
        using var encoded = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await encoded.LoadAsync((uint)stream.Size);
        var png = new byte[stream.Size]; encoded.ReadBytes(png);
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(Output)!,name+".png"),png);
    }
    private static async Task FooterDialog(object dialog, string name)
    {
        var filter = Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER");
        if (!string.IsNullOrEmpty(filter) && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
        Case = name; var before = Issues.Count;
        S(dialog, "XamlRoot", P(Root, "XamlRoot"));
        Call(dialog, "ShowAsync");
        try
        {
            await Settle(dialog);
            if (name.StartsWith("dialog-footer-sequence-", StringComparison.Ordinal))
            {
                if (N(P(dialog, "Content")!, "ScrollableHeight") > 1)
                    Issue("the standard sequence form should show the memo field without scrolling");
                var fields = Tree(dialog).Where(Visible).ToArray();
                var selector = fields.First(e => e.GetType().Name == "ComboBox");
                var inset = N(P(selector, "Padding")!, "Left");
                foreach (var input in fields.Where(e => e.GetType().Name == "TextBox"))
                {
                    var textInset = N(P(input, "BorderThickness")!, "Left") + N(P(input, "Padding")!, "Left");
                    if (Math.Abs(textInset - inset) > 0.01)
                        Issue($"{FieldCaption(input)} text inset {textInset} differs from selector inset {inset}");
                }
            }
            var formGrids = CheckFormGrids(dialog);
            if (name.StartsWith("dialog-footer-log-navigation", StringComparison.Ordinal))
            {
                var view = P(dialog, "Content")!;
                Rect Bounds(string id)
                {
                    var element = Field(view, id);
                    return (Rect)Call(Call(element, "TransformToVisual", view)!, "TransformBounds",
                        new Rect(0, 0, N(element, "ActualWidth"), N(element, "ActualHeight")))!;
                }
                foreach (var field in new[] { "Date", "Time" })
                {
                    var caption = Field(view, field + "Label");
                    var label = Bounds(field + "Label");
                    var choices = Bounds(field + "Choices");
                    var text = P(caption, "Text")?.ToString() ?? "";
                    var singleLine = MeasureText(caption, text, double.PositiveInfinity);
                    if (text.Length == 0 || label.Height > singleLine.Height + 1 || label.Height > choices.Height + 1 ||
                        P(caption, "IsTextTrimmed") is true)
                        Issue(field + " label is wrapped or clipped");
                    if (field == "Time" && text is not ("시간" or "Time"))
                        Issue("time label should use the short caption at every width");
                    if (choices.Width < 1 || choices.Left <= label.Right || choices.Right > N(view, "ActualWidth") + 1 ||
                        Math.Abs(label.Top + label.Height / 2 - choices.Top - choices.Height / 2) > 1)
                        Issue(field + " selectors do not fit next to their label");
                }
            }
            if (name.StartsWith("dialog-footer-sequence-", StringComparison.Ordinal))
            {
                var expected = name.Contains("-rx-full-", StringComparison.Ordinal) ? 6 : 7;
                if (formGrids.Count != expected) Issue($"expected {expected} visible sequence fields, found {formGrids.Count}");
            }
            var dialogFooter = await CheckDialogFooter(dialog);
            await CaptureDialog(dialog,name);
            var surface = Tree(dialog).First(e => P(e, "Name")?.ToString() == "BackgroundElement");
            if (name.StartsWith("dialog-footer-sequence-rx-", StringComparison.Ordinal))
                await CheckRxWaitMode(dialog, name.Contains("-match-", StringComparison.Ordinal));
            Results.Add(new { name, width = N(surface,"ActualWidth"), height = N(surface,"ActualHeight"), dialogFooter, formGrids, issues = Issues.Count - before });
            Save();
        }
        finally { Call(dialog, "Hide"); await Task.Delay(100); }
    }
    private static async Task CheckRxWaitMode(object dialog, bool early)
    {
        var mode = Tree(dialog).Single(e => e.GetType().Name == "ComboBox" && FieldCaption(e) is "대기 방식" or "Wait mode");
        var delay = Tree(dialog).Single(e => e.GetType().Name == "TextBox" && FieldCaption(e) is "일치 후 대기 (ms)" or "After match (ms)");
        if (N(mode, "SelectedIndex") != (early ? 1 : 0) || Visible(delay) != early)
            Issue("RX wait mode or post-match field visibility did not reflect the saved step");
        S(mode, "SelectedIndex", early ? 0 : 1);
        await Settle(dialog);
        if (Visible(delay) == early) Issue("changing RX wait mode did not toggle the post-match field");
        void SaveStep() => InvokePrimary(dialog);
        S(delay, "Text", "7200001");
        if (!early)
        {
            SaveStep();
            await Settle(dialog);
            if (P(dialog, "Result") is not null) Issue("out-of-range post-match delay was accepted");
            S(delay, "Text", "125");
        }
        SaveStep();
        for (var i = 0; i < 80 && P(dialog, "Result") is null; i++) await Task.Delay(25);
        if (P(dialog, "Result") is not { } result || N(result, "DelayAfterMs") != 7200000 ||
            !Equals(P(result, "DelayAfterMatchMs"), early ? (int?)null : 125))
            Issue("saving the RX step did not persist the selected wait mode and durations");
    }
    private static object SensorConfirmation(string title, string message)
    {
        var view = New("SerialMonitor.WinUI.Views.ModbusSensorView");
        return view.GetType().GetMethod("CreateConfirmationDialog", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(view, [title, message, "모두 복원"])!;
    }

    private static async Task AuditDialogFooters(string suffix, IEnumerable<string> colors)
    {
        var filter = Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER");
        if (!string.IsNullOrEmpty(filter) && !filter.Contains("dialog-footer", StringComparison.OrdinalIgnoreCase)) return;
        // All non-Modbus dialog classes and every plain-dialog button topology.
        // Modbus subclasses are covered by the existing full-content fixtures.
        var now = new DateTimeOffset(2026, 3, 12, 13, 45, 56, TimeSpan.Zero);
        var snapshot = JsonSerializer.Serialize(new { count = 2500, startTime = now.AddDays(-90).ToUnixTimeMilliseconds(),
            endTime = now.ToUnixTimeMilliseconds(), endId = "2500" });
        Func<string, CancellationToken, Task<string>> read = (_, _) => Task.FromResult(snapshot);
        var bridge = New("SerialMonitor.WinUI.Services.XtermLogNavigationBridge", read, null);
        using var model = (IDisposable)New("SerialMonitor.WinUI.ViewModels.LogTimePickerViewModel",
            bridge, null, (Func<DateTimeOffset>)(() => now), TimeZoneInfo.Utc);
        Call(model, "SetActive", true);
        await (Task)Call(model, "PrepareForOpenAsync", CancellationToken.None)!;
        foreach (var narrow in new[] { false, true })
        {
            var navigation = New("SerialMonitor.WinUI.Views.LogNavigationDialog");
            var view = New("SerialMonitor.WinUI.Views.LogNavigationView");
            // A split tab can reach the content minimum even in a large window.
            if (narrow) S(view, "Width", 280d);
            S(view, "ViewModel", model);
            S(navigation, "Title", "로그 위치 이동"); S(navigation, "Content", view);
            S(navigation, "PrimaryButtonText", "이동"); S(navigation, "SecondaryButtonText", "돌아가기"); S(navigation, "CloseButtonText", "취소");
            S(navigation, "DefaultButton", "Primary");
            await FooterDialog(navigation, "dialog-footer-log-navigation" + (narrow ? "-narrow" : "") + suffix);
        }
        var rule = New("SerialMonitor.WinUI.Models.LogRule");
        var sequences = Array.CreateInstance(FindType("SerialMonitor.WinUI.Models.CommandSequence"),0);
        await FooterDialog(New("SerialMonitor.WinUI.Views.LogRuleDialog", rule, colors, sequences), "dialog-footer-log-rule" + suffix);
        await FooterDialog(New("SerialMonitor.WinUI.Views.SequenceStepDialog", New("SerialMonitor.WinUI.Models.CommandSequenceStep"),
            Enum.Parse(FindType("SerialMonitor.WinUI.Models.TxSendMode"),"Terminal"), null), "dialog-footer-sequence-step" + suffix);
        var rx = New("SerialMonitor.WinUI.Models.CommandSequenceStep");
        S(rx, "Kind", "RxCheck"); S(rx, "CommandText", "READY"); S(rx, "DelayAfterMs", 7200000);
        var terminal = Enum.Parse(FindType("SerialMonitor.WinUI.Models.TxSendMode"), "Terminal");
        await FooterDialog(New("SerialMonitor.WinUI.Views.SequenceStepDialog", rx, terminal, null), "dialog-footer-sequence-rx-full" + suffix);
        S(rx, "DelayAfterMatchMs", 7200000);
        await FooterDialog(New("SerialMonitor.WinUI.Views.SequenceStepDialog", rx, terminal, null), "dialog-footer-sequence-rx-match" + suffix);
        foreach (var theme in new[] { "Light", "Dark" })
        foreach (var topology in new[] { "close", "confirm", "three" })
        {
            var dialog = SensorConfirmation("모든 항목을 초기값으로 복원",
                "현재 값 12개를 제품 JSON의 초기값으로 되돌릴까요? 응답은 계속 진행돼요.");
            S(dialog,"RequestedTheme",theme);
            if (topology == "close")
            {
                S(dialog,"PrimaryButtonText",""); S(dialog,"DefaultButton","Close");
            }
            if (topology == "three") S(dialog,"SecondaryButtonText","다른 이름으로 저장");
            await FooterDialog(dialog,"dialog-footer-" + topology + "-" + theme + suffix);
        }
    }
    private static async Task Probe(object root, string name)
    {
        Case = name;
        var before = Issues.Count;
        await Settle(root);
        var dialogFooter = await CheckDialogFooter(root);
        var closedViewCaption = name.StartsWith("default-view", StringComparison.Ordinal) ? CheckClosedViewCaption(root) : null;
        var viewOptionAvailability = name.StartsWith("default-view", StringComparison.Ordinal) ? await CheckViewOptionAvailability(root) : null;
        var groupNavigation = name.StartsWith("groups-navigation", StringComparison.Ordinal) ? await CheckGroupNavigation(root) : null;
        CheckTextAndButtons(root);
        var formGrids = CheckFormGrids(root);
        if ((name.StartsWith("items-") || name.StartsWith("groups-") || name.StartsWith("commands-") ||
             name.StartsWith("packet-") || name.StartsWith("SettingsFlyout")) && formGrids.Count == 0)
            Issue("expected a shared form grid but none was measured");
        await CheckNumericInputs(root);
        var scrolls = await CheckScrolls(root);
        var surface = Tree(root).FirstOrDefault(e => P(e, "Name")?.ToString() == "BackgroundElement") ?? root;
        if (!ReferenceEquals(surface, root))
        {
            var bounds = (Rect)Call(Call(surface, "TransformToVisual", root)!, "TransformBounds", new Rect(0, 0, N(surface, "ActualWidth"), N(surface, "ActualHeight")))!;
            foreach (var button in Tree(root).Where(e => e.GetType().Name == "Button" && Visible(e) && P(e, "Name")?.ToString() is "PrimaryButton" or "CloseButton"))
            {
                var rect = (Rect)Call(Call(button, "TransformToVisual", root)!, "TransformBounds", new Rect(0, 0, N(button, "ActualWidth"), N(button, "ActualHeight")))!;
                if (rect.Top < bounds.Top - 2 || rect.Bottom > bounds.Bottom + 2 || rect.Left < bounds.Left - 2 || rect.Right > bounds.Right + 2)
                    Issue("dialog footer button lies outside the dialog surface: " + P(button, "Name"));
            }
        }
        var xamlRoot = P(root, "XamlRoot") ?? throw new InvalidOperationException($"{name}: inspected content was detached before measurement completed.");
        Results.Add(new { name, width = N(surface, "ActualWidth"), height = N(surface, "ActualHeight"), rasterizationScale = N(xamlRoot, "RasterizationScale"), dialogFooter, closedViewCaption, viewOptionAvailability, groupNavigation, formGrids, scrolls, issues = Issues.Count - before });
        Save();
    }
    private static void InvokePrimary(object dialog)
    {
        // Validation can rebuild the footer. Resolve the current button and
        // keep its peer alive through this invocation only.
        var primary = Tree(dialog).First(e => e.GetType().Name == "Button" && P(e, "Name")?.ToString() == "PrimaryButton");
        var peer = New("Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer", primary);
        var invoke = Call(peer, "GetPattern", Enum.Parse(FindType("Microsoft.UI.Xaml.Automation.Peers.PatternInterface"), "Invoke"))!;
        FindType("Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider").GetMethod("Invoke")!.Invoke(invoke, null);
        GC.KeepAlive(peer);
    }

    private static async Task Dialog(object dialog, string name, Action<object>? configure = null,
        Func<object, Task>? afterCapture = null)
    {
        var filter = Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER");
        if (!string.IsNullOrEmpty(filter) && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
        S(dialog, "XamlRoot", P(Root, "XamlRoot"));
        configure?.Invoke(P(dialog, "Model")!);
        var operation = Call(dialog, "ShowAsync")!;
        try
        {
            if (name.Contains("advanced", StringComparison.Ordinal))
            {
                await Settle(dialog);
                foreach (var expander in Tree(dialog).Where(e => e.GetType().Name == "Expander")) S(expander, "IsExpanded", true);
                await Task.Delay(350);
            }
            await Probe(dialog, name);
            if (name.StartsWith("protocol-insights-trend", StringComparison.Ordinal))
            {
                var chart = Field(dialog, "Chart");
                var line = Tree(chart).Single(e => e.GetType().Name == "Polyline");
                var points = ((IEnumerable)P(line, "Points")!).Cast<Point>().ToArray();
                if (points.Length < 12 || points[^1].X - points[0].X < 0.9 * N(chart, "ActualWidth"))
                    Issue("Register history did not span the laid-out plot.");
            }
            await CaptureDialog(dialog, name);
            if (afterCapture is not null) await afterCapture(dialog);
            if (name.StartsWith("sensor-value", StringComparison.Ordinal))
            {
                var editor = Field(dialog,"ValueEditor");
                S(editor,"Text","not a number");
                void Apply() => InvokePrimary(dialog);
                Apply();
                for (var attempt=0;attempt<80 && P(Field(dialog,"ErrorText"),"Visibility")?.ToString() != "Visible";attempt++) await Task.Delay(25);
                if (P(Field(dialog,"ErrorText"),"Visibility")?.ToString() != "Visible" || ((IAsyncInfo)operation).Status != AsyncStatus.Started)
                    Issue("invalid simulator value did not keep the dialog open");
                if (P(editor,"Text")?.ToString() != "not a number") Issue("invalid simulator value discarded the draft");
                if (P(Field(dialog,"ErrorText"),"Text")?.ToString()?.Contains("target of an invocation",StringComparison.Ordinal) == true)
                    Issue("reflection wrapper hid the user's validation error");
                await Probe(dialog,name+"-invalid");
                S(editor,"Text","35"); Apply();
                for (var attempt=0;attempt<80 && ((IAsyncInfo)operation).Status == AsyncStatus.Started;attempt++) await Task.Delay(25);
                if (((IAsyncInfo)operation).Status != AsyncStatus.Completed || P(P(dialog,"DataContext")!,"CurrentValue")?.ToString() != "35 °C")
                    Issue("valid simulator value was not applied to the read-only input");
            }
            if (name.StartsWith("device-ai-guide", StringComparison.Ordinal))
            {
                string? copied = null;
                var copy = dialog.GetType().GetProperty("CopyTextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                copy.SetValue(dialog, (Func<string,CancellationToken,Task>)((text, _) => { copied = text; return Task.CompletedTask; }));
                void ClickCopy() => InvokePrimary(dialog);
                ClickCopy();
                for (var attempt=0; attempt<80 && P(Field(dialog,"CopyStatus"),"Text")?.ToString()?.StartsWith("복사 완료") != true; attempt++) await Task.Delay(25);
                if (copied?.Contains("schemaVersion") != true || !copied.Contains("통신 프로토콜 자료")) Issue("AI guide copy is missing the protocol instructions or JSON example");
                if (P(Field(dialog,"CopyStatus"),"Text")?.ToString()?.StartsWith("복사 완료") != true || ((IAsyncInfo)operation).Status != AsyncStatus.Started)
                    Issue("AI guide did not keep its success feedback inside the open dialog");
                copy.SetValue(dialog, (Func<string,CancellationToken,Task>)((_,_) => Task.FromException(new IOException("Test clipboard unavailable"))));
                ClickCopy();
                for (var attempt=0; attempt<80 && P(Field(dialog,"CopyStatus"),"Text")?.ToString()?.StartsWith("복사 실패") != true; attempt++) await Task.Delay(25);
                if (P(Field(dialog,"CopyStatus"),"Text")?.ToString()?.StartsWith("복사 실패") != true) Issue("AI guide did not display clipboard failure");
                await Probe(dialog, name+"-copy-feedback");
            }
            if (name.StartsWith("device-editor", StringComparison.Ordinal))
            {
                var editor = Field(dialog, "JsonEditor");
                var json = (string)P(editor, "Text")!;
                if (P(editor, "IsSpellCheckEnabled") is not false || P(editor, "IsTextPredictionEnabled") is not false)
                    Issue("JSON editor enables background language services");
                for (var selection = 0; selection < 20; selection++)
                {
                    Call(editor, "Select", 0, json.Length);
                    await Task.Yield();
                    if (P(editor, "SelectedText")?.ToString() != json) Issue("JSON selection was reset by periodic UI refresh");
                }
                if (P(editor, "Text")?.ToString() != json) Issue("JSON selection changed the draft");
                if (N(editor, "ActualHeight") < 180) Issue("JSON editor has no usable viewport");
                // Exercise the real ContentDialog save handler with its validation-only
                // default callback. This fixture never writes a user's product catalog.
                S(editor, "Text", "{");
                InvokePrimary(dialog);
                for (var attempt = 0; attempt < 80 && P(Field(dialog, "ErrorText"), "Visibility")?.ToString() != "Visible"; attempt++) await Task.Delay(25);
                if (P(Field(dialog, "ErrorText"), "Visibility")?.ToString() != "Visible" || ((IAsyncInfo)operation).Status != AsyncStatus.Started)
                    Issue("invalid JSON did not keep the editor open with an error");
                if (P(editor, "Text")?.ToString() != "{") Issue("failed JSON save discarded the draft");
                await Probe(dialog, name + "-save-error");
                S(editor, "Text", json);
                InvokePrimary(dialog);
                for (var attempt = 0; attempt < 80 && ((IAsyncInfo)operation).Status == AsyncStatus.Started; attempt++) await Task.Delay(25);
                if (((IAsyncInfo)operation).Status != AsyncStatus.Completed) Issue("valid JSON save did not close the editor");
                Save();
            }
        }
        finally
        {
            Call(dialog, "Hide");
            for (var i = 0; i < 40 && ((IAsyncInfo)operation).Status == AsyncStatus.Started; i++) await Task.Delay(25);
        }
    }
    private static async Task View(object view, string name, object model)
    {
        var children = P(Root, "Children")!;
        Call(children, "Clear");
        S(view, "DataContext", model); S(view, "Width", Math.Min(560, N(Root, "ActualWidth")));
        S(view, "Height", N(Root, "ActualHeight"));
        if (Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER") == "protocol-insights")
        {
            var border = New("Microsoft.UI.Xaml.Controls.Border");
            S(border, "Background", New("Microsoft.UI.Xaml.Media.SolidColorBrush", Windows.UI.Color.FromArgb(255, 32, 32, 32)));
            S(border, "HorizontalAlignment", "Center");
            S(border, "VerticalAlignment", "Center");
            S(border, "Child", view);
            Call(children, "Add", border);
        }
        else Call(children, "Add", view);
        await Settle(view);
        await Probe(view, name);
    }
    private static async Task Flyout(object view, string field, string anchor, string name, Func<object, Task>? inspect = null)
    {
        var flyout = Field(view, field);
        // Hide() returns before Closed/focus restoration. Starting the next popup
        // during that animation can dismiss it while its controls are measured.
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openedEvent = flyout.GetType().GetEvent("Opened")!;
        var closedEvent = flyout.GetType().GetEvent("Closed")!;
        Action<object, object> onOpened = (_, _) => opened.TrySetResult();
        Action<object, object> onClosed = (_, _) => closed.TrySetResult();
        var openedHandler = Delegate.CreateDelegate(openedEvent.EventHandlerType!, onOpened.Target, onOpened.Method);
        var closedHandler = Delegate.CreateDelegate(closedEvent.EventHandlerType!, onClosed.Target, onClosed.Method);
        openedEvent.AddEventHandler(flyout, openedHandler);
        closedEvent.AddEventHandler(flyout, closedHandler);
        try
        {
            Call(flyout, "ShowAt", Field(view, anchor));
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var content = P(flyout, "Content") ?? throw new InvalidOperationException(
                $"{field} ({flyout.GetType().FullName}) has no content to inspect.");
            await Probe(content, name);
            if (field is "SettingsFlyout" or "WriteFlyout" or "CommandsFlyout")
                await CaptureFlyoutSurface(content, name);
            if (inspect is not null) await inspect(content);
            var expanders = Tree(content).Where(e => e.GetType().Name == "Expander").ToArray();
            foreach (var expander in expanders) S(expander, "IsExpanded", true);
            if (expanders.Length > 0) { await Task.Delay(350); await Probe(content, name + "-expanded"); }
        }
        finally
        {
            try
            {
                Call(flyout, "Hide");
                if (opened.Task.IsCompletedSuccessfully)
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                openedEvent.RemoveEventHandler(flyout, openedHandler);
                closedEvent.RemoveEventHandler(flyout, closedHandler);
            }
        }
    }
    private static object ResponseFrame()
    {
        var bytes = new byte[255]; bytes[0] = 247; bytes[1] = 3; bytes[2] = 250;
        for (var i = 3; i < bytes.Length - 2; i++) bytes[i] = (byte)i;
        ushort crc = 0xFFFF;
        foreach (var value in bytes.AsSpan(0, bytes.Length - 2))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        bytes[^2] = (byte)crc; bytes[^1] = (byte)(crc >> 8);
        return New("SerialMonitor.Core.Protocols.ModbusRtuFrame", 1L, 1L, DateTimeOffset.Now,
            Enum.Parse(FindType("SerialMonitor.Core.Protocols.ProtocolDirection"), "Rx"), new ReadOnlyMemory<byte>(bytes),
            Enum.Parse(FindType("SerialMonitor.Core.Protocols.ModbusFrameKind"), "Response"),
            Enum.Parse(FindType("SerialMonitor.Core.Protocols.ModbusCrcStatus"), "Valid"));
    }

    private static async Task CheckHistoryReconnect(object dialog, object monitor, string name)
    {
        var source = Field(dialog, "_source");
        var channel = Field(dialog, "_channel");
        void Click(string handler) => dialog.GetType().GetMethod(handler, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(dialog, [dialog, null]);
        object? Maximum() => P(Call(source, "Range", channel)!, "Maximum");
        S(Field(dialog, "High"), "Text", "230");
        Click("Apply_Click");
        if (Maximum() is not 230d) Issue("Could not set a limit on the original connection.");
        var next = (long)P(source, "ConnectionGeneration")! + 1;
        Call(source, "BindConnection", next);
        // Exercise both a delayed click before the next refresh and automatic expiry on refresh.
        if (name.EndsWith("800x600", StringComparison.Ordinal))
        {
            Call(monitor, "Refresh");
            if (P(Field(dialog, "Trend"), "Visibility")?.ToString() != "Collapsed")
                Issue("Monitor refresh did not expire the open history dialog.");
        }
        Click("Apply_Click");
        if (Maximum() is not null) Issue("An old dialog set a limit on the new connection.");
        Click("Acknowledge_Click");
        await Settle(dialog);
        await CaptureDialog(dialog, name + "-reconnected");
        if (P(Field(dialog, "Trend"), "Visibility")?.ToString() != "Collapsed" ||
            P(Field(dialog, "Acknowledge"), "Visibility")?.ToString() != "Collapsed" ||
            P(Field(dialog, "Channel"), "Text")?.ToString() is not { Length: > 0 } notice ||
            !(notice.Contains("다시") || notice.Contains("reopen")))
            Issue("The old dialog should ask to reopen history and hide stale controls.");
    }

    private static void CheckRegisterColumns(object view, string name)
    {
        Case = name;
        var column = FindType("Microsoft.UI.Xaml.Controls.Grid").GetMethod("GetColumn")!;
        var grids = Tree(Field(view, "TableScroll")).Where(e => e.GetType().Name == "Grid" &&
            ((IEnumerable)P(e, "ColumnDefinitions")!).Cast<object>().Count() == 6 && Visible(e)).ToArray();
        double Left(object element) => ((Rect)Call(Call(element, "TransformToVisual", view)!,
            "TransformBounds", new Rect(0, 0, N(element, "ActualWidth"), N(element, "ActualHeight")))!).Left;
        double[] Starts(object grid, bool header)
        {
            var cells = ((IEnumerable)P(grid, "Children")!).Cast<object>()
                .OrderBy(e => (int)column.Invoke(null, [e])!).ToArray();
            var value = Tree(cells[2]).Where(e => e.GetType().Name == "TextBlock").ToArray();
            cells[2] = header ? value.First() : value.Last();
            return cells.Select(Left).ToArray();
        }
        if (grids.Length < 3) { Issue("Expected the register header and two rows."); return; }
        var heading = Starts(grids[0], true);
        var rows = grids.Skip(1).Take(2).Select(grid => Starts(grid, false)).ToArray();
        foreach (var row in rows)
            for (var i = 0; i < heading.Length; i++)
                if (Math.Abs(row[i] - heading[i]) > 1)
                    Issue($"Column {i}: header at {heading[i]:F1}, row at {row[i]:F1}.");
        Results.Add(new { name, width = N(view, "ActualWidth"), height = N(view, "ActualHeight"), heading, rows });
        Save();
    }

    private static void PopulateRegisters(object monitor)
    {
        var settings = MonitorSettings();
        monitor.GetType().GetMethod("RebuildRows", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(monitor, [settings]);
        var values = Enumerable.Repeat(ushort.MaxValue, (int)P(settings, "Quantity")!).ToArray();
        var now = DateTimeOffset.Now;
        foreach (var row in (IEnumerable)P(monitor, "Rows")!)
            row.GetType().GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(row, [values, settings, true, now]);
        monitor.GetType().GetMethod("OnPropertyChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(monitor, ["EmptyVisibility"]);
        monitor.GetType().GetMethod("OnPropertyChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(monitor, ["RowsVisibility"]);
    }
    private static async Task Run(object mainWindow)
    {
        try
        {
            await Task.Delay(600);
            var startupModel = Field(mainWindow, "_viewModel");
            if (P(startupModel, "IsConnected") is true) throw new InvalidOperationException("Layout tests require a disconnected child instance.");
            VerifyStartup(startupModel);
            if (Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER") == "protocol-insights")
            {
                var tabs = Field(mainWindow, "InspectorTabView");
                var items = ((IEnumerable)P(tabs, "TabItems")!).Cast<object>().ToList();
                var index = items.FindIndex(item => P(item, "Content")?.GetType().Name == "ProtocolView");
                var panel = P(items[index], "Content")!;
                var toggle = mainWindow.GetType().GetMethod("ToggleInspectorCollapsed", BindingFlags.Instance | BindingFlags.NonPublic)!;
                if ((bool)Field(mainWindow, "_isInspectorCollapsed")) toggle.Invoke(mainWindow, null);
                S(tabs, "SelectedIndex", index);
                await Settle(tabs);
                async Task CheckTimer(bool expected)
                {
                    for (var attempt = 0; attempt < 40; attempt++)
                    {
                        if (Field(panel, "_timer") is { } timer && P(timer, "IsRunning") is bool running && running == expected)
                            return;
                        await Task.Delay(50);
                    }
                    Issue($"Expected Protocol timer running={expected} with tab {P(tabs, "SelectedIndex")} / {P(tabs, "Visibility")}");
                }
                await CheckTimer(true);
                toggle.Invoke(mainWindow, null);
                await Settle(tabs);
                await CheckTimer(false);
                toggle.Invoke(mainWindow, null);
                await Settle(tabs);
                await CheckTimer(true);
                S(tabs, "SelectedIndex", 0);
                await Settle(tabs);
                await CheckTimer(false);
            }
            if (Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER")?.StartsWith("inspector-", StringComparison.Ordinal) == true)
            {
                if (Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER") == "inspector-docking")
                    await RunInspectorDocking(mainWindow);
                else await RunInspectorPersistence(mainWindow);
                await (Task)mainWindow.GetType().GetMethod("FlushInspectorLayoutAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(mainWindow, null)!;
                FinalWrittenByteCount = StartupProperty<long>(Field(startupModel, "_serialService"), "WrittenByteCount");
                if (FinalWrittenByteCount != 0 || P(startupModel, "IsConnected") is true)
                    Issue("Docking unexpectedly affected the serial connection.");
                Save();
                Environment.Exit(Issues.Count == 0 ? 0 : 1);
                return;
            }
            Host = New("Microsoft.UI.Xaml.Window");
            Root = New("Microsoft.UI.Xaml.Controls.Grid");
            S(Host, "Content", Root); Call(Host, "Activate");
            if (Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER")?.StartsWith("dialog-keyboard",StringComparison.Ordinal) == true)
                await RunDialogKeyboardAudit();
            foreach (var size in new[] { new SizeInt32(1280, 900), new SizeInt32(800, 600) })
            {
                Call(P(Host, "AppWindow")!, "Resize", size);
                await Settle(Root);
                var suffix = $"-{size.Width}x{size.Height}";
                var defaultViewName = "default-view" + suffix;
                var filter = Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER");
                if (filter == "protocol-requests")
                {
                    await CheckProtocolRequests(startupModel, suffix);
                    continue;
                }
                if (filter == "monitor-setup")
                {
                    await CheckMonitorSetup(startupModel, suffix);
                    continue;
                }
                if (filter == "protocol-insights")
                {
                    var model = P(startupModel, "Protocol")!;
                    S(model, "SelectedViewIndex", 1);
                    Call(model, "ResetStatistics");
                    Call(model, "Clear");
                    var view = New("SerialMonitor.WinUI.Views.ProtocolView");
                    await View(view, "insights" + suffix, model);
                    S(view, "Width", Math.Min(1040, N(Root, "ActualWidth")));
                    S(view, "Height", 480d);
                    var analyzer = P(model, "Analyzer")!;
                    var now = DateTimeOffset.Now.AddSeconds(-1);
                    void Observe(byte[] bytes, int ms)
                    {
                        ushort crc = 65535;
                        foreach (var b in bytes.AsSpan(0, bytes.Length - 2))
                        {
                            crc ^= b;
                            for (var i = 0; i < 8; i++) crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
                        }
                        bytes[^2] = (byte)crc;
                        bytes[^1] = (byte)(crc >> 8);
                        Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(bytes),
                            Enum.Parse(FindType("SerialMonitor.Core.Protocols.ProtocolDirection"), "Rx"),
                            1L, now.AddMilliseconds(ms), New("SerialMonitor.Core.Protocols.ProtocolInputTiming"));
                    }
                    foreach (var i in Enumerable.Range(0, 3))
                    {
                        Observe([1,3,0,0,0,2,0,0], i*200);
                        Observe([1,3,4,0,(byte)(230+i),0,41,0,0], i*200+12+i);
                    }
                    await Task.Delay(400);
                    Call(model, "Refresh", true);
                    var rows = (IList)P(model, "Frames")!;
                    if (rows.Count != 6) throw new InvalidOperationException($"Expected six frames, got {rows.Count}");
                    S(model, "SelectedFrame", rows[1]);
                    Call(model, "ToggleReference");
                    S(model, "SelectedFrame", rows[5]);
                    await Settle(view);
                    await CaptureElement(P(view, "Parent")!, "packets" + suffix);
                    await Dialog(New("SerialMonitor.WinUI.Views.PacketInsightsDialog", model), "protocol-insights-diff" + suffix);
                    // Only SerialTabWindow dispatches minimize/restore to live
                    // tabs. Unmount the screenshot fixture before handing its
                    // model to the real inspector, so a second timer cannot mask a failure.
                    Call(P(Root, "Children")!, "Clear");
                    await Settle(Root);
                    if (P(Field(view, "_timer"), "IsRunning") is true) Issue("Detached fixture still refreshing.");
                    var inspector = Field(mainWindow, "InspectorTabView");
                    var liveTab = Field(mainWindow, "ProtocolTabViewItem");
                    S(inspector, "SelectedItem", liveTab);
                    await Settle(inspector);
                    var live = P(liveTab, "Content")!;
                    var liveTimer = Field(live, "_timer");
                    if (P(liveTimer, "IsRunning") is not true || rows.Count != 6)
                        Issue("Live inspector did not display the initial six frames.");
                    var presenter = P(P(Field(mainWindow, "_host"), "AppWindow")!, "Presenter")!;
                    Call(presenter, "Minimize");
                    for (int wait = 0; wait < 40 && P(liveTimer, "IsRunning") is true; wait++) await Task.Delay(50);
                    if (P(presenter, "State")?.ToString() != "Minimized" || P(liveTimer, "IsRunning") is true)
                        Issue("Presentation timer ran while minimized.");
                    Observe([1,3,0,0,0,2,0,0], 600);
                    Observe([1,3,4,0,233,0,41,0,0], 614);
                    await Task.Delay(400);
                    // Hidden live views release the row cache. The analyzer
                    // retains the six originals and two new frames for restore.
                    if (P(model, "IsVisible") is true || rows.Count != 0)
                        Issue("The hidden inspector retained presentation rows.");
                    Call(presenter, "Restore");
                    for (int wait = 0; wait < 60 && rows.Count != 8; wait++) await Task.Delay(50);
                    if (rows.Count != 8) Issue("Hidden analysis did not catch up on restore.");
                    if (P(liveTimer, "IsRunning") is not true) Issue("Presentation timer did not resume.");
                    S(inspector, "SelectedIndex", 0);
                    await Settle(inspector);
                    S(model, "SelectedViewIndex", 2);
                    var monitor = P(startupModel, "Modbus")!;
                    Call(monitor, "ApplySettings", MonitorSettings());
                    PopulateRegisters(monitor);
                    var monitorView = New("SerialMonitor.WinUI.Views.ModbusRtuView");
                    await View(monitorView, "monitor" + suffix, monitor);
                    S(monitorView, "Width", Math.Min(1040, N(Root, "ActualWidth")));
                    S(monitorView, "Height", 360d);
                    await Settle(monitorView);
                    S(monitor, "SelectedRow", ((IList)P(monitor, "Rows")!)[0]);
                    var settings = MonitorSettings();
                    monitor.GetType().GetField("_displaySettings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(monitor, settings);
                    var source = monitor.GetType().GetProperty("Telemetry", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(monitor)!;
                    var generation = (long)P(source, "ConnectionGeneration")! + 1;
                    var latest = Enumerable.Repeat(ushort.MaxValue, (int)P(settings, "Quantity")!).ToArray();
                    foreach (var value in new ushort[] { 213, 218, 216, 221, 222, 220, 226, 223, 228, 230, 229, 232 })
                    {
                        latest[0] = value;
                        Call(source, "Record", generation, P(settings, "UnitId")!, 10d + value % 5, settings, latest.ToArray());
                        await Task.Delay(20);
                    }
                    var selectedRow = P(monitor, "SelectedRow")!;
                    selectedRow.GetType().GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(selectedRow, [latest, settings, true, DateTimeOffset.Now]);
                    await Settle(monitorView);
                    await CaptureElement(P(monitorView, "Parent")!, "monitor" + suffix);
                    CheckRegisterColumns(monitorView, "register-columns" + suffix);
                    S(monitorView, "Width", 480d);
                    await Settle(monitorView);
                    CheckRegisterColumns(monitorView, "register-columns-narrow" + suffix);
                    var trendName = "protocol-insights-trend" + suffix;
                    await Dialog(New("SerialMonitor.WinUI.Views.ModbusHistoryDialog", monitor), trendName,
                        afterCapture: dialog => CheckHistoryReconnect(dialog, monitor, trendName));
                    monitor.GetType().GetField("_displaySettings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(monitor, null);
                    continue;
                }
                if (filter == "protocol-reload")
                {
                    var protocolModel = P(startupModel, "Protocol")!;
                    var monitor = P(startupModel, "Modbus")!;
                    for (var cycle = 0; cycle < 6; cycle++)
                    {
                        S(protocolModel, "SelectedViewIndex", 2);
                        var view = New("SerialMonitor.WinUI.Views.ProtocolView");
                        await View(view, $"protocol-reload-{cycle}{suffix}", protocolModel);
                        if (!HasTooltip(Field(view, "PresentationSelector"), (string)P(protocolModel, "RoleHelp")!))
                            Issue("The selector lost its role help on reload.");
                        Call(P(Root, "Children")!, "Clear");
                        await Settle(Root);
                        var helpUpdates = 0;
                        var changes = (System.ComponentModel.INotifyPropertyChanged)protocolModel;
                        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
                        {
                            if (args.PropertyName == "RoleHelp") helpUpdates++;
                        }
                        changes.PropertyChanged += Changed;
                        try
                        {
                            S(monitor, "UnitText", (cycle + 1).ToString());
                            Call(monitor, "ApplySettings", MonitorSettings());
                        }
                        finally { changes.PropertyChanged -= Changed; }
                        if (helpUpdates != 0) Issue("Settings edits refreshed the detached view's role help.");
                        S(protocolModel, "SelectedViewIndex", 1);
                    }
                    continue;
                }
                if (string.IsNullOrEmpty(filter) || filter == "definitions") await CheckModbusDefinitions(suffix, startupModel);
                if (filter == "definitions") continue;
                if (filter == "monitor-flyouts")
                {
                    var monitor = P(startupModel, "Modbus")!;
                    Call(monitor, "ApplySettings", MonitorSettings());
                    Call(monitor, "ApplySavedCommandSettings", CommandSettings());
                    PopulateRegisters(monitor);
                    S(monitor, "WriteAddressText", "65400");
                    S(monitor, "WriteValuesText", string.Join(" ", Enumerable.Repeat("65535", 80)));
                    var monitorView = New("SerialMonitor.WinUI.Views.ModbusRtuView");
                    await View(monitorView, "monitor" + suffix, monitor);
                    foreach (var entry in new[] { ("SettingsFlyout", "SettingsButton"), ("WriteFlyout", "MonitorMoreButton"), ("CommandsFlyout", "CommandsButton"), ("GuideFlyout", "MonitorMoreButton") })
                        await Flyout(monitorView, entry.Item1, entry.Item2, entry.Item1 + suffix);
                    continue;
                }
                if (filter == "rule-colors") { await AuditRuleColors(mainWindow, size, suffix); continue; }
                var ruleColors = (IEnumerable<string>)P(startupModel, "HighlightColorPresets")!;
                if (filter == "rules") { await AuditRulesDialogs(suffix, ruleColors); continue; }
                if (filter == "quick-command") { await CheckQuickCommand(mainWindow, size, suffix); continue; }
                if (string.IsNullOrEmpty(filter) || filter == "sensor-narrow")
                    await CheckSensorNarrowLayout(startupModel, suffix);
                if (filter == "sensor-narrow") continue;
                if (filter?.StartsWith("dialog-keyboard",StringComparison.Ordinal) == true) continue;
                if (string.IsNullOrEmpty(filter) || filter == "settings-position")
                    await CheckSettingsFlyoutPosition(startupModel, suffix);
                if (filter == "settings-position") continue;
                await AuditDialogFooters(suffix, ruleColors);
                if (string.IsNullOrEmpty(filter) || filter == "packet-details")
                {
                    var packetModel = P(startupModel, "Protocol")!;
                    S(packetModel, "SelectedViewIndex", 0);
                    var packetView = New("SerialMonitor.WinUI.Views.ProtocolView");
                    await View(packetView, "protocol-disabled" + suffix, packetModel);
                    var selector = Field(packetView, "PresentationSelector");
                    var analyzer = P(packetModel, "Analyzer")!;
                    if (P(selector, "SelectedIndex") is not 0 || P(analyzer, "Enabled") is not false)
                        Issue("protocol selector must show the disabled option with analysis off");
                    S(selector, "SelectedIndex", 1);
                    await Settle(packetView);
                    if (P(packetModel, "SelectedViewIndex") is not 1 || P(analyzer, "Enabled") is not true)
                        Issue("selecting Modbus communication monitoring must enable analysis");
                    await Probe(packetView, "details-collapsed" + suffix);
                    S(packetModel, "SelectedFrame", New("SerialMonitor.WinUI.ViewModels.ProtocolFrameRow", ResponseFrame()));
                    var rawDetails = Field(packetView, "RawDetailsExpander");
                    foreach (var expanded in new[] { false, true, false })
                    {
                        S(rawDetails, "IsExpanded", expanded);
                        await Settle(packetView);
                        if (P(rawDetails, "IsLoaded") is not true || !Visible(rawDetails))
                            Issue("packet details fixture is not loaded and visible");
                        var header = Tree(rawDetails).First(e => P(e, "Name")?.ToString() == "ExpanderHeader");
                        var chevron = Tree(header).First(e => P(e, "Name")?.ToString() == "ExpandCollapseChevronBorder");
                        var height = N(header, "ActualHeight");
                        var chevronWidth = N(chevron, "ActualWidth");
                        var chevronHeight = N(chevron, "ActualHeight");
                        if (height < 23 || height > 26 || Math.Abs(chevronWidth - 16) > 1 || Math.Abs(chevronHeight - 16) > 1)
                            Issue($"packet detail header is not compact: expanded={expanded}, height={height}, chevron={chevronWidth}x{chevronHeight}");
                        Results.Add(new { name = "packet-details-geometry" + suffix, expanded, height, chevronWidth, chevronHeight });
                        Save();
                    }
                    S(selector, "SelectedIndex", 0);
                    if (P(packetModel, "SelectedViewIndex") is not 0 || P(analyzer, "Enabled") is not false)
                        Issue("selecting the disabled option must turn analysis off");
                    if (filter == "packet-details") continue;
                }
                if (string.IsNullOrEmpty(filter) || defaultViewName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    var defaultProtocolModel = P(startupModel, "Protocol")!;
                    S(defaultProtocolModel, "SelectedViewIndex", 2);
                    await View(New("SerialMonitor.WinUI.Views.ProtocolView"), defaultViewName, defaultProtocolModel);
                }
                var deviceEditor = New("SerialMonitor.WinUI.Views.ModbusDeviceEditorDialog");
                S(deviceEditor, "Json", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json")) + new string(' ', 120000));
                await Dialog(deviceEditor, "device-editor-long" + suffix);
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusDeviceAiGuideDialog"), "device-ai-guide" + suffix);
                var liveDefinition = FindType("SerialMonitor.Core.Modbus.ModbusSensorDefinition").GetMethod("Parse")!.Invoke(null,
                    ["{\"schemaVersion\":1,\"name\":\"Native\",\"unitId\":1,\"points\":[{\"name\":\"긴 온도 항목 / long sensor temperature label for editing\",\"area\":4,\"address\":25,\"unit\":\"°C\",\"initialValue\":\"25\"}]}"])!;
                var livePoint = ((IEnumerable)P(liveDefinition,"Points")!).Cast<object>().First();
                var liveRow = New("SerialMonitor.WinUI.ViewModels.ModbusDevicePointRow",0,livePoint);
                var liveEngine = New("SerialMonitor.Core.Modbus.ModbusSensorEngine",liveDefinition);
                var liveDialog = New("SerialMonitor.WinUI.Views.ModbusSensorValueDialog");
                S(liveDialog,"DataContext",liveRow); S(liveDialog,"Value","25");
                S(liveDialog,"ApplyValue",(Func<string,Task>)(value => {
                    try { Call(liveEngine,"SetPointValue",0,value); }
                    catch (TargetInvocationException ex) when (ex.InnerException is not null)
                    { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); }
                    var state = ((IEnumerable)P(Call(liveEngine,"GetSnapshot")!,"Points")!).Cast<object>().First();
                    liveRow.GetType().GetMethod("Update",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(liveRow,[state]);
                    return Task.CompletedTask;
                }));
                await Dialog(liveDialog,"sensor-value"+suffix);
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusItemEditorDialog", MonitorSettings(), null), "items-long" + suffix,
                    m => { S(m, "NameText", "긴 항목 / " + new string('N', 80)); S(m, "ValueNamesText", Lines); });
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusPollingEditorDialog", PollingSettings()), "groups-long" + suffix);
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusPollingEditorDialog", PollingSettings()), "groups-navigation" + suffix);
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusCommandEditorDialog", CommandSettings()), "commands-advanced" + suffix,
                    m => { S(m, "IsAdvancedExpanded", true); S(m, "ValueNamesText", Lines); });
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusItemEditorDialog", MonitorSettings(), null), "items-error" + suffix,
                    m => { S(m, "AddressText", "999999"); Call(m, "SaveItem"); });
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusPollingEditorDialog", PollingSettings()), "groups-error" + suffix,
                    m => { S(m, "UnitText", "999999"); Call(m, "SaveGroup"); });
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusCommandEditorDialog", CommandSettings()), "commands-error" + suffix,
                    m => { S(m, "UnitText", "999999"); Call(m, "SaveStep"); });
                foreach (byte function in new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 11, 12, 15, 16, 17, 20, 21, 22, 23, 24, 43, 0 })
                    await Dialog(New("SerialMonitor.WinUI.Views.ModbusPacketBuilderDialog"), "packet-" + function + suffix,
                        m =>
                        {
                            Call(m, "SelectFunction", function); S(m, "UnitText", "247"); S(m, "AddressText", "65400");
                            if (function == 6) S(m, "ValuesText", "65535");
                            if (function == 8) S(m, "DiagnosticDataText", string.Join(" ", Enumerable.Repeat("65535", 125)));
                            if (function == 16) S(m, "ValuesText", string.Join(" ", Enumerable.Repeat("65535", 123)));
                            if (function == 0) S(m, "CustomDataText", string.Join(" ", Enumerable.Repeat("AB", 252)));
                        });
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusPacketBuilderDialog"), "packet-error" + suffix,
                    m => S(m, "UnitText", "999999"));
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusPacketBuilderDialog"), "packet-diagnostic-scalar" + suffix,
                    m => { Call(m, "SelectFunction", (byte)8); S(m, "DiagnosticIndex", 7); });
                await Dialog(New("SerialMonitor.WinUI.Views.ModbusPacketBuilderDialog"), "packet-device-long" + suffix,
                    m => { Call(m, "SelectFunction", (byte)43); S(m, "DeviceAccessIndex", 3); S(m, "ObjectIdText", "255"); });

                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_FILTER")))
                {
                    // Detach the previous protocol view before replacing the same model's register rows.
                    Call(P(Root, "Children")!, "Clear");
                    await Settle(Root);
                    var mainModel = Field(mainWindow, "_viewModel");
                    var monitor = P(mainModel, "Modbus")!;
                    Call(monitor, "ApplySettings", MonitorSettings());
                    Call(monitor, "ApplySavedCommandSettings", CommandSettings());
                    PopulateRegisters(monitor);
                    S(monitor, "WriteAddressText", "65400");
                    S(monitor, "WriteValuesText", string.Join(" ", Enumerable.Repeat("65535", 80)));
                    var monitorView = New("SerialMonitor.WinUI.Views.ModbusRtuView");
                    await View(monitorView, "monitor" + suffix, monitor);
                    foreach (var entry in new[] { ("SettingsFlyout", "SettingsButton"), ("WriteFlyout", "MonitorMoreButton"), ("CommandsFlyout", "CommandsButton"), ("GuideFlyout", "MonitorMoreButton") })
                        await Flyout(monitorView, entry.Item1, entry.Item2, entry.Item1 + suffix);
                    S(monitor, "WriteModeIndex", 1); S(monitor, "WriteValuesText", "65535");
                    await Flyout(monitorView, "WriteFlyout", "MonitorMoreButton", "WriteFlyout-item" + suffix);
                    var protocol = New("SerialMonitor.WinUI.Views.ProtocolView");
                    var protocolModel = P(mainModel, "Protocol")!;
                    S(protocolModel, "SelectedViewIndex", 1);
                    await View(protocol, "protocol" + suffix, protocolModel);
                    if (P(Field(protocol, "SensorPanel"), "Visibility")?.ToString() != "Collapsed") Issue("sensor editor visible in observation role");
                    await Flyout(protocol, "FilterFlyout", "PresentationSelector", "filter" + suffix);
                    S(protocolModel, "SelectedViewIndex", 4);
                    var sensor = P(mainModel, "Sensor")!;
                    await (Task)Call(sensor, "LoadExampleAsync")!;
                    var sensorSummary = (string)P(sensor, "Summary")!;
                    if (!sensorSummary.Contains("25.5") || !sensorSummary.Contains("EE071") || !sensorSummary.Contains("9600")) Issue("EE071 sensor preview missing values or communication settings");
                    var sensorView = New("SerialMonitor.WinUI.Views.ProtocolView");
                    await View(sensorView, "sensor-preview" + suffix, protocolModel);
                    if (P(Field(sensorView, "SensorPanel"), "Visibility")?.ToString() != "Visible") Issue("sensor editor hidden in sensor role");
                    if (P(Field(sensorView, "PresentationSelector"), "SelectedIndex") is not 3) Issue("device simulator is not adjacent to the other Modbus roles");
                    var deviceView = Tree(sensorView).First(e => e.GetType().Name == "ModbusSensorView");
                    var productSelector = Field(deviceView, "ProductSelector");
                    if (P(P(productSelector, "SelectedItem")!, "IsBuiltIn") is not true) Issue("EE071 is not selected as the built-in product");
                    if (Tree(deviceView).Any(e => e.GetType().Name == "TextBox" && Visible(e))) Issue("raw JSON editor remains on the main simulator surface");
                    if (((IEnumerable)P(sensor, "Points")!).Cast<object>().Count() != 12) Issue("EE071 preview is missing register definitions");
                    if (N(P(productSelector, "Padding")!, "Left") != 5) Issue("product dropdown left padding is not 5 DIP");
                    if (N(P(productSelector,"BorderThickness")!,"Left") < 1 || N(productSelector,"ActualWidth") > 481)
                        Issue("product selector has no visible field boundary or exceeds its compact width");
                    var pointsList = Field(deviceView,"PointList");
                    var firstPoint = ((IEnumerable)P(sensor,"Points")!).Cast<object>().First();
                    S(pointsList,"SelectedItem",firstPoint); await Settle(deviceView);
                    if (!ReferenceEquals(P(sensor,"SelectedPoint"),firstPoint)) Issue("simulator point selection is not bound");
                    if (P(Field(deviceView,"ChangeValueButton"),"IsEnabled") is not false || P(Field(deviceView,"RestoreValuesButton"),"IsEnabled") is not false)
                        Issue("stopped simulator allows value editing");
                    var beforeFeedback = N(pointsList,"ActualHeight");
                    Call(sensor,"ShowFeedback","제품을 저장했어요."); await Settle(sensorView);
                    if (Math.Abs(N(pointsList,"ActualHeight")-beforeFeedback)>1) Issue("feedback consumed a preview row");
                    if (P(protocolModel,"WorkspaceHeader")?.ToString() != "제품을 저장했어요.") Issue("feedback is missing from the existing status header");
                    Call(sensor,"ClearFeedback");
                    var management = Field(deviceView, "ManagementFlyout");
                    Call(management, "ShowAt", Field(deviceView, "ManagementButton"));
                    await Settle(deviceView);
                    var managementItems = ((IEnumerable)P(management, "Items")!).Cast<object>().Where(i => i.GetType().Name == "MenuFlyoutItem").ToArray();
                    if (managementItems.Length != 8) Issue("product management menu is incomplete");
                    foreach (var item in managementItems)
                    {
                        var delete = P(item, "Text")?.ToString() == "제품 삭제…";
                        if (P(item, "IsEnabled") is not bool enabled || enabled == delete) Issue("product management availability is incorrect: " + P(item, "Text"));
                    }
                    Call(management, "Hide");
                    await Flyout(deviceView, "SourceFlyout", "SourceButton", "device-source" + suffix);
                    if (!Tree(P(Field(deviceView, "SourceFlyout"), "Content")!).Any(e => P(e, "Text")?.ToString()?.Contains("9600") == true)) Issue("product source is not bound in its flyout");
                    S(protocolModel, "SelectedViewIndex", 1);
                    await Settle(sensorView);
                    if (P(Field(sensorView, "SensorPanel"), "Visibility")?.ToString() != "Collapsed") Issue("sensor editor remains visible after returning to observation");
                    var interpreter = New("SerialMonitor.WinUI.Views.ModbusValueInterpreterView");
                    var values = New("SerialMonitor.WinUI.ViewModels.ModbusValueInterpreterViewModel");
                    Call(values, "SetFrame", ResponseFrame());
                    await View(interpreter, "values-long" + suffix, values);
                    S(values, "OffsetText", "999999");
                    await Probe(interpreter, "values-error" + suffix);
                    Call(P(Root, "Children")!, "Clear");
                }
            }
            FinalWrittenByteCount = StartupProperty<long>(Field(startupModel, "_serialService"), "WrittenByteCount");
            if (FinalWrittenByteCount != 0) throw new InvalidOperationException("Native layout and admission-only probes unexpectedly wrote serial bytes.");
            if (P(Field(mainWindow, "_viewModel"), "IsConnected") is true) throw new InvalidOperationException("Layout child unexpectedly connected a serial port.");
            Save();
            Environment.Exit(Issues.Count == 0 ? 0 : 1);
        }
        catch (Exception e) { Save(e.ToString()); Environment.Exit(2); }
    }
}
