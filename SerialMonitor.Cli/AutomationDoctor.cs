using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

internal static class AutomationDoctor
{
    public static async Task<AutomationResponse> InspectAsync(IReadOnlyList<AutomationInstance> instances,
        string? selected, bool readOnly, CancellationToken token, SharedSerialSession? share = null)
    {
        var warnings = new List<string>();
        var cliPath = Environment.ProcessPath;
        if (string.Equals(Path.GetFileNameWithoutExtension(cliPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            cliPath = typeof(AutomationDoctor).Assembly.Location;
        var pluginVersion = Environment.GetEnvironmentVariable("SERIAL_MONITOR_PLUGIN_VERSION");
        var skillVersion = Environment.GetEnvironmentVariable("SERIAL_MONITOR_SKILL_VERSION");
        var resolution = Environment.GetEnvironmentVariable("SERIAL_MONITOR_RESOLUTION") ?? "direct";
        if (pluginVersion != null && pluginVersion != skillVersion) warnings.Add("plugin_skill_mismatch");
        var target = selected is null ? instances.Count == 1 ? instances[0] : null
            : instances.FirstOrDefault(i => i.InstanceId == selected);
        JsonElement? gui = null;
        string[]? missing = null;
        if (target is null)
            warnings.Add(selected is not null ? "instance_not_found" : instances.Count == 0 ? "gui_not_running" : "instance_required");
        else
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var status = await AutomationPipeClient.CallAsync(target, "status", share?.StatusArguments ?? new { instanceId = target.InstanceId },
                    deadline.Token).ConfigureAwait(false);
                if (!status.Success) warnings.Add(status.Error?.Code ?? "status_failed");
                else
                {
                    gui = status.Data;
                    var state = status.Data.Deserialize<AutomationDeviceState>(AutomationJson.Options);
                    if (state?.GuiVersion is null) warnings.Add("gui_version_unknown");
                    else if (state.GuiVersion != ControlCapabilities.CliVersion) warnings.Add("gui_cli_version_mismatch");
                    if (state?.ControlApiVersion is null || !Version.TryParse(state.ControlApiVersion, out var api)
                        || api.Major != Version.Parse(AutomationContract.Version).Major) warnings.Add("gui_api_unknown_or_incompatible");
                    if (state?.SupportedFeatures is null) warnings.Add("gui_features_unknown");
                    else
                    {
                        missing = AutomationContract.Features.Where(f => share is null || share.ExposesFeature(f))
                            .Except(state.SupportedFeatures, StringComparer.Ordinal).ToArray();
                        if (missing.Length != 0) warnings.Add("gui_features_missing");
                    }
                }
            }
            catch (AutomationException ex) { warnings.Add(ex.Code); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { warnings.Add("gui_timeout"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { warnings.Add("gui_status_unavailable"); }
        }
        return AutomationResponse.Ok(new
        {
            cliPath = share is null ? cliPath : null, resolution, ControlCapabilities.CliVersion, ControlCapabilities.ControlApiVersion,
            pluginVersion, skillVersion, readOnly, shareLibrary = share?.IncludeLibrary, fullControl = share?.FullControl,
            toolCount = StdioMcpServer.ToolNames(readOnly, share).Length,
            instanceCount = instances.Count, instanceId = target?.InstanceId, gui, missingFeatures = missing,
            warnings, compatible = warnings.Count == 0,
            guidance = "Check CLI path, running GUI and per-feature support. Restart MCP after updating. No serial operation was sent."
        });
    }
}
