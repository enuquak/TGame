namespace TGame.Server.Engine;

// 坐标为编辑格，右边和上边均不包含在块内。
public sealed record WorldBlock(long Id, long MinX, long MinY, long MaxX, long MaxY)
{
    internal bool Contains(long x, long y) => MinX <= x && x < MaxX && MinY <= y && y < MaxY;
}

public sealed record WorldPartitionChange(long Revision, IReadOnlyList<WorldBlock> Removed, IReadOnlyList<WorldBlock> Added);

public sealed class WorldPartitions
{
    private sealed class Leaf(WorldBlock block, Leaf? parent)
    {
        internal WorldBlock Block { get; } = block;
        internal Leaf? Parent { get; } = parent;
        internal HashSet<SceneMember> Members { get; } = [];
        internal int HotSamples;
        internal int ColdSamples;
    }

    private readonly LogicThread logic;
    private readonly WorldPartitionOptions options;
    private readonly List<Leaf> leaves = [];
    private readonly Dictionary<SceneMember, Leaf> locations = [];
    private long lastId = 1;
    private int cooldown;

    internal WorldPartitions(LogicThread logic, SceneSpaceOptions space)
    {
        this.logic = logic;
        options = space.WorldPartitions!;
        var min = Cell(-space.HalfExtent);
        var max = Cell(space.HalfExtent) + 1;
        leaves.Add(new Leaf(new WorldBlock(lastId, min, min, max, max), null));
    }

    public long Revision { get; private set; } = 1;
    public IReadOnlyList<WorldBlock> Blocks => leaves.Select(leaf => leaf.Block).ToArray();
    public Func<WorldBlock, bool>? CanChange { get; set; }
    public event Action<WorldPartitionChange>? Changed;

    public long Locate(int x, int y)
    {
        logic.VerifyAccess();
        return At(x, y).Block.Id;
    }

    private long Cell(long coordinate) => (long)Math.Floor((double)coordinate / options.CellSize);

    private Leaf At(int x, int y)
    {
        var cx = Cell(x);
        var cy = Cell(y);
        return leaves.First(leaf => leaf.Block.Contains(cx, cy));
    }

    internal void Track(SceneMember member, ISceneVisible actor)
    {
        var next = At(actor.X, actor.Y);
        if (locations.TryGetValue(member, out var previous))
        {
            if (previous == next)
            {
                return;
            }
            previous.Members.Remove(member);
        }
        next.Members.Add(member);
        locations[member] = next;
    }

    internal void Remove(SceneMember member)
    {
        if (locations.Remove(member, out var leaf))
        {
            leaf.Members.Remove(member);
        }
    }

    internal IEnumerable<SceneMember> Nearby(int x, int y, long radius)
    {
        var left = Cell(x - radius);
        var right = Cell(x + radius);
        var bottom = Cell(y - radius);
        var top = Cell(y + radius);
        foreach (var leaf in leaves)
        {
            var block = leaf.Block;
            if (block.MinX <= right && block.MaxX > left && block.MinY <= top && block.MaxY > bottom)
            {
                foreach (var member in leaf.Members)
                {
                    yield return member;
                }
            }
        }
    }

    public async Task RunSamplingAsync(TimeProvider clock, CancellationToken stop)
    {
        logic.VerifyAccess();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.SampleMilliseconds), clock);
        while (await timer.WaitForNextTickAsync(stop))
        {
            Sample();
        }
    }

    internal void Sample()
    {
        logic.VerifyAccess();
        if (cooldown > 0)
        {
            cooldown--;
            return;
        }

        foreach (var leaf in leaves)
        {
            if (leaf.Members.Count < options.SplitResidents)
            {
                leaf.HotSamples = 0;
                continue;
            }
            if (leaf.HotSamples < options.HotSamples)
            {
                leaf.HotSamples++;
            }
            if (leaf.HotSamples == options.HotSamples && leaves.Count < options.MaxBlocks &&
                CanChange?.Invoke(leaf.Block) != false && TrySplit(leaf))
            {
                return;
            }
        }

        foreach (var siblings in leaves.Where(leaf => leaf.Parent != null).GroupBy(leaf => leaf.Parent!))
        {
            var parent = siblings.Key;
            var pair = siblings.ToArray();
            if (pair.Length != 2 || pair.Sum(leaf => leaf.Members.Count) > options.MergeResidents)
            {
                parent.ColdSamples = 0;
                continue;
            }
            if (parent.ColdSamples < options.ColdSamples)
            {
                parent.ColdSamples++;
            }
            if (parent.ColdSamples == options.ColdSamples && pair.All(leaf => CanChange?.Invoke(leaf.Block) != false))
            {
                var merged = new Leaf(parent.Block with { Id = ++lastId }, parent.Parent);
                Replace(pair, [merged]);
                return;
            }
        }
    }

    private bool TrySplit(Leaf leaf)
    {
        // 只选两侧都有实际负载的格边，优先最小化较重一侧的居民数。
        long cut = 0;
        bool vertical = false;
        int best = leaf.Members.Count;
        foreach (bool alongX in new[] { true, false })
        {
            var cells = leaf.Members.Cast<ISceneVisible>()
                .GroupBy(actor => Cell(alongX ? actor.X : actor.Y))
                .OrderBy(group => group.Key);
            int before = 0;
            foreach (var column in cells)
            {
                int heavier = Math.Max(before, leaf.Members.Count - before);
                if (heavier < best)
                {
                    cut = column.Key;
                    best = heavier;
                    vertical = alongX;
                }
                before += column.Count();
            }
        }
        if (best == leaf.Members.Count)
        {
            return false;
        }

        var first = leaf.Block with { Id = ++lastId };
        var second = leaf.Block with { Id = ++lastId };
        if (vertical)
        {
            first = first with { MaxX = cut };
            second = second with { MinX = cut };
        }
        else
        {
            first = first with { MaxY = cut };
            second = second with { MinY = cut };
        }
        leaf.ColdSamples = 0;
        Replace([leaf], [new Leaf(first, leaf), new Leaf(second, leaf)]);
        return true;
    }

    private void Replace(Leaf[] removed, Leaf[] added)
    {
        foreach (var leaf in removed)
        {
            leaves.Remove(leaf);
            if (leaf.Parent != null)
            {
                leaf.Parent.ColdSamples = 0;
            }
        }
        leaves.AddRange(added);
        foreach (var leaf in removed)
        {
            foreach (var member in leaf.Members)
            {
                var actor = (ISceneVisible)member;
                var target = added.First(item => item.Block.Contains(Cell(actor.X), Cell(actor.Y)));
                target.Members.Add(member);
                locations[member] = target;
            }
            leaf.Members.Clear();
        }
        cooldown = options.CooldownSamples;
        Revision++;
        Changed?.Invoke(new WorldPartitionChange(Revision, removed.Select(item => item.Block).ToArray(),
            added.Select(item => item.Block).ToArray()));
    }
}
