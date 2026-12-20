using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

internal enum TabDrop { Center, Left, Right, Top, Bottom }

internal readonly record struct PaneBounds(double X, double Y, double Width, double Height)
{
    public bool Contains(double x, double y) => x >= X && y >= Y && x < X + Width && y < Y + Height;

    public TabDrop Target(double x, double y)
    {
        var u = (x - X) / Math.Max(1, Width);
        var v = (y - Y) / Math.Max(1, Height);
        var edge = Math.Min(Math.Min(u, 1 - u), Math.Min(v, 1 - v));
        return edge >= .25 ? TabDrop.Center : edge == u ? TabDrop.Left : edge == 1 - u ? TabDrop.Right :
            edge == v ? TabDrop.Top : TabDrop.Bottom;
    }
}

// Layout never owns or restarts a transport. Every tab occurs in exactly one leaf.
internal sealed class TabWorkspace<T> where T : class
{
    internal const int Limit = 4;
    internal const double MinimumPaneHeight = 184;
    // The drag target straddles the shared edge and consumes no layout space.
    internal const double Divider = 6;

    internal abstract class Node
    {
        public PaneBounds Bounds { get; protected set; }
        internal abstract IEnumerable<Pane> Leaves { get; }
        internal abstract Node Copy();
        internal abstract (double Width, double Height) Minimum { get; }
        internal abstract void Arrange(PaneBounds bounds);
    }

    internal sealed class Pane(T tab) : Node
    {
        public List<T> Tabs { get; } = [tab];
        public T Selected { get; internal set; } = tab;
        internal override IEnumerable<Pane> Leaves { get { yield return this; } }
        internal double HeaderInset { get; set; }
        internal override (double Width, double Height) Minimum => (286 + HeaderInset, MinimumPaneHeight);
        internal override void Arrange(PaneBounds bounds) => Bounds = bounds;
        internal override Node Copy()
        {
            var pane = new Pane(Tabs[0]) { Selected = Selected };
            pane.Tabs.AddRange(Tabs.Skip(1));
            return pane;
        }
    }

    internal sealed class Split(Node first, Node second, bool stacked) : Node
    {
        public Node First { get; internal set; } = first;
        public Node Second { get; internal set; } = second;
        public bool Stacked { get; } = stacked;
        public double Fraction { get; private set; } = .5;
        public double Available => Math.Max(0, Stacked ? Bounds.Height : Bounds.Width);
        // Window resizing can temporarily constrain a saved ratio. Start each user
        // adjustment from the actual divider, retaining the preference until then.
        public double VisibleFraction => Available > 0
            ? (Stacked ? First.Bounds.Height : First.Bounds.Width) / Available : Fraction;
        private double FirstMinimum => Stacked ? First.Minimum.Height : First.Minimum.Width;
        private double SecondMinimum => Stacked ? Second.Minimum.Height : Second.Minimum.Width;
        public PaneBounds Handle { get; private set; }
        internal override IEnumerable<Pane> Leaves => First.Leaves.Concat(Second.Leaves);
        internal override Node Copy() => new Split(First.Copy(), Second.Copy(), Stacked) { Fraction = Fraction };
        internal override (double Width, double Height) Minimum
        {
            get
            {
                var (w, h) = First.Minimum;
                var (w2, h2) = Second.Minimum;
                return Stacked ? (Math.Max(w, w2), h + h2) : (w + w2, Math.Max(h, h2));
            }
        }

        public void Resize(double fraction)
        {
            if (!double.IsFinite(fraction)) return;
            fraction = Math.Clamp(fraction, .05, .95);
            if (Available > 0)
            {
                if (Available <= FirstMinimum + SecondMinimum) return;
                fraction = Math.Clamp(fraction, FirstMinimum / Available, 1 - SecondMinimum / Available);
            }
            Fraction = fraction;
        }

        internal override void Arrange(PaneBounds b)
        {
            Bounds = b;
            var available = Available;
            var a = FirstMinimum;
            var c = SecondMinimum;
            // A window can shrink below the combined minimum. Keep every pane reachable.
            // At equality the rounded sum minus c can be one ULP below a.
            var size = available <= a + c ? available * a / (a + c) :
                Math.Clamp(Math.Round(Fraction * available), a, available - c);
            if (Stacked)
            {
                First.Arrange(b with { Height = size });
                Handle = b with { Y = b.Y + size - Divider / 2, Height = Divider };
                Second.Arrange(b with { Y = b.Y + size, Height = available - size });
            }
            else
            {
                First.Arrange(b with { Width = size });
                Handle = b with { X = b.X + size - Divider / 2, Width = Divider };
                Second.Arrange(b with { X = b.X + size, Width = available - size });
            }
        }
    }

