using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.Infrastructure.AppShortcutAction;

namespace SerialMonitor.WinUI.ViewModels;

internal enum HelpTab { Events, Protocol, Search, Sequences, Rules, Bridge, Log, Settings, Plugin }

internal sealed record HelpTopic(string Title, string Body, HelpTab? Tab = null, InspectorSection? Section = null)
{
    public string Link => Tab is null ? "" : $"{Tab} →";
    public string PlainText => Tab is null ? $"{Title}  {Body}" : $"{Title}  {Link} {Body}".TrimStart();
}

internal sealed record HelpSection(string Title, HelpTopic[] Topics)
{
    public HelpTopic[] Find(string[] words)
    {
        if (words.Length == 0) return Topics;

        return Topics.Where(topic =>
        {
            var text = $"{Title} {topic.PlainText}".Replace(" ", "");
            return words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
    }
}

internal sealed class HelpCatalog
{
    public HelpSection Start { get; }
    public HelpSection Features { get; }
    public HelpSection Tasks { get; }
    public HelpSection Shortcuts { get; }
    public HelpSection Questions { get; }

    public HelpCatalog(Func<string, string> resource)
    {
        string Text(string id) => resource("Help" + id);
        HelpTopic Topic(string id, HelpTab? target = null, InspectorSection? section = null) =>
            new(Text(id + "Title"), Text(id + "Body"), target, section);
        HelpTopic Feature(HelpTab tab) => new("", Text("Feature" + tab), tab);
        HelpTopic Key(AppShortcutAction action, params AppShortcutAction[] others) =>
            new(string.Join(" / ", others.Prepend(action).SelectMany(AppShortcuts.Catalog.Gestures)),
                Text("Key" + action));

        Start = new(Text("QuickStartTitle"), Enumerable.Range(1, 5)
            .Select(i => new HelpTopic($"{i}.", Text("Start" + i))).ToArray());
        Features = new(Text("FeaturesTitle"),
        [
            new("Terminal / HEX", Text("FeatureTerminal")),
            Feature(HelpTab.Events), Feature(HelpTab.Protocol), Feature(HelpTab.Search),
            Feature(HelpTab.Sequences), Feature(HelpTab.Rules), Feature(HelpTab.Bridge),
            Feature(HelpTab.Log), Feature(HelpTab.Settings), Feature(HelpTab.Plugin)
        ]);
        Tasks = new(Text("TasksTitle"),
        [
            Topic("SendHex"), Topic("QuickCommand"), Topic("Console"),
            Topic("Highlight", HelpTab.Rules), Topic("Count", HelpTab.Rules),
            Topic("Notify", HelpTab.Rules), Topic("Trigger", HelpTab.Rules), Topic("Filter", HelpTab.Rules),
            Topic("SendSteps", HelpTab.Sequences), Topic("Repeat", HelpTab.Sequences),
            Topic("Wait", HelpTab.Sequences), Topic("Read", HelpTab.Protocol),
            Topic("ReadGroups", HelpTab.Protocol), Topic("Compare", HelpTab.Protocol),
            Topic("SaveLog", HelpTab.Log, InspectorSection.LogCapture),
            Topic("Export", HelpTab.Log, InspectorSection.LogCapture), Topic("Ai", HelpTab.Plugin)
        ]);
        Shortcuts = new(Text("ShortcutsTitle"),
        [
            Key(SearchFocus), Key(SshFind), Key(SshCommandPalette), Key(SftpCut), Key(SftpDelete), Key(SftpSave),
            Key(SftpWordWrap), Key(SftpCommandPalette),
            Key(SftpRename), Key(SftpRefresh), Key(SftpParent), Key(SftpBack),
            Key(DocumentUndo, DocumentRedo), Key(DocumentSelectAll),
            Key(DocumentStart, DocumentEnd), Key(DocumentSelectStart, DocumentSelectEnd),
            Key(SearchSubmitNext, SearchSubmitPrevious), Key(SearchNext),
            Key(SearchPrevious), Key(SearchCase), Key(SearchWord), Key(SearchRegex),
            Key(SearchCancel), Key(ListActivate), Key(GoTo), Key(FocusNext, EditorConfirm),
            Key(Marker), Key(AutoScroll), Key(Copy), Key(Paste),
            new("Shift+PageUp / Shift+PageDown", Text("KeyPage")),
            Key(CommandSubmit), Key(HistoryPrevious, HistoryNext), Key(ConsoleEnter, ConsoleBackspace),
            Key(NextTab), Key(PreviousTab), Key(NewSerialTab), Key(ReopenSerialTab), Key(TextNavigation),
            Key(EditorConfirm, EditorCancel),
            new(string.Join(" / ", AppShortcuts.Catalog.Gestures(EditorConfirm)), Text("KeyApply")),
            new(Text("KeyCustomTitle"), Text("KeyCustomBody"))
        ]);
        Questions = new(Text("QuestionsTitle"),
        [
            Topic("MissingPort"), Topic("Connect"), Topic("NoRx"),
            Topic("Encoding", HelpTab.Settings, InspectorSection.Connection),
            Topic("NoReply"), Topic("Endings", HelpTab.Settings, InspectorSection.Connection),
            Topic("SplitHex", HelpTab.Settings, InspectorSection.Connection),
            Topic("Pause", HelpTab.Log, InspectorSection.LogCapture), Topic("Clear"), Topic("SwitchMode"),
            Topic("Statistics", HelpTab.Events), Topic("Reconnect", HelpTab.Settings, InspectorSection.Connection),
            Topic("ResumeSequence", HelpTab.Sequences), Topic("OldLogs", HelpTab.Search),
            Topic("LogPath", HelpTab.Log, InspectorSection.LogDestination), Topic("CannotRun", HelpTab.Sequences),
            Topic("Reset", HelpTab.Settings, InspectorSection.Profile),
            Topic("Restore", HelpTab.Settings, InspectorSection.Profile), Topic("Backup")
        ]);
    }

    public string ToPlainText() => string.Join(Environment.NewLine + Environment.NewLine,
        new[] { Start, Features, Tasks, Shortcuts, Questions }.Select(section =>
            section.Title + Environment.NewLine + string.Join(Environment.NewLine, section.Topics.Select(t => t.PlainText))));
}
