using SerialMonitor.Core.Sequences;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Models;

// Fixed-size run telemetry. Mutated by the sequence callbacks on the UI context;
// displayed by the existing status timer, independently of the selected sequence.
internal sealed class SequenceTxActivity(TimeProvider? clock = null)
{
    internal const int MaxNamePreviewLength = 80;
    internal const int MaxCommandPreviewLength = 160;
    internal const int MaxPhasePreviewLength = 160;
    // The app language is fixed at startup. Keep resource lookups out of the status timer.
    private static class Labels
    {
        public static readonly string Position = UiText.Get("SequenceActivityPosition", "Repeat {0:N0} · Step {1:N0}/{2:N0}");
        public static readonly string Last = UiText.Get("SequenceActivityLast", "{0:MM-dd HH:mm:ss} ({1:N0}s ago)");
        public static readonly string None = UiText.Get("SequenceActivityNone", "none");
        public static readonly string Remaining = UiText.Get("SequenceActivityRemaining", "{0} {1:N0}s remaining");
        public static readonly string Summary = UiText.Get("SequenceActivitySummary", "TX OK {0:N0}/{1:N0} · Failed {2:N0} | Last TX {3}");
        public static readonly string Details = UiText.Get("SequenceActivityDetails", "Last successful command: {0}\nLong names, commands and errors are shown as short previews (…). TX OK means the app completed the send. Device receipt and execution are unconfirmed. Failed counts send attempts including retries. Counts reset at the next run.");
        public static readonly string Automation = UiText.Get("SequenceActivityAutomation", "AI/CLI (see sequence run status)");
        public static readonly string Start = UiText.Get("SequenceActivityStart", "Starting");
        public static readonly string Send = UiText.Get("SequenceActivitySend", "Sending");
        public static readonly string Delay = UiText.Get("SequenceActivityDelay", "Delay");
        public static readonly string Match = UiText.Get("SequenceActivityMatch", "RX matched · Delay");
        public static readonly string Fail = UiText.Get("SequenceActivityFail", "TX failed");
        public static readonly string Reconnect = UiText.Get("SequenceActivityReconnect", "Waiting for reconnect");
        public static readonly string Done = UiText.Get("SequenceActivityDone", "Completed");
        public static readonly string ResultError = UiText.Get("SequenceActivityResultError", "Result recording failed");
        public static readonly string Stopped = UiText.Get("SequenceStopped", "Stopped");
        public static readonly string Stopping = UiText.Get("SequenceStopping", "Stopping");
        public static readonly string Paused = UiText.Get("SequencePaused", "Paused");
        public static readonly string Rx = UiText.Get("StepCheckKind", "RX Check");
        public static readonly string Idle = UiText.Get("SequenceIdle", "No sequence run yet");
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private string _name = string.Empty;
    private string _position = string.Empty;
    private string _phase = "No run yet";
    private string _lastCommand = string.Empty;
    private int _total;
    private int _sent;
    private long _failedAttempts;
    private DateTimeOffset? _lastSent;
    private long _lastSentTimestamp;
    private long _delayStartedTimestamp;
    private int _delayMs;
    private SequenceExecutionControl? _control;

    public void Begin(string name, int total, SequenceExecutionControl? control = null)
    {
        _control = control;
        _name = Preview(name, MaxNamePreviewLength);
        _total = total;
        _sent = 0;
        _failedAttempts = 0;
        _lastSent = null;
        _lastCommand = string.Empty;
        _position = string.Empty;
        _phase = "Starting";
        _delayMs = 0;
    }

    public void Sending(int position, int stepsPerRepeat)
    {
        _position = string.Format(Labels.Position, position / stepsPerRepeat + 1, position % stepsPerRepeat + 1, stepsPerRepeat);
        _phase = "Sending";
    }

    public void Sent(string command, int delayMs)
    {
        _sent++;
        _lastCommand = Preview(command, MaxCommandPreviewLength);
        _lastSent = _clock.GetLocalNow();
        _lastSentTimestamp = _clock.GetTimestamp();
        _delayStartedTimestamp = _lastSentTimestamp;
        _delayMs = delayMs;
        _phase = "Delay";
    }

    public void FailedAttempt()
    {
        _failedAttempts++;
        _phase = "TX failed";
    }

    public void SetPhase(string phase) => _phase = Preview(phase, MaxPhasePreviewLength);

    public void BeginDelay()
    {
        _delayStartedTimestamp = _clock.GetTimestamp();
        _phase = "Delay";
    }

    public void UpdateAutomationProgress(int sent, int failedAttempts, string phase)
    {
        sent = Math.Clamp(sent, 0, _total);
        if (sent > _sent)
        {
            _lastSent = _clock.GetLocalNow();
            _lastSentTimestamp = _clock.GetTimestamp();
            _lastCommand = Labels.Automation;
        }
        _sent = sent;
        _failedAttempts = Math.Max(0, failedAttempts);
        SetPhase(phase);
    }

    // Slice before inspecting characters: work and retained memory are bounded even
    // when the original command is megabytes long. Never alter the actual TX payload.
    private static string Preview(string value, int limit)
    {
        var length = Math.Min(value.Length, limit);
        if (length < value.Length && length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        var preview = value[..length];
        preview = string.Create(preview.Length, preview, (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = char.IsControl(source[i]) || source[i] is '\u2028' or '\u2029' ? ' ' : source[i];
        });
        return length < value.Length ? preview + "…" : preview;
    }

    private string PhaseLabel => _phase switch
    {
        "Starting" => Labels.Start,
        "Sending" => Labels.Send,
        "Delay" => Labels.Delay,
        "TX failed" => Labels.Fail,
        "Waiting for reconnect" => Labels.Reconnect,
        "Completed" => Labels.Done,
        "Result recording failed" => Labels.ResultError,
        "Stopped" => Labels.Stopped,
        "Stopping" => Labels.Stopping,
        "Paused" => Labels.Paused,
        "RX Check" => Labels.Rx,
        _ => _phase
    };

    public string Summary
    {
        get
        {
            if (_name.Length == 0) return Labels.Idle;
            var age = _lastSent.HasValue ? _clock.GetElapsedTime(_lastSentTimestamp).TotalSeconds : 0;
            var last = _lastSent.HasValue ? string.Format(Labels.Last, _lastSent, Math.Floor(age)) : Labels.None;
            var counts = string.Format(Labels.Summary, _sent, _total, _failedAttempts, last);
            if (_control?.Remaining is { } remaining)
            {
                var wait = _phase.StartsWith("RX matched", StringComparison.Ordinal) ? Labels.Match : PhaseLabel;
                var timer = string.Format(Labels.Remaining, wait, Math.Ceiling(remaining.TotalSeconds));
                return $"{timer} | {_position} | {_name} | {counts}";
            }
            var phase = _control is null && _phase == "Delay"
                ? string.Format(Labels.Remaining, Labels.Delay,
                    Math.Max(0, Math.Ceiling(_delayMs / 1000d - _clock.GetElapsedTime(_delayStartedTimestamp).TotalSeconds)))
                : PhaseLabel;
            return $"{_name} | {counts} | {_position} · {phase}";
        }
    }

    public string Details => Summary + "\n" + string.Format(Labels.Details, _lastSent.HasValue ? _lastCommand : Labels.None);
}
