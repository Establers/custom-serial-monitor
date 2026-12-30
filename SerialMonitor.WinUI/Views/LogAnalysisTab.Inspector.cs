using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.Core.Protocols;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.Services.LogAnalysis;
using SerialMonitor.WinUI.ViewModels;
using SerialMonitor.WinUI.Views;
using static SerialMonitor.WinUI.ReviewText;

namespace SerialMonitor.WinUI;

public sealed partial class LogAnalysisTab
{
    private sealed record RuleItem(LogRule Value, string Name, string Direction);
    private sealed record EventItem(RuleResult Value, string Name, string Count, string Minimum, string Average,
        string Maximum, string FirstAt, string Latest);
    private sealed record PacketItem(IProtocolFrame Value, string Time, string Direction, string Address, string Code,
        string Status, string Link, string Function);
    private object? Result => Results.SelectedItem switch
    {
        RuleItem r => r.Value, EventItem e => e.Value, PacketItem p => p.Value, _ => Results.SelectedItem
    };
    private long _searchOffset;
    private long _packetOffset;
    private static string RuleName(LogRule rule) => string.IsNullOrWhiteSpace(rule.Name) ? rule.Keyword : rule.Name;
    private static string Ms(TimeSpan? interval) => interval is null ? "—" : $"{interval.Value.TotalMilliseconds:N1} ms";

