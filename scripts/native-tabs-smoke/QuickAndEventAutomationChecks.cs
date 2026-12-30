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
        foreach (var mode in new[] { "terminal", "hex" })
        {
            var hex = mode == "hex";
            await request("set_mode", new { mode }, null);
            var page = await request("list_commands", new { group = "Test", mode }, null);
            Check(page.GetProperty("totalCount").GetInt32() == 1, "Filter quick commands by " + mode);
            var id = hex ? hexId : textId;
            var capture = await request("command_run", new { id, revision = page.GetProperty("revision").GetString(),
                sessionGeneration, port = "MOCK", requestId = Guid.NewGuid().ToString("N"), durationMs = 100 }, null);
            Check(capture.GetProperty("capture").GetProperty("sendStatus").GetString() == "sent" &&
                (int)Get(a, "LastTxByteCount") == (hex ? 6 : text.Length + 1), "Correct " + mode + " wire length");
            var name = hex ? "Hex TX" : "Text TX";
            var stats = await request("event_stats", new { name, mode, port = "MOCK", lastMinutes = 10 }, null);
            Check(stats.GetProperty("matchedTotal").GetInt64() == (hex ? 2 : 1), "Event matches for " + mode);
        }
        await request("set_mode", new { mode = "terminal" }, null);
        await InvokeAsync(a, "DisconnectAsync", CancellationToken.None);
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
