using System.Collections;
using System.Text.Json;

public static partial class StartupHook
{
    // The GUI test host advertises only in temporary storage. Address its
    // actual pipe by instance, without discovering any of the user's tabs.
    private static async Task CheckRuleAutomationAsync(object a, object b, string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var instance = Get(Field(a, "_automationHost"), "Instance");
        var client = instance.GetType().Assembly.GetType("SerialMonitor.Core.Automation.AutomationPipeClient")!;
        async Task<JsonElement> Request(string op, object args, string? error = null)
        {
            var request = (Task)client.GetMethod("CallAsync")!.Invoke(null, [instance, op, args, deadline.Token])!;
            await request;
            var response = Get(request, "Result");
            if (!(bool)Get(response, "Success"))
            {
                var failure = Get(response, "Error");
                if (error == (string)Get(failure, "Code")) return default;
                throw new InvalidOperationException(op + " failed: " + failure);
            }
            if (error is not null) throw new InvalidOperationException("Expected " + error);
            return (JsonElement)Get(response, "Data");
        }

        static object Rule(object vm, string name) =>
            ((IList)Get(vm, "LogRules")).Cast<object>().Single(r => (string)Get(r, "Name") == name);
        var mode = Get(a, "SelectedRxDisplayMode");
        var original = File.ReadAllBytes(path);
        var initial = await Request("rule_list", new { });
        var revision = initial.GetProperty("revision").GetString();
        object[] changes = [
            new { op = "add", mode = "terminal", name = "Temp", keyword = "temp=[0-9]+", regex = true, @event = true },
            new { op = "add", mode = "hex", name = "Header", keyword = "A5 5A", enabled = false }
        ];
        var preview = await Request("rule_apply", new { changes, dryRun = true, revision });
        Check(preview.GetProperty("added").GetInt32() == 2 && !preview.GetProperty("persisted").GetBoolean() &&
            File.ReadAllBytes(path).SequenceEqual(original), "Preview leaves the profile unchanged");
        await Request("rule_apply", new { changes = new object[] { changes[0], new { op = "add", mode = "hex", keyword = "GG" } } }, "invalid_argument");
        Check(File.ReadAllBytes(path).SequenceEqual(original) && !(bool)Get(a, "IsAutomationBusy") &&
            ((IList)Get(a, "LogRules")).Count == initial.GetProperty("totalCount").GetInt32(), "Invalid batch has no partial effects");
        Set(b, "AutoTriggersArmed", true);
        var saved = await Request("rule_apply", new { changes, revision });
        var id = saved.GetProperty("results")[0].GetProperty("id").GetGuid();
        var matches = await Request("rule_list", new { mode = "terminal", sample = "Temp=42", id });
        Check(matches.GetProperty("totalCount").GetInt32() == 1, "Test one Terminal line through the GUI pipe");
        Check((Guid)Get(Rule(b, "Temp"), "TabRuleId") == id && !(bool)Get(Rule(b, "Header"), "Enabled") &&
            !(bool)Get(b, "AutoTriggersArmed"), "New definitions and disabled defaults propagate and disarm peers");
        await Request("rule_apply", new { changes, revision }, "rule_conflict");
        Set(b, "AutoTriggersArmed", true);
        await Request("rule_apply", new { changes = new[] { new { op = "update", id, enabled = false, filter = true } } });
        Check(!(bool)Get(Rule(a, "Temp"), "Enabled") && (bool)Get(Rule(b, "Temp"), "Enabled") &&
            (bool)Get(b, "AutoTriggersArmed"), "A tab-only change leaves its peer untouched");
        await Request("rule_apply", new { changes = new object[] {
            new { op = "update", id, rename = "Temp2", foreground = "Cyan" },
            new { op = "delete", name = "Header" }
        } });
        Check((string)Get(Rule(b, "Temp2"), "ForegroundColor") == "Cyan" && (bool)Get(Rule(b, "Temp2"), "Enabled") &&
            !(bool)Get(Rule(a, "Temp2"), "Enabled") && ((IList)Get(b, "LogRules")).Count == initial.GetProperty("totalCount").GetInt32() + 1,
            "Rename and deletion preserve the port-specific switches");
        await InvokeAsync(a, "LoadProfileAsync");
        Check(!(bool)Get(Rule(a, "Temp2"), "Enabled") && (bool)Get(Rule(b, "Temp2"), "Enabled") &&
            (Guid)Get(Rule(b, "Temp2"), "TabRuleId") == id, "Tab switches and IDs survive profile reload");
        await Request("rule_apply", new { changes = new[] { new { op = "delete", id } } });
        Check(Get(a, "SelectedRxDisplayMode").Equals(mode) && !(bool)Get(a, "IsConnected") &&
            ((IList)Get(a, "LogRules")).Count == initial.GetProperty("totalCount").GetInt32(), "No connection or mode change required");
        await CheckQuickAndEventAutomationAsync(a, b, Request);
    }
}
