using System.Text;
using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    // A prefix cannot be confused with a command payload or a grouped option.
    var inspection = args.FirstOrDefault() == "--read-only";
    if (inspection) args = args[1..];
    var command = args.FirstOrDefault() ?? "help";
    // Parse once for all verbs, including grouped sequence/Modbus/library commands.
    string? reservationId = null;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] != "--reservation-id" && !args[i].StartsWith("--reservation-id=", StringComparison.Ordinal)) continue;
        var separate = args[i] == "--reservation-id";
        var value = separate ? args.ElementAtOrDefault(i + 1) : args[i]["--reservation-id=".Length..];
        if (reservationId is not null || !Guid.TryParseExact(value, "N", out _) ||
            command is "describe" or "mcp" or "help" or "-h" or "--help")
            throw new ArgumentException("Supply one --reservation-id from reserve on a device operation.");
        reservationId = value;
        args = [.. args[..i], .. args[(i + (separate ? 2 : 1))..]];
        i--;
    }
    if (command == "rules" && (args.Length == 1 || args[1].StartsWith("--", StringComparison.Ordinal) && args[1] != "--help"))
        args = ["rules", "list", .. args.Skip(1)];
    if (command == "events" && args.ElementAtOrDefault(1) == "stats") args = ["events", .. args.Skip(2)];
    if (command == "events" && args.Length == 2 && args[1] is "help" or "--help" or "-h")
    {
        await CliOutput.WriteLineAsync(CliUsage.Text, stop.Token);
        return 0;
    }
    var grouped = command is "sequence" or "modbus" or "rule" or "rules" or "quick" or "terminal";
    var flags = grouped ? new Dictionary<string, string>() : CliOptions.Parse(command, args.Skip(1).ToArray());
    if (flags.ContainsKey("set") && command != "mode")
        throw new ArgumentException("--set is only supported by serialctl mode.");
    if (flags.ContainsKey("byte-timeout-ms") && command != "configure")
        throw new ArgumentException("--byte-timeout-ms is only supported by serialctl configure.");
    if (command == "configure")
    {
        if (!new[] { "baud", "byte-timeout-ms", "data-bits", "parity", "stop-bits", "handshake" }.Any(flags.ContainsKey))
            throw new ArgumentException("configure requires at least one serial setting. Use status to read current settings.");
        if (flags.TryGetValue("baud", out var baud) && (!int.TryParse(baud, out var baudRate) || baudRate is < 1 or > 10000000))
            throw new ArgumentException("--baud must be an integer between 1 and 10000000. The serial driver must support the requested rate.");
        if (flags.TryGetValue("byte-timeout-ms", out var timeout) &&
            (!int.TryParse(timeout, out var timeoutMs) || timeoutMs is < 1 or > 5000))
            throw new ArgumentException("--byte-timeout-ms must be an integer between 1 and 5000.");
    }
    if (command == "describe")
    {
        if (flags.Count != 0)
            throw new ArgumentException("describe takes no options except --json and does not select or control a GUI.");
        await CliOutput.WriteLineAsync(JsonSerializer.Serialize(AutomationResponse.Ok(ControlCapabilities.Describe(inspection)), AutomationJson.Options), stop.Token);
        return 0;
    }
    if (command == "mcp")
    {
        if (inspection) throw new ArgumentException("Use serialctl mcp --read-only for an inspection server.");
        try
        {
            // Console.Out's synchronized writer can block synchronously on a full
            // redirected pipe. Use cancellable asynchronous stream I/O for MCP.
            var output = new StreamWriter(StandardOutputTransport.Open(), new UTF8Encoding(false), 4096, true);
            using var input = StandardInputTransport.Open();
            var fullToolContent = flags.GetValueOrDefault("tool-content", "json") switch
            {
                "summary" => false, "json" => true,
                _ => throw new ArgumentException("--tool-content must be summary or json.")
            };
            if (flags.TryGetValue("read-only", out var mode) && mode != "true")
                throw new ArgumentException("Use --read-only without a value to restrict this MCP session.");
            var server = new StdioMcpServer(flags.GetValueOrDefault("instance"), fullToolContent, flags.ContainsKey("read-only"))
            {
                Share = SharedSerialSession.Parse(flags)
            };
            await server.RunAsync(input, output, stop.Token);
            if (server.OutputFailed)
                throw new IOException("MCP output failed or closed before all replies were delivered. Inspect GUI/capture state before retrying; TX is never replayed.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
    if (command is "help" or "--help" or "-h" ||
        (grouped && args.Length == 2 && args[1] is "help" or "--help" or "-h"))
    {
        await CliOutput.WriteLineAsync(CliUsage.Text, stop.Token);
        return 0;
    }
    var operation = command switch
    {
        "instances" => "list_instances", "commands" => "list_commands", "events" => "event_stats", "request" or "send-and-capture" => "send_and_capture",
        "reserve" => "reserve_device", "release" => "release_device", "reservation" => "reservation_status",
        "live" => "read_live", "export" => "report",
        "capture" => "capture_rx", "captures" => "list_captures", "read" => "read_capture", "cancel" => "cancel_capture",
        "mode" => flags.ContainsKey("set") ? "set_mode" : "status", _ => command
    };
    var arguments = new Dictionary<string, object?>();
    void Add(string flag, string name, bool integer = false)
    {
        if (flags.TryGetValue(flag, out var value)) arguments[name] = integer ? int.Parse(value) : value;
    }
    Add("instance", "instanceId"); Add("port", "port"); Add("baud", "baudRate", true);
    Add("ttl-seconds", "ttlSeconds", true); Add("wait-ms", "waitMs", true);
    if (flags.TryGetValue("also", out var also)) arguments["additionalPorts"] = also.Split(',', StringSplitOptions.TrimEntries);
    Add("request-id", "requestId"); Add("run", "runId");
    if (flags.TryGetValue("generation", out var generation)) arguments["sessionGeneration"] = long.Parse(generation);
    Add("byte-timeout-ms", "byteTimeoutMs", true);
    Add("data-bits", "dataBits", true); Add("parity", "parity");
    Add("stop-bits", "stopBits"); Add("handshake", "handshake");
    Add("duration-ms", "durationMs", true); Add("ending", "lineEnding");
    Add("preview-bytes", "previewBytes", true);
    Add("set", "mode");
    Add("id", "id"); Add("name", "name"); Add("group", "group"); Add("mode", "mode");
    Add("revision", "revision"); Add("last-minutes", "lastMinutes", true); Add("snapshot", "snapshotId");
    Add("capture", "captureId"); Add("offset", "offset", true); Add("limit", "limit", true); Add("format", "format");
    CliCommandInput.AddArguments(flags, arguments);
    var request = command == "sequence" ? CliSequenceInput.Parse(args.Skip(1).ToArray()) :
        command == "terminal" ? CliTerminal.Parse(args[1..]) :
        command == "quick" ? CliQuickInput.Parse(args[1..]) :
        command is "rule" or "rules" ? CliRuleInput.Parse(args[1..]) :
        command == "modbus" ? CliModbusInput.Parse(args.Skip(1).ToArray()) :
        command == "lines" ? CliControlLineInput.Parse(flags) :
        new AutomationRequest(operation, JsonSerializer.SerializeToElement(arguments, AutomationJson.Options));
    if (command == "configure")
    {
        try { _ = AutomationSerialConfiguration.Parse(request.Arguments); }
        catch (AutomationException ex) { throw new ArgumentException(ex.Message); }
    }
    if (reservationId is not null)
    {
        var withId = request.Arguments.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        withId.Add("reservationId", reservationId);
        request = request with { Arguments = JsonSerializer.SerializeToElement(withId, AutomationJson.Options) };
    }
    stop.CancelAfter(TimeSpan.FromSeconds(90));
    var response = await AutomationToolRouter.CallAsync(request.Operation, request.Arguments, null, stop.Token, inspection);
    if (response.Success && command == "export" && flags.TryGetValue("out", out var outputPath))
        response = await CliReportWriter.SaveAsync(response.Data, outputPath, stop.Token);
    await CliOutput.WriteLineAsync(JsonSerializer.Serialize(response, AutomationJson.Options), stop.Token);
    return !response.Success || (command != "export" && response.Data.ValueKind == JsonValueKind.Object && response.Data.TryGetProperty("capture", out var capture) &&
        capture.GetProperty("captureStatus").GetString() != "completed") ? 1 : 0;
}
catch (CliOutputException ex)
{
    CliOutput.ReportFailure(ex);
    return 1;
}
catch (Exception ex)
{
    try { await CliOutput.WriteLineAsync(JsonSerializer.Serialize(AutomationResponse.Fail(ex is AutomationException a ? a.Code : "cli_error", ex.Message), AutomationJson.Options), stop.Token); }
    catch (CliOutputException outputError) { CliOutput.ReportFailure(outputError); }
    return 1;
}
