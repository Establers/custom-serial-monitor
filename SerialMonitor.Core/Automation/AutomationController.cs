using System.Text;
using System.Text.Json;

namespace SerialMonitor.Core.Automation;

public sealed record AutomationDeviceState(bool Connected, string Port, int BaudRate, long SessionGeneration,
    string Encoding, long SerialErrors, bool Busy, string? LastError,
    int DataBits = 8, string Parity = "None", string StopBits = "One", string Handshake = "None",
    string Mode = "terminal", int ByteTimeoutMs = 40, string? BusyReason = null, string? GuiVersion = null,
    string? ControlApiVersion = null, IReadOnlyList<string>? SupportedFeatures = null,
    string? InstanceId = null, string? TabName = null, int? TabNumber = null, bool? IsActiveTab = null);

// The WinUI adapter performs only UI-owned operations on its dispatcher. Capture,
// persistence, paging and transport remain in background services.
public interface IAutomationDevice
{
    CaptureConnection Connection { get; }
    Task<object> InvokeAsync(string operation, JsonElement arguments, CancellationToken cancellationToken);
}

public sealed class AutomationController(IAutomationDevice device, RxCaptureService captures, AutomationAccess? access = null,
    DeviceReservations? reservations = null) : IAsyncDisposable
{
    private readonly AutomationSequenceRunner _sequences = new(device, captures, access, reservations);

    public bool CancelActiveSequence() => _sequences.CancelActive();
    public ValueTask DisposeAsync() => _sequences.DisposeAsync();

    public async Task<AutomationResponse> HandleAsync(AutomationRequest request, CancellationToken cancellationToken)
    {
        access?.Begin();
        var response = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        access?.Complete(request.Operation, response);
        return response;
    }

    private async Task<AutomationResponse> DispatchAsync(AutomationRequest request, CancellationToken cancellationToken)
    {
        try
        {
            access?.Demand(request.Operation);
            AutomationArguments.Validate(request.Operation, request.Arguments, allowReadScope: true);
            if (DeviceReservations.Manages(request.Operation) || request.Arguments.TryGetProperty("reservationId", out _))
            {
                if (reservations is null)
                    throw new AutomationException("unsupported_reservation", "Use a GUI supporting device reservations.");
                if (DeviceReservations.Manages(request.Operation))
                {
                    var current = (AutomationDeviceState)await device.InvokeAsync("status", default, cancellationToken).ConfigureAwait(false);
                    access?.Demand(request.Operation);
                    return AutomationResponse.Ok(await reservations.ManageAsync(request.Operation, request.Arguments,
                        current, cancellationToken).ConfigureAwait(false));
                }
            }
            CaptureSource? source = null;
            if ((request.Operation is "status" or "read_capture" or "list_captures" ||
                AutomationArguments.SupportsConnectionScope(request.Operation)) &&
                request.Arguments.TryGetProperty("sessionGeneration", out var generation))
            {
                source = new(request.Arguments.String("port")!, generation.GetInt64());
                CheckSource(source.Value);
                if (AutomationArguments.SupportsConnectionScope(request.Operation) &&
                    request.Operation is not ("cancel_capture" or "sequence_cancel" or "sequence_status" or "report" or "read_live"))
                {
                    var live = (AutomationDeviceState)await device.InvokeAsync("status", default, cancellationToken).ConfigureAwait(false);
                    if (!live.Connected || live.SessionGeneration != source.Value.Generation ||
                        live.InstanceId is not null && request.Arguments.String("instanceId", live.InstanceId) != live.InstanceId)
                        throw new AutomationException("session_mismatch", "The selected serial connection changed.");
                    if (!string.Equals(live.Port, source.Value.Port, StringComparison.OrdinalIgnoreCase))
                        throw new AutomationException("port_mismatch", "The selected serial port changed.");
                    access?.Demand(request.Operation);
                }
            }
            using var cancellationGuard = reservations is not null && request.Operation is ("cancel_capture" or "sequence_cancel")
                ? await reservations.EnterAsync(request.Operation, request.Arguments,
                    (AutomationDeviceState)await device.InvokeAsync("status", default, cancellationToken).ConfigureAwait(false),
                    cancellationToken).ConfigureAwait(false)
                : null;
            access?.Demand(request.Operation);
            object data;
            switch (request.Operation)
            {
                case "status":
                case "get_control_lines":
                case "ports":
                case "list_commands":
                case "event_stats":
                case "sequence_list":
                case "sequence_get":
                case "rule_list":
                    data = await device.InvokeAsync(request.Operation, request.Arguments, cancellationToken).ConfigureAwait(false);
                    break;
                case "connect":
                case "disconnect":
                case "set_mode":
                case "configure":
                case "set_control_line":
                case "sequence_save":
                case "sequence_delete":
                case "rule_apply":
                case "command_apply":
                    if (request.Operation == "set_mode" && request.Arguments.String("mode") is not ("terminal" or "hex"))
                        throw new AutomationException("invalid_argument", "mode must be terminal or hex. Changing mode clears the visible log and changes GUI manual TX interpretation; per-call txMode is independent.");
                    if (request.Operation == "configure")
                        _ = AutomationSerialConfiguration.Parse(request.Arguments);
                    if (request.Operation == "set_control_line")
                        _ = AutomationControlLineChange.Parse(request.Arguments);
                    if (request.Operation == "sequence_save")
                    {
                        if (!request.Arguments.TryGetProperty("sequence", out var definition))
                            throw new AutomationException("invalid_argument", "sequence is required.");
                        _ = AutomationSequenceValidation.Parse(definition);
                    }
                    return await ControlAsync(request, cancellationToken, source).ConfigureAwait(false);
                case "sequence_start":
                    data = await _sequences.StartAsync(request.Arguments, cancellationToken).ConfigureAwait(false);
                    break;
                case "sequence_status":
                    data = _sequences.Status(request.Arguments.String("runId"), source);
                    break;
                case "sequence_cancel":
                    data = _sequences.Cancel(request.Arguments.String("runId")
                        ?? throw new AutomationException("invalid_argument", "runId is required to cancel a sequence run."), source);
                    break;
                case "modbus_read":
                case "modbus_write":
                {
                    var arguments = AutomationModbus.CreateCapture(request.Operation, request.Arguments);
                    var capture = await RunCaptureAsync(new("send_and_capture", arguments), cancellationToken, modbus: true).ConfigureAwait(false);
                    return AutomationModbus.Complete(request.Operation, request.Arguments, capture);
                }
                case "command_run":
                {
                    // The adapter resolves the reviewed ID and defaults together.
                    // Freeze that payload before entering the ordinary session-fenced TX path.
                    var command = (AutomationSavedCommand)await device.InvokeAsync("command_run", request.Arguments, cancellationToken).ConfigureAwait(false);
                    var args = AutomationQuickInput.CaptureArguments(command, request.Arguments);
                    return await RunCaptureAsync(new("send_and_capture", args), cancellationToken).ConfigureAwait(false);
                }
                case "send":
                case "capture_rx":
                case "send_and_capture":
                    return await RunCaptureAsync(request, cancellationToken).ConfigureAwait(false);
                case "read_live":
                    data = await captures.ReadLiveAsync(request.Arguments.String("captureId")!,
                        request.Arguments.Integer("offset", 0), request.Arguments.Integer("limit", 16384),
                        request.Arguments.String("format", "hex")!, cancellationToken, source).ConfigureAwait(false);
                    break;
                case "read_capture":
                {
                    var id = request.Arguments.String("captureId") ?? throw new AutomationException("invalid_argument", "captureId is required.");
                    var offset = request.Arguments.Integer("offset", 0);
                    var capture = captures.GetResult(id);
                    if (source is { } requested && !requested.Matches(capture))
                        throw new AutomationException("capture_not_found", "Capture not found or expired.");
                    data = new
                    {
                        capture,
                        page = await captures.ReadAsync(id, offset, request.Arguments.Integer("limit", 16384),
                            request.Arguments.String("format", capture.PreviewFormat ?? (capture.TxMode == "hex" ? "hex" : "text"))!, cancellationToken).ConfigureAwait(false)
                    };
                    break;
                }
                case "report":
                {
                    var run = request.Arguments.String("runId") is { } runId ? _sequences.Status(runId, source) : null;
                    if (run?.State == "running")
                        throw new AutomationException("busy", "The sequence is still running. Inspect sequence status first.");
                    var capture = run is null ? captures.GetResult(request.Arguments.String("captureId")!) : run.Capture;
                    if (source is { } requested && capture is not null && !requested.Matches(capture))
                        throw new AutomationException("capture_not_found", "Capture not found or expired.");
                    data = new
                    {
                        schemaVersion = 1, exportedAt = DateTimeOffset.UtcNow,
                        kind = run is null ? "capture" : "sequence", run, capture,
                        summary = new
                        {
                            sent = run?.Steps.Count(step => step.SendStatus == "sent") ?? (capture?.SendStatus == "sent" ? 1 : 0),
                            matched = run?.Steps.Count(step => step.MatchStatus == "matched") ?? 0,
                            notMatched = run?.Steps.Count(step => step.MatchStatus == "not_matched") ?? 0,
                            inconclusive = run?.Steps.Count(step => step.MatchStatus == "inconclusive") ?? 0,
                            completeRx = capture is { CaptureStatus: "completed", RxGapDetected: false, DroppedBytes: 0 }
                        }
                    };
                    break;
                }
                case "list_captures":
                    data = await captures.ListAsync(request.Arguments.Integer("offset", 0),
                        request.Arguments.Integer("limit", 10), request.Arguments.String("requestId"), source, cancellationToken).ConfigureAwait(false);
                    break;
                case "cancel_capture":
                    data = new { canceled = _sequences.CancelCaptureWhenIdle(request.Arguments.String("requestId"), source) };
                    break;
                default: throw new AutomationException("unknown_operation", "Unknown operation: " + request.Operation);
            }
            if (source is { } selected)
            {
                access?.Demand(request.Operation);
                CheckSource(selected);
                if (request.Operation == "status" && (data is not AutomationDeviceState status || !status.Connected ||
                    status.SessionGeneration != selected.Generation || status.Port != selected.Port))
                    throw new AutomationException("session_mismatch", "Shared serial connection changed.");
            }
            return AutomationResponse.Ok(data);
        }
        catch (AutomationException ex) { return AutomationResponse.Fail(ex.Code, ex.Message); }
        catch (OperationCanceledException) { return AutomationResponse.Fail("canceled", "Operation canceled; a TX already started is not rolled back."); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        { return AutomationResponse.Fail("invalid_argument", ex.Message); }
        catch (Exception ex) { return AutomationResponse.Fail("operation_failed", ex.Message); }
    }

    private void CheckSource(CaptureSource source)
    {
        var current = device.Connection;
        if (!current.Connected || current.Generation != source.Generation)
            throw new AutomationException("session_mismatch", "Shared serial connection changed.");
    }

    private sealed record CaptureResponse(CaptureResult Capture, CapturePage? Page, AutomationError? ControlError = null);

    private async Task<AutomationResponse> ControlAsync(AutomationRequest request, CancellationToken token, CaptureSource? source)
    {
        token.ThrowIfCancellationRequested();
        var reserved = await device.InvokeAsync("reserve", JsonSerializer.SerializeToElement(new { operation = request.Operation }), token).ConfigureAwait(false);
        object? committed = null;
        Exception? failure = null;
        try
        {
            token.ThrowIfCancellationRequested();
            access?.Demand(request.Operation);
            using var admission = reservations is null ? null : await reservations.EnterAsync(request.Operation,
                request.Arguments, (AutomationDeviceState)reserved, token).ConfigureAwait(false);
            access?.Demand(request.Operation);
            if (source is { } selected) CheckSource(selected);
            if (request.Operation == "connect" && request.Arguments.TryGetProperty("sessionGeneration", out _))
                AutomationArguments.CheckSession(request.Arguments, device.Connection.Generation);
            committed = await device.InvokeAsync(request.Operation, request.Arguments, token).ConfigureAwait(false);
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            try { await device.InvokeAsync("release", default, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { failure ??= ex; }
        }
        if (failure is null) return AutomationResponse.Ok(committed!);
        if (committed is not null)
            return AutomationResponse.Fail(failure is AutomationException a ? a.Code : "post_control_error",
                "The operation completed but GUI cleanup failed: " + failure.Message + " Inspect data before retrying.", committed);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        throw new InvalidOperationException("Control did not produce a result.");
    }

    private async Task<AutomationResponse> RunCaptureAsync(AutomationRequest request, CancellationToken cancellationToken, bool modbus = false)
    {
        var result = await CaptureAsync(request, cancellationToken, modbus).ConfigureAwait(false);
        if (result.ControlError is { } controlError)
            return AutomationResponse.Fail(controlError.Code, controlError.Message, result);
        if (result.Capture.CaptureStatus == "completed") return AutomationResponse.Ok(result);
        var detail = result.Capture.Error is { } error ? $" {error}" : "";
        return AutomationResponse.Fail(result.Capture.CaptureStatus,
            $"RX capture ended with status '{result.Capture.CaptureStatus}'.{detail} Inspect capture/page and sendStatus; do not automatically retry TX.",
            result);
    }

    private async Task<CaptureResponse> CaptureAsync(AutomationRequest request, CancellationToken cancellationToken, bool modbus)
    {
        var args = request.Arguments;
        var isSend = request.Operation != "capture_rx";
        var previewBytes = args.Integer("previewBytes", 16384);
        if (previewBytes is < 4 or > 65536)
            throw new AutomationException("invalid_argument", "previewBytes must be between 4 and 65536. It limits the returned page, not RX collection.");
        var options = new CaptureOptions(
            request.Operation == "send" ? 0 : args.Integer("durationMs", 2000),
            isSend ? args.String("command") : null,
            args.String("txMode", "text")!, args.String("lineEnding", "crlf")!);
        var format = args.String("format", options.TxMode == "hex" ? "hex" : "text");
        if (format is not ("text" or "hex"))
            throw new AutomationException("invalid_argument", "format must be text or hex.");
        options = options with { PreviewFormat = format, RequestId = args.String("requestId") };
        if (options.DurationMs is < 0 or > 60000 || options.TxMode is not ("text" or "hex") ||
            options.LineEnding is not ("none" or "cr" or "lf" or "crlf") ||
            (isSend && (string.IsNullOrEmpty(options.Command) || options.Command.Length > 16384)))
            throw new AutomationException("invalid_argument", "Check command (1..16384 characters), durationMs (0..60000), txMode and lineEnding.");
        var state = (AutomationDeviceState)await device.InvokeAsync("reserve", args, cancellationToken).ConfigureAwait(false);
        CaptureResponse? response = null;
        Exception? failure = null;
        try
        {
            using var admission = reservations is null ? null : await reservations.EnterAsync(request.Operation,
                args, state, cancellationToken).ConfigureAwait(false);
            AutomationArguments.CheckSession(args, state.SessionGeneration);
            options = options with { RequiredGeneration = state.SessionGeneration, RequireQuietStart = modbus };
            var expectedPort = args.String("port");
            if (expectedPort is not null && !string.Equals(expectedPort, state.Port, StringComparison.OrdinalIgnoreCase))
                throw new AutomationException("port_mismatch", "GUI is connected to " + state.Port + ", not the requested port.");
            if (isSend) await device.InvokeAsync("validate_send", args, cancellationToken).ConfigureAwait(false);
            var encoding = state.Encoding switch
            {
                "Ascii" => Encoding.ASCII,
                "Cp949" => Encoding.GetEncoding(949),
                _ => Encoding.UTF8
            };
            access?.Demand(request.Operation);
            var result = await captures.CaptureAsync(options, state.Port, encoding, () => device.Connection,
                isSend ? async token =>
                {
                    access?.Demand("send");
                    await device.InvokeAsync("send", AutomationSendContext.Bind(args, state.SessionGeneration), token).ConfigureAwait(false);
                } : null,
                cancellationToken).ConfigureAwait(false);
            response = new CaptureResponse(result, null);
            CapturePage? page = null;
            // An empty/error capture may not have readable files. Preserve its
            // metadata and TX status even if preview generation fails.
            if (File.Exists(format == "hex" ? result.RawFile : result.TextFile))
            {
                try { page = await captures.ReadAsync(result.CaptureId, limit: previewBytes, format: format, cancellationToken: CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AutomationException)
                { result = result with { CaptureStatus = "write_error", Error = "Capture preview: " + ex.Message }; }
            }
            response = new CaptureResponse(result, page);
            await device.InvokeAsync("capture_result", JsonSerializer.SerializeToElement(result, AutomationJson.Options), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            try { await device.InvokeAsync("release", default, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { failure ??= ex; }
        }
        if (response is not null)
            return failure is null ? response : response with
            {
                ControlError = new(failure is AutomationException automation ? automation.Code : "post_capture_error",
                    "GUI result/cleanup failed after capture: " + failure.Message + " Inspect capture and sendStatus; do not automatically retry TX.")
            };
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure!).Throw();
        throw new InvalidOperationException("Capture did not produce a result.");
    }
}
