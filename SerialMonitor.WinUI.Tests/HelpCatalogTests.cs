using System.Xml.Linq;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class HelpCatalogTests
{
    [Fact]
    public void FormLinksSelectTheRelevantSectionIndependentlyOfLocalizedTitles()
    {
        var guide = new HelpCatalog(id => id);
        var links = guide.Tasks.Topics.Concat(guide.Questions.Topics)
            .Where(topic => topic.Tab is HelpTab.Settings or HelpTab.Log)
            .ToDictionary(topic => topic.Title);
        InspectorSection? Target(string key) => links["Help" + key + "Title"].Section;
        foreach (var key in new[] { "Encoding", "Endings", "SplitHex", "Reconnect" })
            Assert.Equal(InspectorSection.Connection, Target(key));
        foreach (var key in new[] { "Restore", "Reset" })
            Assert.Equal(InspectorSection.Profile, Target(key));
        foreach (var key in new[] { "SaveLog", "Export", "Pause" })
            Assert.Equal(InspectorSection.LogCapture, Target(key));
        Assert.Equal(InspectorSection.LogDestination, Target("LogPath"));
        Assert.All(guide.Features.Topics, topic => Assert.Null(topic.Section));
    }

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void EveryTopicIsTranslatedSearchableAndIncludedInCopy(string locale)
    {
        var resources = Resources(locale);
        var guide = new HelpCatalog(id => resources[id]);
        var copy = guide.ToPlainText();
        foreach (var group in new[] { guide.Start, guide.Features, guide.Tasks, guide.Shortcuts, guide.Questions })
        {
            Assert.False(string.IsNullOrWhiteSpace(group.Title));
            Assert.Contains(group.Title, copy);
            Assert.NotEmpty(group.Topics);
            Assert.Same(group.Topics, group.Find([]));
            Assert.Equal(group.Topics, group.Find(group.Title.Split(' ')));
            Assert.Empty(group.Find(["missing-topic-456"]));
            foreach (var topic in group.Topics)
            {
                Assert.False(string.IsNullOrWhiteSpace(topic.Body));
                Assert.Contains(topic.Body, copy);
            }
        }

        var count = Assert.Single(guide.Tasks.Find(["error", "RULES"]));
        Assert.Equal(HelpTab.Rules, count.Tab);
        Assert.Empty(guide.Tasks.Find(["ERROR", "Modbus"]));
        Assert.Contains(guide.Tasks.Find(["41", "42", "0d"]), t => t.Body.Contains("HEX"));
        Assert.Contains(guide.Questions.Find(["Pause"]), t => t.Tab == HelpTab.Log);
        Assert.Contains(guide.Questions.Find(["before-reset"]), t => t.Body.Contains("default.json"));
        Assert.Equal(Enum.GetValues<HelpTab>(), guide.Features.Topics.Where(t => t.Tab.HasValue).Select(t => t.Tab!.Value));
    }

    [Fact]
    public void BothLocalesIncludeTheSameHelpResourcesAndMatchKoreanWithoutSpaces()
    {
        var ko = Resources("ko-KR");
        Assert.Equal(ko.Keys.Order(), Resources("en-US").Keys.Order());
        var guide = new HelpCatalog(id => ko[id]);
        Assert.Contains(guide.Tasks.Find(["로그저장"]), t => t.Tab == HelpTab.Log);
        Assert.Contains(guide.Tasks.Find(["시퀀스", "수신"]), t => t.Tab == HelpTab.Rules);
    }

    [Fact]
    public void ShortcutTableListsAuthoredGesturesWithoutBrowserOrWindowReservations()
    {
        var guide = new HelpCatalog(id => id);
        var gestures = guide.Shortcuts.Topics.SelectMany(t => t.Title.Split(" / ")).ToHashSet();
        foreach (var action in Enum.GetValues<AppShortcutAction>())
        {
            // These families reserve control keys. They aren't app commands.
            if (action is AppShortcutAction.BrowserControls or AppShortcutAction.WindowControls
                or AppShortcutAction.TextEditing or AppShortcutAction.FocusNavigation) continue;

            Assert.All(AppShortcuts.Catalog.Gestures(action), gesture => Assert.Contains(gesture, gestures));
        }
        Assert.DoesNotContain("F12", gestures);
        Assert.DoesNotContain("Alt+F4", gestures);
        Assert.Equal("HelpKeyPreviousTab", Assert.Single(guide.Shortcuts.Find(["ctrl+shift+tab"])).Body);
    }

    private static Dictionary<string, string> Resources(string locale)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "SerialMonitor.WinUI", "Strings")))
            directory = directory.Parent;
        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
        return XDocument.Load(Path.Combine(root, "SerialMonitor.WinUI", "Strings", locale, "Resources.resw"))
            .Descendants("data").Where(e => ((string)e.Attribute("name")!).StartsWith("Help", StringComparison.Ordinal))
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string)e.Element("value")!);
    }
}
