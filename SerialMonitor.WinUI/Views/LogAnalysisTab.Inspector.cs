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
    private object? Result => (_results.Active ? _results.Selected : Results.SelectedItem) switch
    {
        RuleItem r => r.Value, EventItem e => e.Value, PacketItem p => p.Value, var item => item
    };
    private long _searchOffset;
    private long _packetOffset;
    private static string RuleName(LogRule rule) => string.IsNullOrWhiteSpace(rule.Name) ? rule.Keyword : rule.Name;
    private static string Ms(TimeSpan? interval) => interval is null ? "—" : $"{interval.Value.TotalMilliseconds:N1} ms";

    private async Task HandleAsync(Control action, CancellationToken token)
    {
        var run = _run!;
        if (action == First || action == Last)
        {
            long offset = action == First ? 0 : _raw.Bounds(Available).Maximum;
            await ShowRowsAsync(offset, action == First ? 0 : -1, token);
        }
        else if (action == All) await RevealAsync(Math.Max(1, Row), token);
        else if (action == ReturnToResults && _returnTo is { } saved)
        {
            var top = _raw.Bounds(saved.Rows.Count).Clamp(saved.Offset);
            var page = await LoadRowsAsync(run, saved.Rows, top, token);
            token.ThrowIfCancellationRequested();
            _binding = true;
            Filter.SelectedIndex = saved.FilterIndex;
            _binding = false;
            _selection = saved.Rows;
            _returnTo = null;
            ReturnToResults.Visibility = Visibility.Collapsed;
            DisplayRows(page, top, saved.Rows.Count, 0, savedRank: saved.Rank, savedItem: saved.Item);
        }
        else if (action == PreviousTx)
        {
            var selected = SelectedRecord;
            long row = Row;
            var prev = await Task.Run(() => run.PreviousTx(row), token);
            await RevealAsync(prev, token);
            if (prev > 0 && selected?.At is { } end && SelectedRecord is { At: { } start })
                Notice.Text = $"TX → #{row:N0}   ·   {Ms(end >= start ? end - start : null)}   ·   {Get("Clock")}";
        }
        else if (action == FirstIssue) await RevealAsync(run.FirstExcluded, token);
        else if (action == Go) await GoAsync(token);
        else if (action == Export) await ExportAsync(token);
        else if (action == Marker || action == RunSearch) await SearchAsync(action == Marker, token);
        else if (action == DetailButton && SelectedRecord is { } record) await LoadDetailAsync(record, token);
        else if (action == Recheck)
        {
            var snapshot = _rules.Select(r => r.Clone()).ToArray();
            var updated = await Task.Run(() => run.PrepareRules(snapshot, UpdateRows, token), token);
            var row = Math.Max(1, Row);
            long offset = _raw.Bounds(run.Source.Rows).Anchor(row - 1);
            DisplayRow[] page;
            try
            {
                page = await LoadRowsAsync(run, null, offset, token, rules: updated);
                Publish(token);
            }
            catch { Retire(updated); throw; }
            Retire(run.ReplaceRules(updated));
            _dirty = false;
            ResetSelection();
            RefreshFilters();
            ToolTabs.SelectedItem = EventMode;
            DisplayRows(page, offset, run.Source.Rows, row);
            await ShowPanelAsync(token);
        }
        else if (action == AddRule || action == EditRule || action == DeleteRule || action == LoadRules)
            await EditRulesAsync(action, token);
        else if (action == PacketAt)
        {
            var row = Row;
            if (row == 0 || run.Packets == null) return;
            var id = await Task.Run(() =>
            {
                using var cursor = run.Source.OpenCursor(token);
                return run.Packets.Find(cursor.Read(row));
            }, token);
            token.ThrowIfCancellationRequested();
            if (id == 0) { Notice.Text = Get("NotFound"); return; }
            ToolTabs.SelectedItem = PacketMode;
            OnlyErrors.IsChecked = false;
            await ShowPanelAsync(token, id);
        }
        else if (action == AnalyzePackets)
        {
            var kind = ProtocolAt(Protocol.SelectedIndex);
            bool replace = run.Packets?.Kind != kind;
            RecordedPackets? updated = null;
            PacketSnapshot[] frames;
            try
            {
                updated = replace ? await Task.Run(() => run.PreparePackets(kind, UpdateRows, token), token) : run.Packets;
                frames = await LoadPacketsAsync(run, updated, 0, false, token);
                Publish(token);
            }
            catch
            {
                if (replace) Retire(updated);
                if (!_closed) Protocol.SelectedIndex = ProtocolIndex;
                throw;
            }
            if (replace) Retire(run.ReplacePackets(updated));
            OnlyErrors.IsChecked = false;
            _packetOffset = 0;
            await ShowPanelAsync(token, packetPage: frames);
        }
        else if (action == OnlyErrors)
        {
            try { await PacketPageAsync(0, 0, token); }
            catch
            {
                if (!_closed) OnlyErrors.IsChecked = OnlyErrors.IsChecked != true;
                throw;
            }
        }
        else if (action == Linked && Result is IProtocolFrame frame && run.Packets != null)
        {
            var related = await Task.Run(() => run.Packets.At(frame.Id).RelatedId, token);
            token.ThrowIfCancellationRequested();
            if (related == 0) return;
            var start = _results.Bounds(run.Packets.Count).Anchor(related - 1);
            var frames = await LoadPacketsAsync(run, run.Packets, start, false, token);
            token.ThrowIfCancellationRequested();
            OnlyErrors.IsChecked = false;
            await PacketPageAsync(start, related, token, frames);
        }
        else if (action == Requests && Result is ModbusRtuFrame anchor && run.Packets is { } packets)
        {
            var rows = await Task.Run(() =>
            {
                using var cursor = run.Source.OpenCursor(token);
                var recent = packets.Recent(anchor.Id, cursor, token);
                var labels = new string[recent.Length];
                string count = Get("RequestCount"), period = Get("Period"), mean = Get("Mean"), exceptions = Get("Exceptions");
                for (int i = 0; i < labels.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = new ModbusRequestRow(recent[i], anchor.Timestamp, Product(recent[i].Key.Unit));
                    labels[i] = $"{row.Identifier}   {row.Description}\n{count} {row.Count}  ·  {period} {row.Period}  ·  {mean} {row.Average}  ·  {exceptions} {row.Exceptions}";
                }
                return labels;
            }, token);
            token.ThrowIfCancellationRequested();
            if (rows.Length == 0) { Notice.Text = Get("NotFound"); return; }
            var table = new ListView { ItemContainerStyle = (Style)Application.Current.Resources["ModbusPreviewListItemStyle"],
                MaxHeight = 340, SelectionMode = ListViewSelectionMode.None };
            table.ItemsSource = rows;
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

    private async Task ShowPanelAsync(CancellationToken token, long packet = 0,
        DisplayRow[]? searchPage = null, PacketSnapshot[]? packetPage = null)
    {
        var run = _run!;
        _results.Unbind();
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
        else if (search) await ShowSearchAsync(token, searchPage);
        else if (packets)
        {
            Protocol.SelectedIndex = ProtocolIndex;
            await PacketPageAsync(packet == 0 ? _packetOffset : _results.Bounds(run.Packets?.Count ?? 0).Anchor(packet - 1), packet, token, packetPage);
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

    private void ShowResultRange(long first, int visible, long total)
    {
        if (ReferenceEquals(ToolTabs.SelectedItem, PacketMode))
        {
            _packetOffset = first;
            PacketRange.Text = Range(first, visible, total);
        }
        else
        {
            _searchOffset = first;
            SearchRange.Text = Range(first, visible, total);
        }
    }

    private async Task ShowSearchAsync(CancellationToken token, DisplayRow[]? page = null)
    {
        long count = _search?.Count ?? 0;
        long start = _results.Bounds(count).Clamp(_searchOffset);
        var run = _run!;
        var results = _search;
        page ??= results == null ? Array.Empty<DisplayRow>() :
            await LoadRowsAsync(run, results, start, token, true);
        token.ThrowIfCancellationRequested();
        PanelHint.Text = $"{Get("MatchLabel")} {count:N0}";
        EmptyState.Text = _search == null ? Get("SearchGuide") : count == 0 ? Get("NotFound") : "";
        _results.Bind(count, start, page, -1, async (first, length, ct) =>
            await Task.Run(() => ReadRows(run, results, first, ct, true, null, length, scrolling: true), ct));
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
        if (_closed || _work != null || _run == null || _results.Changing) return;
        _results.SelectCurrent();
        UpdateSelectionActions();
        if (Result is DisplayRow row) _ = Execute(token => RevealAsync(row.Id, token), resultNavigation: true);
        else if (Result is RuleResult r) _ = Execute(token => JumpToEventAsync(HitFirst, r, token));
        else if (Result is IProtocolFrame packet) _ = Execute(token => ShowPacketAsync(packet, token), resultNavigation: true);
    }

    private async Task JumpToEventAsync(Control action, RuleResult rule, CancellationToken token)
    {
        if (rule.Rows.Count == 0) { Notice.Text = rule.Error ?? Get(rule.Checked == 0 ? "Unchecked" : "NotFound"); return; }
        if (action == HitList)
        {
            var run = _run!;
            var page = await LoadRowsAsync(run, rule.Rows, 0, token);
            token.ThrowIfCancellationRequested();
            ResetSelection();
            _selection = rule.Rows;
            DisplayRows(page, 0, _selection.Count, 0);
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

    private sealed record PacketSnapshot(IProtocolFrame Frame, PacketLocation Location);

    private Task<PacketSnapshot[]> LoadPacketsAsync(SavedLogAnalysis run, RecordedPackets? packets, long offset,
        bool errors, CancellationToken token)
    {
        int take = _results.ReadSize;
        return Task.Run(() => ReadPackets(run, packets, offset, errors, token, take), token);
    }

    private static PacketSnapshot[] ReadPackets(SavedLogAnalysis run, RecordedPackets? packets, long offset,
        bool errors, CancellationToken token, int take)
    {
        token.ThrowIfCancellationRequested();
        if (packets == null) return [];
        using var cursor = run.Source.OpenCursor(token);
        var ids = errors ? packets.Errors.Page(offset, take) : null;
        var list = new PacketSnapshot[ids?.Length ?? (int)Math.Clamp(packets.Count - offset, 0, take)];
        for (int i = 0; i < list.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            long id = ids?[i] ?? offset + i + 1;
            var location = packets.At(id);
            list[i] = new(packets.Read(id, cursor, token, location), location);
        }
        return list;
    }

    private async Task PacketPageAsync(long offset, long target, CancellationToken token, PacketSnapshot[]? frames = null)
    {
        var run = _run!;
        var packets = run.Packets;
        bool errors = OnlyErrors.IsChecked == true;
        long count = packets == null ? 0 : errors ? packets.Errors.Count : packets.Count;
        // Supplied frames already have an exact rank. A resize during their
        // read may change the viewport, never where those frames came from.
        if (frames == null)
        {
            offset = _results.Bounds(count).Clamp(offset);
            frames = await LoadPacketsAsync(run, packets, offset, errors, token);
        }
        token.ThrowIfCancellationRequested();
        _packetOffset = offset;
        Linked.IsEnabled = false;
        Requests.IsEnabled = false;
        PacketDetail.Text = "";
        PacketRange.Text = "0";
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
        static PacketItem[] Format(PacketSnapshot[] data) => data.Select(f =>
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
        var items = Format(frames);
        int selected = target > 0 ? Array.FindIndex(items, item => item.Value.Id == target) : -1;
        _results.Bind(count, offset, items, selected, async (start, length, ct) =>
        {
            var rows = await Task.Run(() => ReadPackets(run, packets, start, errors, ct, length), ct);
            ct.ThrowIfCancellationRequested();
            return Format(rows);
        });
        if (selected >= 0) await ShowPacketAsync(items[selected].Value, token);
    }

    private async Task ShowPacketAsync(IProtocolFrame frame, CancellationToken token)
    {
        PacketPane.Visibility = Visibility.Collapsed;
        PacketDetail.Text = "";
        Requests.IsEnabled = Linked.IsEnabled = false;
        var packets = _run!.Packets!;
        var entry = await Task.Run(() => packets.At(frame.Id), token);
        token.ThrowIfCancellationRequested();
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
                token.ThrowIfCancellationRequested();
                _definitions = catalog.Items.ToDictionary(p => p.Id);
            }
            if (Product(unit) is { } definition)
                heading += "\n" + definition.Name + "\n" + string.Join("\n",
                    ModbusObservedValues.Decode(reply, read, definition).Select(r => r.Details));
        }
        await RevealAsync(entry.First, token);
        token.ThrowIfCancellationRequested();
        Linked.IsEnabled = entry.RelatedId > 0;
        Requests.IsEnabled = frame is ModbusRtuFrame;
        PacketDetail.Text = details + "\n" + heading;
        PacketPane.Visibility = Visibility.Visible;
        ArrangePacketPane();
    }

    private ModbusSensorDefinition? Product(int unit) => _devices != null &&
        _devices.TryGetValue(unit, out var id) && _definitions != null && _definitions.TryGetValue(id, out var product)
            ? product.Definition : null;
}
