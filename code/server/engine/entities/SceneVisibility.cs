namespace TGame.Server.Engine;

// 场景成员在逻辑线程上提供当前位置和展示信息。
public interface ISceneVisible
{
    string Kind { get; }
    string Name { get; }
    int X { get; }
    int Y { get; }
}

public sealed partial class SceneInstance
{
    private readonly Dictionary<string, HashSet<SceneMember>> views = new(StringComparer.Ordinal);
    public SceneSpaceOptions Space { get; }

    public IReadOnlyList<SceneMember> VisibleTo(string observerId)
    {
        logic.VerifyAccess();
        return views.TryGetValue(observerId, out var view) ? view.ToArray() : [];
    }

    internal void RefreshVisible(SceneMember member)
    {
        logic.VerifyAccess();
        if (member is not ISceneVisible actor || !member.IsVisibleInScene)
        {
            RemoveVisible(member);
            return;
        }

        if (!views.TryGetValue(member.Id, out var view))
        {
            view = [];
            views.Add(member.Id, view);
        }

        foreach (var (id, otherView) in views)
        {
            if (id == member.Id)
            {
                continue;
            }

            var resident = members[id];
            var other = (ISceneVisible)resident;
            var dx = (long)actor.X - other.X;
            var dy = (long)actor.Y - other.Y;
            var radius = (long)Space.VisibleRadius;
            if (Math.Abs(dx) <= radius && Math.Abs(dy) <= radius && dx * dx + dy * dy <= radius * radius)
            {
                view.Add(resident);
                otherView.Add(member);
            }
            else
            {
                view.Remove(resident);
                otherView.Remove(member);
            }
        }
    }

    private void RemoveVisible(SceneMember member)
    {
        if (!views.Remove(member.Id, out var view))
        {
            return;
        }

        foreach (var other in view)
        {
            views[other.Id].Remove(member);
        }
    }
}
