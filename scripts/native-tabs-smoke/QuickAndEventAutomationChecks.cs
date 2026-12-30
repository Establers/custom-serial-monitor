using System.Collections;
using System.Text.Json;

public static partial class StartupHook
{
    private static async Task CheckQuickAndEventAutomationAsync(object a, object b,
        Func<string, object, string?, Task<JsonElement>> request)
    {
        static IList Commands(object vm) => (IList)Get(Get(vm, "Commands"), "SavedCommands");
        var count = Commands(a).Count;
        const string text = "  CHECK COMMAND  ";
        object[] changes = [
            new { op = "add", name = "Check", command = text, txMode = "text", lineEnding = "lf", group = "Test" },
            new { op = "add", name = "Frame", command = "00 AA 55 AA 55 FF", txMode = "hex", group = "Test", shortcut = "Ctrl+1" }
        ];
        var preview = await request("command_apply", new { changes, dryRun = true }, null);
        Check(!preview.GetProperty("persisted").GetBoolean() && Commands(a).Count == count, "Quick preview stays private");
        var revision = preview.GetProperty("revision").GetString();
        await request("command_apply", new { changes = new object[] { changes[0],
            new { op = "add", name = "Bad", txMode = "hex", command = "XYZ" } } }, "invalid_argument");
        Check(Commands(b).Count == count, "No partial quick command import");
        var saved = await request("command_apply", new { changes, revision }, null);
        var textId = saved.GetProperty("results")[0].GetProperty("id").GetGuid();
        var hexId = saved.GetProperty("results")[1].GetProperty("id").GetGuid();
        Check(Commands(b).Count == count + 2 && (string)Get(Commands(b)[count + 1]!, "ButtonLabel") == "HEX · Frame",
            "Peer sees the fixed HEX command");
        await request("command_apply", new { changes, revision }, "command_conflict");
        await request("command_apply", new { changes = new[] { new { op = "update", id = textId, rename = "Terminal check" } } }, null);
        await InvokeAsync(a, "LoadProfileAsync");
        Check((string)Get(Commands(a)[count]!, "CommandText") == text && (string)Get(Commands(b)[count]!, "Name") == "Terminal check" &&
            (Guid)Get(Commands(b)[count]!, "LibraryId") == textId, "Quick rename, ID and whitespace survive reload");

        await request("rule_apply", new { changes = new[] {
            new { op = "add", mode = "terminal", name = "Text TX", keyword = "CHECK COMMAND", direction = "tx", @event = true },
            new { op = "add", mode = "hex", name = "Hex TX", keyword = "AA 55", direction = "tx", @event = true }
        } }, null);
        await ConnectMock(a);
        await Until(() => !(bool)Get(a, "IsBusy"), "MOCK connection idle");
        var status = await request("status", new { }, null);
        Check(status.GetProperty("port").GetString() == "MOCK", "Quick command test has no physical target");
        var sessionGeneration = status.GetProperty("sessionGeneration").GetInt64();
        var instanceId = status.GetProperty("instanceId").GetString();
        var selected = new { instanceId, port = "MOCK", sessionGeneration };
        await request("get_control_lines", selected, null);
        await request("configure", new { instanceId, port = "MOCK", sessionGeneration, byteTimeoutMs = 55 }, null);
        await request("rule_apply", new { instanceId, port = "MOCK", sessionGeneration, dryRun = true,
            changes = new[] { new { op = "update", name = "Text TX", highlight = true } } }, null);
        await request("command_apply", new { instanceId, port = "MOCK", sessionGeneration, dryRun = true,
            changes = new[] { new { op = "update", id = textId, rename = "Preview" } } }, null);
        await request("sequence_save", new { instanceId, port = "MOCK", sessionGeneration,
            sequence = new { name = "SSH check", repeatCount = 1, steps = new[] { new { command = "check", txMode = "text", lineEnding = "none" } } } }, null);
        await request("sequence_delete", new { instanceId, port = "MOCK", sessionGeneration, name = "SSH check" }, null);
        Check((await request("status", selected, null)).GetProperty("byteTimeoutMs").GetInt32() == 55,
            "Scoped control and sequence editing use the intended connection");
        foreach (var mode in new[] { "terminal", "hex" })
        {
            var hex = mode == "hex";
            await request("set_mode", new { instanceId, port = "MOCK", sessionGeneration, mode }, null);
            var page = await request("list_commands", new { instanceId, port = "MOCK", sessionGeneration, group = "Test", mode }, null);
            Check(page.GetProperty("totalCount").GetInt32() == 1, "Filter quick commands by " + mode);
            var id = hex ? hexId : textId;
            var capture = await request("command_run", new { id, revision = page.GetProperty("revision").GetString(),
                sessionGeneration, port = "MOCK", requestId = Guid.NewGuid().ToString("N"), durationMs = 100 }, null);
            Check(capture.GetProperty("capture").GetProperty("sendStatus").GetString() == "sent" &&
                (int)Get(a, "LastTxByteCount") == (hex ? 6 : text.Length + 1), "Correct " + mode + " wire length");
            var name = hex ? "Hex TX" : "Text TX";
            var stats = await request("event_stats", new { instanceId, sessionGeneration, name, mode, port = "MOCK", lastMinutes = 10 }, null);
            Check(stats.GetProperty("matchedTotal").GetInt64() == (hex ? 2 : 1), "Event matches for " + mode);
        }
        await request("set_mode", new { mode = "terminal" }, null);
        const string template = "set fan {RPM}";
        var type = a.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.TxCommand")!;
        var variable = Activator.CreateInstance(type, "Fan input", template)!;
        Set(variable, "UseVariables", true);
        Check((bool)Call(a, "AddSavedCommand", variable)!, "GUI created a variable command");
        var inputId = (Guid)Get(Commands(a)[Commands(a).Count - 1]!, "LibraryId");
        var prompt = await request("list_commands", new { instanceId, port = "MOCK", sessionGeneration, id = inputId }, null);
        var entry = prompt.GetProperty("commands").EnumerateArray().Single();
        Check(entry.GetProperty("requiresInput").GetBoolean() && entry.GetProperty("command").GetString() == "" &&
            entry.GetProperty("template").GetString() == template, "Template is separate from replayable text on the GUI pipe");
        var requestId = Guid.NewGuid().ToString("N");
        var sentBefore = Convert.ToInt64(Get(a, "SentCommandCount"));
        await request("command_run", new { instanceId, port = "MOCK", sessionGeneration, requestId, id = inputId,
            revision = prompt.GetProperty("revision").GetString(), durationMs = 10 }, "command_requires_input");
        var records = await request("list_captures", new { requestId }, null);
        Check(records.GetProperty("totalCount").GetInt32() == 0 && Convert.ToInt64(Get(a, "SentCommandCount")) == sentBefore,
            "Interactive command refused before capture and TX");
        var rename = await request("command_apply", new { changes = new[] {
            new { op = "update", id = inputId, rename = "Speed input" } } }, null);
        Check(rename.GetProperty("results")[0].GetProperty("requiresInput").GetBoolean() &&
            (bool)Get(Commands(b).Cast<object>().Single(c => (Guid)Get(c, "LibraryId") == inputId), "UseVariables"),
            "Shared rename keeps GUI input required");
        await request("command_apply", new { changes = new[] { new { op = "delete", id = inputId } } }, null);
        await request("disconnect", selected, null);
        var offline = await request("status", new { }, null);
        Check(!offline.GetProperty("connected").GetBoolean(), "Explicit disconnect releases the mock connection");
        var fresh = await request("connect", new { instanceId, port = "MOCK", baudRate = 115200,
            sessionGeneration = offline.GetProperty("sessionGeneration").GetInt64() }, null);
        await request("event_stats", selected, "session_mismatch");
        var newSession = new { instanceId, port = "MOCK", sessionGeneration = fresh.GetProperty("sessionGeneration").GetInt64() };
        var scoped = await request("event_stats", newSession, null);
        Check(!scoped.GetProperty("rows").EnumerateArray().Any(row => row.GetProperty("name").GetString() == "Hex TX"),
            "Reopening the same port does not expose earlier session statistics");
        await request("disconnect", newSession, null);
        var historical = await request("event_stats", new { mode = "hex", name = "Hex TX" }, null);
        Check(historical.GetProperty("matchedTotal").GetInt64() == 2, "HEX statistics remain readable after disconnect");
        await request("rule_apply", new { changes = new[] {
            new { op = "delete", name = "Text TX" }, new { op = "delete", name = "Hex TX" }
        } }, null);
        await request("command_apply", new { changes = new[] {
            new { op = "delete", id = textId }, new { op = "delete", id = hexId }
        } }, null);
        Check(Commands(a).Count == count && Commands(b).Count == count, "Both quick commands removed across tabs");
    }
}
