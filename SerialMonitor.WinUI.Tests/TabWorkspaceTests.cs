using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Tests;

public sealed class TabWorkspaceTests
{
    private sealed class Tab
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private readonly TabWorkspace<Tab> _workspace = new();
    private readonly Tab[] _tabs = Enumerable.Range(0, 6).Select(_ => new Tab()).ToArray();

    public TabWorkspaceTests()
    {
        foreach (var tab in _tabs) _workspace.Add(tab);
        _workspace.Select(_tabs[0]);
    }

    private bool Move(int tab, int target, TabDrop side, int index = -1) =>
        _workspace.Move(_tabs[tab], _workspace.Find(_tabs[target])!, side, index);

    private void Four()
    {
        Assert.True(Move(2, 0, TabDrop.Right));
        Assert.True(Move(3, 2, TabDrop.Center));
        Assert.True(Move(4, 2, TabDrop.Bottom));
        Assert.True(Move(1, 0, TabDrop.Bottom));
    }

    [Fact]
    public void FourGroupsStillAllowReorderingAndRelocationButNotAFifth()
    {
        Four();
        Assert.False(Move(5, 0, TabDrop.Left));
        Assert.True(Move(5, 0, TabDrop.Center, 0));
        Assert.Equal(new[] { _tabs[5], _tabs[0] }, _workspace.Find(_tabs[0])!.Tabs);
        Assert.True(Move(1, 2, TabDrop.Top));
        Assert.Equal(4, _workspace.Panes.Count());
        Assert.Same(_tabs[1], _workspace.Active);
        Assert.Equal(_tabs.Length, _workspace.Panes.SelectMany(p => p.Tabs).Distinct().Count());
        Assert.True(Move(1, 2, TabDrop.Center));
        Assert.Equal(3, _workspace.Panes.Count());
        Assert.Same(_tabs[1], _workspace.Find(_tabs[2])!.Selected);
        Assert.Same(_tabs[5], _workspace.Find(_tabs[0])!.Selected);
    }

    [Fact]
    public void ZoomCloseAndUndoDoNotRetainClosedTabs()
    {
        Four();
        _workspace.ToggleZoom();
        Assert.True(_workspace.Zoomed);
        Assert.Empty(_workspace.Dividers);
        _workspace.ToggleZoom();
        _workspace.Merge();
        Assert.Single(_workspace.Panes);
        _workspace.Undo();
        Assert.Equal(4, _workspace.Panes.Count());
        _workspace.Remove(_tabs[1]);
        Assert.Equal(3, _workspace.Panes.Count());
        Assert.False(_workspace.CanUndo);
        Assert.Null(_workspace.Find(_tabs[1]));
        Assert.NotNull(_workspace.Active);
        Assert.False(Move(4, 4, TabDrop.Bottom));
        _workspace.Remove(_tabs[5]);
        Assert.Same(_tabs[0], _workspace.Find(_tabs[0])!.Selected);
    }

    [Fact]
    public void ProfileRestoresRatiosAndLocalSelectionsAndPrunesSshOnlyGroups()
    {
        Four();
        _workspace.Select(_tabs[3]);
        _workspace.Select(_tabs[0]);
        _workspace.Dividers.First().Resize(.64);
        var settings = _workspace.Save(t => t == _tabs[4] ? null : t.Id);
        var copy = new TabWorkspace<Tab>();
        foreach (var tab in _tabs.Where(t => t != _tabs[4])) copy.Add(tab);
        copy.Select(_tabs[0]);
        copy.Restore(settings, t => t.Id);
        Assert.Equal(3, copy.Panes.Count());
        Assert.Equal(.64, copy.Dividers.First().Fraction);
        Assert.Same(_tabs[3], copy.Find(_tabs[2])!.Selected);
        Assert.Same(_tabs[0], copy.Active);
        Assert.Equal(5, copy.Panes.SelectMany(p => p.Tabs).Count());
    }

    [Fact]
    public void InvalidLayoutCannotLoseOrDuplicateTabs()
    {
        var invalid = new TabLayoutSettings
        {
            First = new() { TabIds = [_tabs[0].Id] },
            Second = new() { TabIds = _tabs.Select(t => t.Id).ToList() }
        };
        _workspace.Restore(invalid, t => t.Id);
        Assert.Equal(_tabs, Assert.Single(_workspace.Panes).Tabs);
    }

    [Theory]
    [InlineData(1280, 800)]
    [InlineData(450, 280)]
    public void ResizingKeepsEveryPaneInBounds(int width, int height)
    {
        Four();
        foreach (var split in _workspace.Dividers) split.Resize(1.4);
        _workspace.Arrange(new(0, 0, width, height));
        foreach (var p in _workspace.Panes)
        {
            var b = p.Bounds;
            Assert.True(b.Width > 0 && b.Height > 0);
            Assert.InRange(b.X + b.Width, 0, width);
            Assert.InRange(b.Y + b.Height, 0, height);
            Assert.Equal(TabDrop.Center, b.Target(b.X + b.Width / 2, b.Y + b.Height / 2));
            Assert.Equal(TabDrop.Right, b.Target(b.X + b.Width - 1, b.Y + b.Height / 2));
            Assert.Equal(TabDrop.Bottom, b.Target(b.X + b.Width / 2, b.Y + b.Height - 1));
            Assert.Equal(b.Width / 2, b.Preview(TabDrop.Left).Width);
        }
    }
}