    private async Task HandleAsync(Control action, CancellationToken token)
    {
        var run = _run!;
        if (action == First || action == Prev || action == Next || action == Last)
        {
            long offset = action == First ? 0 : action == Prev ? _offset - PageSize :
                action == Next ? _offset + PageSize : Math.Max(0, Available - 1) / PageSize * PageSize;
            await ShowPageAsync(offset, 0, token);
        }
        else if (action == All) await RevealAsync(Math.Max(1, Row), token);
        else if (action == ReturnToResults && _returnTo is { } saved)
        {
            _binding = true;
            Filter.SelectedIndex = saved.FilterIndex;
            _binding = false;
            _selection = saved.Rows;
            _returnTo = null;
            ReturnToResults.Visibility = Visibility.Collapsed;
            await ShowPageAsync(saved.Offset, saved.Selected, token);
        }
        else if (action == PreviousTx)
        {
            var selected = RawRows.SelectedItem as DisplayRow;
            long row = Row;
            var prev = await Task.Run(() => run.PreviousTx(row), token);
            await RevealAsync(prev, token);
            if (prev > 0 && selected?.At is { } end && RawRows.SelectedItem is DisplayRow { At: { } start })
                Notice.Text = $"TX → #{row:N0}   ·   {Ms(end >= start ? end - start : null)}   ·   {Get("Clock")}";
        }
        else if (action == FirstIssue) await RevealAsync(run.FirstExcluded, token);
        else if (action == Go) await GoAsync(token);
        else if (action == Export) await ExportAsync(token);
        else if (action == Marker || action == RunSearch) await SearchAsync(action == Marker, token);
        else if (action == DetailButton && RawRows.SelectedItem is DisplayRow record) await LoadDetailAsync(record, token);
        else if (action == SearchNext || action == SearchPrev)
        {
            _searchOffset = Math.Max(0, _searchOffset + (action == SearchNext ? PageSize : -PageSize));
            await ShowSearchAsync(token);
        }
        else if (action == Recheck)
        {
            var snapshot = _rules.ToArray();
            await Task.Run(() => run.Recheck(snapshot, UpdateRows, token), token);
            _dirty = false;
            ResetSelection();
            RefreshFilters();
            ToolTabs.SelectedItem = EventMode;
            await ShowPanelAsync(token);
            await ShowPageAsync(_offset, Row, token);
        }
        else if (action == AddRule || action == EditRule || action == DeleteRule || action == LoadRules)
            await EditRulesAsync(action, token);
        else if (action == PacketAt)
        {
            var row = Row;
            if (row == 0 || run.Packets == null) return;
            var id = await Task.Run(() =>
            {
                using var cursor = run.Source.OpenCursor();
                return run.Packets.Find(cursor.Read(row));
            }, token);
            if (id == 0) { Notice.Text = Get("NotFound"); return; }
            ToolTabs.SelectedItem = PacketMode;
            OnlyErrors.IsChecked = false;
            await ShowPanelAsync(token, id);
        }
        else if (action == AnalyzePackets)
        {
            var kind = ProtocolAt(Protocol.SelectedIndex);
            if (run.Packets?.Kind != kind)
                await Task.Run(() => run.Decode(kind, UpdateRows, token), token);
            OnlyErrors.IsChecked = false;
            _packetOffset = 0;
            await ShowPanelAsync(token);
        }
        else if (action == PacketPrev || action == PacketNext || action == OnlyErrors)
        {
            long offset = action == OnlyErrors ? 0 : action == PacketPrev ? _packetOffset - PageSize : _packetOffset + PageSize;
            await PacketPageAsync(Math.Max(0, offset), 0, token);
        }
        else if (action == Linked && Result is IProtocolFrame frame && run.Packets != null)
        {
            var related = await Task.Run(() => run.Packets.At(frame.Id).RelatedId, token);
            if (related == 0) return;
            OnlyErrors.IsChecked = false;
            await PacketPageAsync((related - 1) / PageSize * PageSize, related, token);
        }
        else if (action == Requests && Result is ModbusRtuFrame anchor && run.Packets is { } packets)
        {
            var rows = await Task.Run(() =>
            {
                using var cursor = run.Source.OpenCursor();
                return packets.Recent(anchor.Id, cursor, token);
            }, token);
            if (rows.Length == 0) { Notice.Text = Get("NotFound"); return; }
            var table = new ListView { ItemContainerStyle = (Style)Application.Current.Resources["ModbusPreviewListItemStyle"],
                MaxHeight = 340, SelectionMode = ListViewSelectionMode.None };
            table.ItemsSource = rows.Select(item =>
            {
                var row = new ModbusRequestRow(item, anchor.Timestamp, Product(item.Key.Unit));
                return $"{row.Identifier}   {row.Description}\n{Get("RequestCount")} {row.Count}  ·  {Get("Period")} {row.Period}  ·  {Get("Mean")} {row.Average}  ·  {Get("Exceptions")} {row.Exceptions}";
            }).ToArray();
            await ShowDialogAsync(new ContentDialog { Title = Get("RequestTitle") + $"  {anchor.Timestamp:HH:mm:ss.fff}",
                Content = table, CloseButtonText = Get("Close"), Style = (Style)Application.Current.Resources["CompactContentDialogStyle"] });
        }
        else if (Result is RuleResult result) await JumpToEventAsync(action, result, token);
    }