    private Node? _root;
    private readonly List<(Node Root, T Active)> _undo = [];
    public T? Active { get; private set; }
    public bool Zoomed { get; private set; }
    public double TopRightInset { get; set; }
    public int RowCount => (int)((_root?.Minimum.Height ?? 0) / MinimumPaneHeight);
    public bool CanUndo => _undo.Count > 0;
    public IEnumerable<Pane> Panes => _root?.Leaves ?? Enumerable.Empty<Pane>();
    public Pane? Find(T tab) => Panes.FirstOrDefault(p => p.Tabs.Contains(tab));
    public void Arrange(PaneBounds bounds)
    {
        // The caption buttons occupy just one leaf. Account for them before
        // clamping dividers, without changing the user's saved split ratios.
        static void ReserveCorner(Node node, double inset)
        {
            if (node is Pane pane) pane.HeaderInset = inset;
            else if (node is Split split)
            {
                ReserveCorner(split.First, split.Stacked ? inset : 0);
                ReserveCorner(split.Second, split.Stacked ? 0 : inset);
            }
        }
        var visible = Zoomed && Active is not null ? Find(Active) : _root;
        if (visible is null) return;
        ReserveCorner(visible, TopRightInset);
        visible.Arrange(bounds);
    }

    public IEnumerable<Split> Dividers => Zoomed ? Enumerable.Empty<Split>() : Branches(_root);
    private static IEnumerable<Split> Branches(Node? node)
    {
        if (node is not Split split) yield break;
        yield return split;
        foreach (var s in Branches(split.First)) yield return s;
        foreach (var s in Branches(split.Second)) yield return s;
    }

    public void Add(T tab)
    {
        _undo.Clear();
        if (Active is null) _root = new Pane(tab);
        else Find(Active)!.Tabs.Add(tab);
        Select(tab);
    }

    public void Select(T tab)
    {
        if (Find(tab) is not { } pane) return;
        pane.Selected = Active = tab;
    }

    public void ToggleZoom()
    {
        if (_root is Split) Zoomed = !Zoomed;
    }

    public void Remove(T tab)
    {
        if (Find(tab) is not { } pane) return;
        _undo.Clear();
        var neighbor = Active == tab && pane.Tabs.Count == 1 ? Neighbor(_root!, pane) : null;
        Detach(pane, tab);
        if (Active == tab) Active = pane.Tabs.Count > 0 ? pane.Selected : neighbor?.Selected;
        if (_root is not Split) Zoomed = false;
    }

    // Focus stays in the branch that fills the vacated space.
    private static Pane? Neighbor(Node node, Pane pane)
    {
        if (node is not Split split) return null;
        if (split.First == pane) return split.Second.Leaves.First();
        if (split.Second == pane) return split.First.Leaves.Last();
        return Neighbor(split.First, pane) ?? Neighbor(split.Second, pane);
    }

    private void Detach(Pane pane, T tab)
    {
        var index = pane.Tabs.IndexOf(tab);
        pane.Tabs.RemoveAt(index);
        if (pane.Tabs.Count == 0) _root = Replace(_root!, pane, null);
        else if (pane.Selected == tab) pane.Selected = pane.Tabs[Math.Min(index, pane.Tabs.Count - 1)];
    }

    private static Node? Replace(Node node, Pane old, Node? next)
    {
        if (node == old) return next;
        if (node is not Split split) return node;
        var a = Replace(split.First, old, next);
        var b = Replace(split.Second, old, next);
        if (a is null || b is null) return a ?? b;
        split.First = a;
        split.Second = b;
        return split;
    }

    public bool CanMove(T tab, Pane target, TabDrop side)
    {
        if (!Panes.Contains(target) || Find(tab) is not { } source) return false;
        if (side == TabDrop.Center) return true;
        return source.Tabs.Count == 1 ? source != target : Panes.Count() < Limit;
    }

    public bool Move(T tab, Pane target, TabDrop side, int insert = -1)
    {
        if (!CanMove(tab, target, side)) return false;
        var source = Find(tab)!;
        if (side == TabDrop.Center && source == target)
        {
            var old = source.Tabs.IndexOf(tab);
            if (insert > old) insert--;
            if (insert < 0 || insert == old) return false;
        }
        Remember();
        MoveCore(tab, source, target, side, insert);
        return true;
    }

