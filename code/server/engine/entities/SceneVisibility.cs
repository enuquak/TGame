namespace TGame.Server.Engine;

// 场景成员在逻辑线程上提供当前位置和展示信息。
public interface ISceneVisible
{
    string Kind { get; }
    string Name { get; }
    int X { get; }
    int Y { get; }
}

public sealed record SceneVisibilityChange(long Revision, string ActorId, bool Entered, bool Terminal = false);

public sealed partial class SceneInstance
{
    private sealed class ObserverView(int historyCapacity)
    {
        internal readonly HashSet<SceneMember> Members = [];
        internal readonly Queue<SceneVisibilityChange> History = [];
        internal long Revision { get; private set; }

        internal void Set(SceneMember member, bool visible, bool terminal = false)
        {
            bool changed = visible ? Members.Add(member) : Members.Remove(member);
            if (!changed)
            {
                return;
            }

            History.Enqueue(new SceneVisibilityChange(++Revision, member.Id, visible, terminal));
            if (History.Count > historyCapacity)
            {
                History.Dequeue();
            }
        }
    }

    private readonly Dictionary<string, ObserverView> views = new(StringComparer.Ordinal);
    public SceneSpaceOptions Space { get; }

    public IReadOnlyList<SceneMember> VisibleTo(string observerId)
    {
        logic.VerifyAccess();
        return views.TryGetValue(observerId, out var view) ? view.Members.ToArray() : [];
    }

    // 在同一逻辑线程回合读取。游标过期时接收方以当前完整集合重新开始。
    public IReadOnlyList<SceneVisibilityChange> ReadVisibilityChanges(string observerId, long? after,
        out long revision, out bool reset)
    {
        logic.VerifyAccess();
        var view = views[observerId];
        revision = view.Revision;
        reset = after is null || after < revision - view.History.Count || after > revision;
        return reset ? [] : view.History.Where(change => change.Revision > after).ToArray();
    }

    internal void RefreshVisible(SceneMember member, bool terminal)
    {
        logic.VerifyAccess();
        if (member is not ISceneVisible actor || !member.IsVisibleInScene)
        {
            RemoveVisible(member, terminal);
            return;
        }

        if (!views.TryGetValue(member.Id, out var view))
        {
            view = new ObserverView(Space.HistoryCapacity);
            views.Add(member.Id, view);
        }

        IEnumerable<SceneMember> candidates;
        if (Partitions is { } partitions)
        {
            partitions.Track(member, actor);
            // 旧邻居必须参与离场判定，即使本次移动已跨出其整个分块。
            candidates = partitions.Nearby(actor.X, actor.Y, Space.VisibleRadius).Union(view.Members).ToArray();
        }
        else
        {
            candidates = views.Keys.Select(id => members[id]);
        }

        foreach (var resident in candidates)
        {
            if (resident == member)
            {
                continue;
            }

            var otherView = views[resident.Id];
            var other = (ISceneVisible)resident;
            var dx = (long)actor.X - other.X;
            var dy = (long)actor.Y - other.Y;
            var radius = (long)Space.VisibleRadius;
            bool visible = member.Floor == resident.Floor && Math.Abs(dx) <= radius && Math.Abs(dy) <= radius &&
                dx * dx + dy * dy <= radius * radius;
            view.Set(resident, visible);
            otherView.Set(member, visible);
        }
    }

    private void RemoveVisible(SceneMember member, bool terminal = false)
    {
        Partitions?.Remove(member);
        if (!views.Remove(member.Id, out var view))
        {
            return;
        }

        foreach (var other in view.Members)
        {
            views[other.Id].Set(member, false, terminal);
        }
    }
}