    private void Tool_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_run != null && !_closed && _work == null)
            _ = Execute(token => ShowPanelAsync(token));
    }

    private async Task ShowPanelAsync(CancellationToken token, long packet = 0)
    {
        var run = _run!;
        Results.ItemsSource = null;
        bool rules = ReferenceEquals(ToolTabs.SelectedItem, RuleMode);
        bool packets = ReferenceEquals(ToolTabs.SelectedItem, PacketMode);
        bool search = ReferenceEquals(ToolTabs.SelectedItem, SearchMode);
        string name = rules ? "Rules" : packets ? "Packets" : search ? "Search" : "Events";
        Table.MinWidth = packets ? 536 : search ? 414 : 738;
        Results.ItemTemplate = (DataTemplate)Resources[name + "Rows"];
        RulesHeader.Visibility = RuleActions.Visibility = rules ? Visibility.Visible : Visibility.Collapsed;
        SearchHeader.Visibility = SearchActions.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
        EventsHeader.Visibility = EventActions.Visibility = name == "Events" ? Visibility.Visible : Visibility.Collapsed;
        PacketsHeader.Visibility = PacketActions.Visibility = packets ? Visibility.Visible : Visibility.Collapsed;
        PacketPane.Visibility = Visibility.Collapsed;
        PacketDetail.Text = "";
        EmptyState.Text = "";
        Linked.IsEnabled = Requests.IsEnabled = false;
        ActionScroll.ChangeView(0, null, null, true);
        if (rules)
        {
            PanelHint.Text = _dirty ? Get("AnalyzeAgain") : $"{Get("RuleCount")} {_rules.Count:N0}   ·   {Get("LocalOnly")}";
            Results.ItemsSource = _rules.Select(r => new RuleItem(r, RuleName(r), r.MatchDirection switch
            {
                HighlightMatchDirection.RxOnly => "RX", HighlightMatchDirection.TxOnly => "TX",
                HighlightMatchDirection.DeviceRx => "Device RX", HighlightMatchDirection.ExternalTx => "EXT RX",
                _ => Get("Both")
            })).ToArray();
            if (_rules.Count == 0) EmptyState.Text = Get("NoRules");
        }
        else if (search) await ShowSearchAsync(token);
        else if (packets)
        {
            Protocol.SelectedIndex = ProtocolIndex;
            await PacketPageAsync(packet == 0 ? _packetOffset : (packet - 1) / PageSize * PageSize, packet, token);
        }
        else
        {
            var items = run.Rules.Results.Where(r => r.Rule.UseForEvent).OrderByDescending(r => r.Statistics?.Latest)
                .Select(r =>
                {
                    var stats = r.Statistics;
                    var label = RuleName(r.Rule) + (r.Skipped != 0 || r.Error != null ? $"  ·  {Get("Excluded")} {r.Skipped:N0}" : "");
                    return new EventItem(r, label, r.Checked > 0 ? $"{r.Count:N0}" : Get("Unchecked"),
                        Ms(stats?.Minimum), Ms(stats?.Average), Ms(stats?.Maximum),
                        stats?.First.ToString("MM-dd HH:mm:ss.fff") ?? "—", stats?.Latest.ToString("MM-dd HH:mm:ss.fff") ?? "—");
                }).ToArray();
            PanelHint.Text = UiText.Format("EventStatsTotal", "Total {0:N0}", run.Rules.Events) +
                (items.Length == 0 ? "" : "    " + Get("SelectEvent"));
            if (items.Length == 0) EmptyState.Text = Get("NoEvents");
            Results.ItemsSource = items;
        }
        UpdateSelectionActions();
    }

    private void RuleCheck_Click(object sender, RoutedEventArgs args)
    {
        _dirty = true;
        PanelHint.Text = Get("AnalyzeAgain");
    }

    private void UpdateSelectionActions()
    {
        EditRule.IsEnabled = DeleteRule.IsEnabled = Result is LogRule;
        HitFirst.IsEnabled = HitPrev.IsEnabled = HitNext.IsEnabled = HitLast.IsEnabled = HitList.IsEnabled =
            Result is RuleResult { Count: > 0 };
    }

    private async Task ShowSearchAsync(CancellationToken token)
    {
        long count = _search?.Count ?? 0;
        _searchOffset = count > _searchOffset ? _searchOffset : 0;
        SearchPrev.IsEnabled = _searchOffset > 0;
        SearchNext.IsEnabled = _searchOffset + PageSize < count;
        PanelHint.Text = $"{Get("MatchLabel")} {count:N0}";
        SearchRange.Text = count > 0 ? $"{_searchOffset + 1:N0}–{Math.Min(count, _searchOffset + PageSize):N0}" : "0";
        EmptyState.Text = _search == null ? Get("SearchGuide") : count == 0 ? Get("NotFound") : "";
        var run = _run!;
        var results = _search;
        Results.ItemsSource = results == null ? Array.Empty<DisplayRow>() :
            await Task.Run(() => ReadPage(run, results, _searchOffset, token, true), token);
    }

    private async Task EditRulesAsync(Control action, CancellationToken token)
    {
        var selected = Result as LogRule;
        if (action == LoadRules)
        {
            if (!_origin.TryGetTarget(out var source) || source.IsShuttingDown) { Notice.Text = Get("NoSource"); return; }
            _rules = source.LogRules.Select(r => r.Clone()).ToList();
        }
        else if (action == DeleteRule)
        {
            if (selected == null) return;
            _rules.Remove(selected);
        }
        else
        {
            if (action == EditRule && selected == null) return;
            var rule = action == AddRule ? new LogRule
            {
                UseForEvent = true, Mode = _run!.Source.Mode.RxHex ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal
            } : selected!.Clone();
            var dialog = new LogRuleDialog(rule, _colors, Array.Empty<CommandSequence>());
            dialog.UseForAnalysis();
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || dialog.Rule is not { } updated) return;
            if (action == AddRule) _rules.Add(updated);
            else _rules[_rules.IndexOf(selected!)] = updated;
        }
        _dirty = true;
        await ShowPanelAsync(token);
    }

    private void Result_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (Result is LogRule) Dispatch(EditRule);
    }

    private void Result_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_closed || _work != null || _run == null) return;
        UpdateSelectionActions();
        if (Result is DisplayRow row) _ = Execute(token => RevealAsync(row.Id, token));
        else if (Result is RuleResult r) _ = Execute(token => JumpToEventAsync(HitFirst, r, token));
        else if (Result is IProtocolFrame packet) _ = Execute(token => ShowPacketAsync(packet, token));
    }

    private async Task JumpToEventAsync(Control action, RuleResult rule, CancellationToken token)
    {
        if (rule.Rows.Count == 0) { Notice.Text = rule.Error ?? Get(rule.Checked == 0 ? "Unchecked" : "NotFound"); return; }
        if (action == HitList)
        {
            ResetSelection();
            _selection = rule.Rows;
            await ShowPageAsync(0, 0, token);
            Notice.Text = RuleName(rule.Rule);
            return;
        }
        long row = Row;
        bool first = action == HitFirst, last = action == HitLast, next = action == HitNext;
        var at = await Task.Run(() =>
        {
            long rank = first ? 0 : last ? rule.Rows.Count - 1 : next ? rule.Rows.Rank(row + 1) : rule.Rows.Rank(row) - 1;
            return rule.Rows.Page(rank, 1).FirstOrDefault();
        }, token);
        await RevealAsync(at, token);
        if (at > 0) Notice.Text = rule.Error ?? "";
    }

    private async Task PacketPageAsync(long offset, long target, CancellationToken token)
    {
        var run = _run!;
        var packets = run.Packets;
        bool errors = OnlyErrors.IsChecked == true;
        long count = packets == null ? 0 : errors ? packets.Errors.Count : packets.Count;
        _packetOffset = offset = offset >= count ? 0 : offset;
        Linked.IsEnabled = false;
        Requests.IsEnabled = false;
        PacketDetail.Text = "";
        PacketPrev.IsEnabled = offset > 0;
        PacketNext.IsEnabled = offset + PageSize < count;
        PacketRange.Text = count == 0 ? "0" : $"{offset + 1:N0}–{Math.Min(count, offset + PageSize):N0} / {count:N0}";
        PanelHint.Text = packets == null ? (run.Source.Mode.RxHex || run.Source.Mode.TxHex ? Get("PacketInfo") : Get("HexOnly"))
            : $"CRC × {packets.CrcErrors:N0}   ·   {Get("Correlation")} {packets.Replies:N0}   ·   {Get("PacketInfo")}   ·   {Get("Clock")}";
        PacketPane.Visibility = Visibility.Collapsed;
        EmptyState.Text = packets == null ? Get("HexOnly") : count == 0 ? Get("NoPackets") : "";
        if (packets == null)
        {
            if (run.Source.Mode.RxHex || run.Source.Mode.TxHex) EmptyState.Text = Get("ChooseProtocol");
            Results.ItemsSource = null;
            return;
        }
        var frames = await Task.Run(() =>
        {
            using var cursor = run.Source.OpenCursor();
            var ids = errors ? packets.Errors.Page(offset, PageSize) : null;
            var list = new List<(IProtocolFrame Frame, PacketLocation Location)>();
            for (int i = 0; i < PageSize && offset + i < count; i++)
            {
                long id = ids?[i] ?? offset + i + 1;
                list.Add((packets.Read(id, cursor, token), packets.At(id)));
            }
            return list;
        }, token);
        if (_closed) return;
        var items = frames.Select(f =>
        {
            var frame = f.Frame;
            var entry = f.Location;
            var display = new ProtocolFrameRow(frame);
            string related = entry.RelatedId > 0 ? $"#{entry.RelatedId:N0}" : "—";
            if (entry.RelatedId > 0 && entry.RelatedId < frame.Id && entry.DelayTicks > 0)
                related += $" · {TimeSpan.FromTicks(entry.DelayTicks).TotalMilliseconds:0.#} ms";
            return new PacketItem(frame, frame.Timestamp.ToString("HH:mm:ss.fff"), display.DirectionText,
                display.UnitText, display.FunctionCodeText, entry.Echo ? Get("Echo") : display.StatusText, related,
                display.FunctionText);
        }).ToArray();
        Results.ItemsSource = items;
        if (target > 0 && items.FirstOrDefault(r => r.Value.Id == target) is { } selected)
        {
            Results.SelectedItem = selected;
            Results.ScrollIntoView(selected);
            await ShowPacketAsync(selected.Value, token);
        }
    }

    private async Task ShowPacketAsync(IProtocolFrame frame, CancellationToken token)
    {
        var packets = _run!.Packets!;
        var entry = await Task.Run(() => packets.At(frame.Id), token);
        Linked.IsEnabled = entry.RelatedId > 0;
        Requests.IsEnabled = frame is ModbusRtuFrame;
        var span = entry.First == entry.Last ? $"#{entry.First:N0}" : $"#{entry.First:N0}–{entry.Last:N0}";
        string heading = $"{Get("Rows")} {span}   ·   {frame.Length} B    {HexFormatter.Format(frame.Bytes.ToArray())}";
        // Describe() formats a local timestamp. Use the saved wall time here
        // without applying today's PC time zone a second time.
        var local = new DateTimeOffset(frame.Timestamp.DateTime);
        IProtocolFrame display = frame switch
        {
            ModbusRtuFrame m => m with { Timestamp = local },
            BacnetMstpFrame b => b with { Timestamp = local },
            _ => frame
        };
        string details = ProtocolPacketPresentation.Summary(new ProtocolFrameRow(display));
        if (frame is ModbusRtuFrame { ReadMatch: { Area: 3 or 4 } registers } response)
        {
            var values = new System.Text.StringBuilder();
            for (int i = 0; i < registers.Quantity && 5 + i * 2 <= response.Length - 2; i++)
            {
                var word = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(response.Bytes.Span.Slice(3 + i * 2, 2));
                values.Append($"\n[{registers.Address + i}]   {word}   ·   0x{word:X4}");
            }
            details += values.ToString();
        }
        if (frame is ModbusRtuFrame { ReadMatch: { } read, UnitId: byte unit } reply &&
            _devices?.ContainsKey(unit) == true)
        {
            if (_definitions == null)
            {
                var catalog = await ModbusDeviceLibrary.CreateDefault().LoadAsync(token);
                _definitions = catalog.Items.ToDictionary(p => p.Id);
            }
            if (Product(unit) is { } definition)
                heading += "\n" + definition.Name + "\n" + string.Join("\n",
                    ModbusObservedValues.Decode(reply, read, definition).Select(r => r.Details));
        }
        PacketDetail.Text = details + "\n" + heading;
        PacketPane.Visibility = Visibility.Visible;
        ArrangePacketPane();
        await RevealAsync(entry.First, token);
    }

    private ModbusSensorDefinition? Product(int unit) => _devices != null &&
        _devices.TryGetValue(unit, out var id) && _definitions != null && _definitions.TryGetValue(id, out var product)
            ? product.Definition : null;
}