    // A singleton source disappears before the new split is arranged. Compute
    // the destination with that same layout algorithm, without moving live tabs.
    public PaneBounds? PreviewMove(T tab, Pane target, TabDrop side, PaneBounds viewport,
        Func<int, double>? sharedToolsHeight = null)
    {
        if (_root is null || !CanMove(tab, target, side) ||
            (side == TabDrop.Center && target.Tabs.Contains(tab))) return null;
        var preview = new TabWorkspace<T> { _root = _root.Copy(), TopRightInset = TopRightInset };
        preview.MoveCore(tab, preview.Find(tab)!, preview.Find(target.Selected)!, side, -1);
        if (preview._root is Split && sharedToolsHeight is not null)
            viewport = viewport with { Height = Math.Max(0, viewport.Height - sharedToolsHeight(preview.RowCount)) };
        preview.Arrange(viewport);
        return preview.Find(tab)!.Bounds;
    }

    private void MoveCore(T tab, Pane source, Pane target, TabDrop side, int insert)
    {
        Detach(source, tab);
        if (side == TabDrop.Center)
        {
            target.Tabs.Insert(insert < 0 ? target.Tabs.Count : Math.Min(insert, target.Tabs.Count), tab);
            target.Selected = tab;
        }
        else
        {
            var fresh = new Pane(tab);
            var stacked = side is TabDrop.Top or TabDrop.Bottom;
            var branch = side is TabDrop.Top or TabDrop.Left
                ? new Split(fresh, target, stacked) : new Split(target, fresh, stacked);
            _root = Replace(_root!, target, branch);
        }
        Active = tab;
        Zoomed = false;
    }

    public void Merge()
    {
        if (_root is not Split || Active is null) return;
        Remember();
        var all = Panes.SelectMany(p => p.Tabs).ToArray();
        var pane = new Pane(all[0]) { Selected = Active };
        pane.Tabs.AddRange(all.Skip(1));
        _root = pane;
        Zoomed = false;
    }

    public void Remember()
    {
        if (_root is null || Active is null) return;
        if (_undo.Count >= 16) _undo.RemoveAt(0);
        _undo.Add((_root.Copy(), Active));
    }

    public void Undo()
    {
        if (!CanUndo) return;
        (_root, Active) = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Zoomed = false;
    }

    public TabLayoutSettings? Save(Func<T, Guid?> key)
    {
        TabLayoutSettings? Visit(Node? node)
        {
            if (node is Pane p)
            {
                var ids = p.Tabs.Select(key).OfType<Guid>().ToList();
                return ids.Count == 0 ? null : new() { TabIds = ids, SelectedId = key(p.Selected) ?? ids[0] };
            }
            if (node is not Split s) return null;
            var a = Visit(s.First);
            var b = Visit(s.Second);
            return a is null || b is null ? a ?? b :
                new() { First = a, Second = b, Fraction = s.Fraction, Stacked = s.Stacked };
        }
        return _root is Split ? Visit(_root) : null;
    }

    public void Restore(TabLayoutSettings? settings, Func<T, Guid?> key)
    {
        if (settings is null || _root is not Pane original || Active is null) return;
        var available = new Dictionary<Guid, T>();
        foreach (var tab in original.Tabs)
            if (key(tab) is not Guid id || !available.TryAdd(id, tab)) return;
        var count = 0;
        Node? Read(TabLayoutSettings? s, int depth)
        {
            if (s is null || depth >= Limit) return null;
            if (s.TabIds is { Count: > 0 } ids)
            {
                if (++count > Limit || !available.Remove(ids[0], out var first)) return null;
                var p = new Pane(first);
                foreach (var id in ids.Skip(1))
                {
                    if (!available.Remove(id, out var t)) return null;
                    p.Tabs.Add(t);
                    if (id == s.SelectedId) p.Selected = t;
                }
                return p;
            }
            if (Read(s.First, depth + 1) is not { } a || Read(s.Second, depth + 1) is not { } b) return null;
            var split = new Split(a, b, s.Stacked);
            split.Resize(s.Fraction);
            return split;
        }
        if (Read(settings, 0) is { } root && available.Count == 0)
        {
            _root = root;
            // Older profiles saved with SSH active can point to a hidden tab.
            // The global ID locates the pane. Its selected tab comes from the layout.
            Active = Find(Active)!.Selected;
        }
    }
}
