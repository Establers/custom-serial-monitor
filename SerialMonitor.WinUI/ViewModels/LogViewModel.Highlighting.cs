using System.Globalization;
using System.Text;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    // Each direction owns bounded match and display context. Only the
    // chronological list of visible rows is shared across the two sources.
    private sealed class RuleStream
    {
        internal StreamingHighlightRuleMatcher Highlight = new();
        internal StreamingHighlightRuleMatcher Filter = new();
        internal HexFilterLineContext HexLine = new();
        internal TerminalFilterLineContext TerminalLine = new();
        internal Queue<VisibleHistory.Slot> Lines = new();
        internal LogRuleMatcher.CompiledHighlightRule[]? Rules;
        internal LogRuleMatcher.CompiledHighlightRule? Winner;
        internal long Position;
        internal long Start;

        internal TerminalHighlightContext Capture() => new(Rules, Winner, Position, Start);

        internal void Forget(long removedId)
        {
            while (Lines.TryPeek(out var line) && line.Id <= removedId) Lines.Dequeue();
        }
    }

    private RuleStream _device = new();
    private RuleStream _external = new();
    private RuleStream? _lastRx;

    private RuleStream StreamFor(LogLine line) => line.IsExternalInput ? _external : _device;

    private void ResetRuleStreams()
    {
        _device = new();
        _external = new();
        _lastRx = null;
    }

    private readonly record struct TerminalHighlightContext(
        LogRuleMatcher.CompiledHighlightRule[]? Rules, LogRuleMatcher.CompiledHighlightRule? Winner,
        long Position, long Start);

    private LogRuleMatcher.CompiledHighlightRule? ResolveTerminalLineHighlight(
        RetainedLogLine retained, StreamingHighlightRuleMatcher.MatchResult match, StringBuilder? appendedText)
    {
        var line = retained.Line;
        var stream = StreamFor(line);
        if (line.Direction != LogDirection.Rx)
            return match.Rule;

        if (match.BreakBefore ||
            !ReferenceEquals(stream.Rules, retained.HighlightRules))
        {
            stream.Lines.Clear();
            stream.Winner = null;
            stream.Start = retained.TerminalLineStart > 0 ? retained.TerminalLineStart : retained.LineId;
        }
        stream.Rules = retained.HighlightRules;
        stream.Position = retained.LineId;

        // Receipt-time state survives screen eviction. It is scoped to this
        // rule snapshot, so editing rules never recolors older logical lines.
        var winner = PreferTerminalHighlight(stream, stream.Winner,
            retained.TerminalLineHighlight?.Rule.Mode == ActiveRuleMode ? retained.TerminalLineHighlight : null);
        winner = PreferTerminalHighlight(stream, winner, match.Rule);
        if (!ReferenceEquals(winner, stream.Winner))
        {
            stream.Winner = winner;
            if (winner is not null) RecolorTerminalLines(stream, winner, appendedText);
        }
        return winner;
    }

    private LogRuleMatcher.CompiledHighlightRule? PreferTerminalHighlight(RuleStream stream,
        LogRuleMatcher.CompiledHighlightRule? current, LogRuleMatcher.CompiledHighlightRule? candidate)
    {
        if (candidate is null) return current;
        if (current is null || candidate.Rule.Priority > current.Rule.Priority) return candidate;
        if (candidate.Rule.Priority == current.Rule.Priority &&
            Array.IndexOf(stream.Rules!, candidate) < Array.IndexOf(stream.Rules!, current)) return candidate;
        return current;
    }

    private void RecolorTerminalLines(RuleStream stream, LogRuleMatcher.CompiledHighlightRule winner, StringBuilder? appendedText)
    {
        FlushActivePartialRxLineToNodes();
        TryBuildAnsiColor(winner.Rule, out var color);
        // OSC 778 only changes already-written cells of the tagged line. New
        // text uses ordinary SGR; snapshots contain only ordinary ANSI text.
        var sgr = string.IsNullOrEmpty(color) ? "0" : color[2..^1];
        foreach (var slot in stream.Lines)
        {
            ref var line = ref slot.Edit();
            var display = string.IsNullOrEmpty(color) ? line.SearchText : color + line.SearchText + AnsiReset;
            var delta = display.Length - line.DisplayText.Length;
            line.DisplayText = display;
            line.Length += delta;
            _visibleCharacterCount += delta;
            if (_partialRxLine?.Id == line.Id)
            {
                // A plain display may share its continuation builder with
                // search. Recolor only the display, preserving searchable text.
                if (_partialRxDisplayBuilder is { } displayBuilder)
                {
                    if (ReferenceEquals(display, line.SearchText))
                        _partialRxDisplayBuilder = _partialRxSearchableBuilder;
                    else if (ReferenceEquals(displayBuilder, _partialRxSearchableBuilder))
                        _partialRxDisplayBuilder = new StringBuilder(display);
                    else displayBuilder.Clear().Append(display);
                }
                _partialRxLineDirty = false;
            }
            appendedText?.Append("\u001b]778;").Append(line.Id.ToString(CultureInfo.InvariantCulture))
                .Append(';').Append(sgr).Append(XtermOscTerminator);
        }
    }

    private void PublishRuleStream(RuleStream live, RuleStream rebuilt)
    {
        var prior = live.Capture();
        live.Filter = rebuilt.Filter.WithLatestContext(live.Filter, live.Highlight, _viewFilters, ActiveRuleMode);
        live.HexLine = rebuilt.HexLine;
        live.TerminalLine = rebuilt.TerminalLine;
        live.Rules = rebuilt.Rules;
        live.Winner = rebuilt.Winner;
        live.Position = rebuilt.Position;
        live.Start = rebuilt.Start;
        live.Lines = rebuilt.Lines;
        RestoreTerminalHighlightContext(live, prior);
    }

    private void RestoreLiveStream(RuleStream stream, RuleStream live)
    {
        if (stream.Highlight.LastRxPosition < live.Highlight.LastRxPosition) stream.Highlight = live.Highlight;
        RestoreTerminalHighlightContext(stream, live.Capture());
        stream.Filter = stream.Filter.WithLatestContext(live.Filter, live.Highlight, _viewFilters, ActiveRuleMode);
    }

    private void RestoreTerminalHighlightContext(RuleStream stream, TerminalHighlightContext live)
    {
        if (live.Position <= stream.Position) return;
        if (live.Start != stream.Start)
        {
            stream.Lines.Clear();
            if (ReferenceEquals(stream, _lastRx)) CompleteActivePartialRxVisualLine();
        }
        stream.Rules = live.Rules;
        stream.Winner = live.Winner;
        stream.Position = live.Position;
        stream.Start = live.Start;
        if (live.Winner is not null) RecolorTerminalLines(stream, live.Winner, appendedText: null);
    }
}
