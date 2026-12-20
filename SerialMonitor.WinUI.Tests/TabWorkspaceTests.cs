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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SshExitPreservesSelectedSerialTabsEvenWithLegacyGlobalId(bool withPeer)
    {
        var a = _tabs[0];
        var b = _tabs[1];
        var c = _tabs[2];
        var ssh = _tabs[3];
        var source = new TabWorkspace<Tab>();
        source.Add(a);
        source.Add(b);
        if (withPeer)
        {
            source.Add(c);
            Assert.True(source.Move(c, source.Find(b)!, TabDrop.Right));
        }
        source.Select(b);
        source.Add(ssh);
        Assert.True(source.Move(ssh, source.Find(b)!, TabDrop.Bottom));
        Assert.Same(ssh, source.Active);
        var saved = source.Save(t => t == ssh ? null : t.Id);
        Assert.Equal(b.Id, saved!.FirstSelection);
        var restored = new TabWorkspace<Tab>();
        restored.Add(a);
        restored.Add(b);
        if (withPeer) restored.Add(c);
        restored.Select(a); // A used to be the global fallback even when B was selected.
        restored.Restore(saved, t => t.Id);
        Assert.Same(b, restored.Active);
        Assert.Same(b, restored.Find(a)!.Selected);
        Assert.Equal(withPeer ? 2 : 1, restored.Panes.Count());
        if (withPeer) Assert.Same(c, restored.Find(c)!.Selected);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DividerStartsAtVisibleLimitAndRoundTrips(bool stacked, bool atEnd)
    {
        Assert.True(Move(1, 0, stacked ? TabDrop.Bottom : TabDrop.Right));
        var split = Assert.Single(_workspace.Dividers);
        var size = new PaneBounds(0, 0, 1200, 800);
        double Position() => stacked ? split.Handle.Y + split.Handle.Height / 2 : split.Handle.X + split.Handle.Width / 2;
        var limit = stacked ? 184 : 286;
        var sign = atEnd ? -1 : 1;
        var edge = atEnd ? (stacked ? size.Height : size.Width) - limit : limit;
        split.Resize(atEnd ? .95 : .05); // previously persisted or clamped by a narrower window
        _workspace.Arrange(size);
        Assert.Equal(edge, Position());
        _workspace.Remember();
        split.Resize(split.VisibleFraction + sign * 100 / split.Available);
        _workspace.Arrange(size);
        Assert.Equal(edge + sign * 100, Position());
        _workspace.Undo();
        split = Assert.Single(_workspace.Dividers);
        _workspace.Arrange(size);
        Assert.Equal(edge, Position());
        split.Resize(atEnd ? 1 : 0);
        Assert.Equal(edge / split.Available, split.Fraction, 10);
        _workspace.Arrange(size);
        split.Resize(split.VisibleFraction + sign * .04);
        _workspace.Arrange(size);
        Assert.Equal(Math.Round(edge + sign * .04 * split.Available), Position());
        var saved = _workspace.Save(t => t.Id);
        var restored = new TabWorkspace<Tab>();
        foreach (var tab in _tabs) restored.Add(tab);
        restored.Restore(saved, t => t.Id);
        restored.Arrange(size);
        Assert.Equal(split.Handle, Assert.Single(restored.Dividers).Handle);
    }

    [Fact]
    public void OnlyTheVisibleTopRightGroupReservesWindowControls()
    {
        Four();
        var bounds = new PaneBounds(0, 0, 800, 600);
        _workspace.TopRightInset = 170;
        _workspace.Arrange(bounds);
        var corner = _workspace.Find(_tabs[2])!;
        Assert.Same(corner, Assert.Single(_workspace.Panes, p => p.HeaderInset > 0));
        Assert.Equal(286 + 170, corner.Bounds.Width);
        Assert.Equal(0, corner.Bounds.Y);
        Assert.Equal(bounds.Width, corner.Bounds.X + corner.Bounds.Width);

        _workspace.Select(_tabs[1]);
        _workspace.ToggleZoom();
        _workspace.Arrange(bounds);
        Assert.Equal(170, _workspace.Find(_tabs[1])!.HeaderInset);
        _workspace.ToggleZoom();
        _workspace.Arrange(bounds);
        Assert.Same(corner, Assert.Single(_workspace.Panes, p => p.HeaderInset > 0));

        _workspace.Arrange(bounds with { Width = 1200 });
        Assert.Equal(600, corner.Bounds.Width);
        _workspace.TopRightInset = 0;
        _workspace.Arrange(bounds);
        Assert.Equal(400, corner.Bounds.Width);
    }

    [Theory]
    [InlineData(171, 1.25)]
    [InlineData(242, 1.75)]
    [InlineData(138, 1.9f)]
    [InlineData(138, 2.1f)]
    [InlineData(311, 2.25)]
    public void FractionalInsetAtNestedMinimumKeepsPreviewAndSplitInSync(int pixels, double scale)
    {
        _workspace.TopRightInset = 32 + pixels / scale;
        var area = new PaneBounds(0, 0, Math.Round(1152 * scale) / scale, 560);
        Assert.True(Move(1, 0, TabDrop.Right));
        _workspace.Arrange(area);
        var preview = _workspace.PreviewMove(_tabs[2], _workspace.Find(_tabs[1])!, TabDrop.Right, area);
        Assert.True(Move(2, 1, TabDrop.Right));
        _workspace.Arrange(area);
        var right = _workspace.Find(_tabs[2])!.Bounds;
        Assert.Equal(right, preview);
        Assert.Equal(area.Width, right.X + right.Width, 8);
        Assert.Equal(286, _workspace.Find(_tabs[1])!.Bounds.Width, 8);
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
        foreach (var split in _workspace.Dividers)
        {
            var first = split.First.Bounds;
            var second = split.Second.Bounds;
            if (split.Stacked) Assert.Equal(first.Y + first.Height, second.Y);
            else Assert.Equal(first.X + first.Width, second.X);
        }
        foreach (var p in _workspace.Panes)
        {
            var b = p.Bounds;
            Assert.True(b.Width > 0 && b.Height > 0);
            Assert.InRange(b.X + b.Width, 0, width);
            Assert.InRange(b.Y + b.Height, 0, height);
            Assert.Equal(TabDrop.Center, b.Target(b.X + b.Width / 2, b.Y + b.Height / 2));
            Assert.Equal(TabDrop.Right, b.Target(b.X + b.Width - 1, b.Y + b.Height / 2));
            Assert.Equal(TabDrop.Bottom, b.Target(b.X + b.Width / 2, b.Y + b.Height - 1));
        }
    }

    [Theory]
    [InlineData("Left")]
    [InlineData("Right")]
    [InlineData("Top")]
    [InlineData("Bottom")]
    [InlineData("Center")]
    public void PreviewMatchesCommittedLayoutWhenSourceDisappears(string direction)
    {
        var side = Enum.Parse<TabDrop>(direction);
        Four();
        _workspace.TopRightInset = 170;
        var bounds = new PaneBounds(0, 0, 903.2, 579.2);
        _workspace.Arrange(bounds);
        var source = _workspace.Find(_tabs[1])!;
        var target = _workspace.Find(_tabs[2])!;
        var original = target.Bounds;
        var active = _workspace.Active;
        var preview = _workspace.PreviewMove(_tabs[1], target, side, bounds);
        Assert.Same(active, _workspace.Active);
        Assert.Same(source, _workspace.Find(_tabs[1]));
        Assert.Equal(original, target.Bounds);
        Assert.True(Move(1, 2, side));
        _workspace.Arrange(bounds);
        Assert.Equal(_workspace.Find(_tabs[1])!.Bounds, preview);
        Assert.DoesNotContain(source, _workspace.Panes);
        Assert.Same(_tabs[1], _workspace.Active);
    }

    [Fact]
    public void ClosingActivePaneSelectsTheTabInTheExpandingSibling()
    {
        Four();
        _workspace.Select(_tabs[3]);
        _workspace.Select(_tabs[4]);
        _workspace.Remove(_tabs[4]);
        Assert.Same(_tabs[3], _workspace.Active);
        Assert.Equal(3, _workspace.Panes.Count());
    }

    [Fact]
    public void InvalidAndSameGroupCenterDropsHaveNoPreviewOrHistory()
    {
        var bounds = new PaneBounds(0, 0, 900, 600);
        Assert.Null(_workspace.PreviewMove(_tabs[0], _workspace.Find(_tabs[0])!, TabDrop.Center, bounds));
        Assert.NotNull(_workspace.PreviewMove(_tabs[0], _workspace.Find(_tabs[0])!, TabDrop.Bottom, bounds));
        Assert.False(_workspace.CanUndo);
        Four();
        Assert.Null(_workspace.PreviewMove(_tabs[0], _workspace.Find(_tabs[2])!, TabDrop.Top, bounds));
    }
}
