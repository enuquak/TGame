using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class SceneVisit
{
    private long frame;
    private Dictionary<string, VisibleActor> visible = new();

    internal void EncodeFrame(SceneView view, long afterFrame)
    {
        var current = view.Entities.ToDictionary(actor => actor.Id);
        if (!view.Reset && afterFrame > 0 && afterFrame == frame)
        {
            view.BaseFrame = frame;
            view.Entities.Clear();
            foreach (var (id, actor) in current)
            {
                if (!visible.TryGetValue(id, out var previous) || !actor.Equals(previous))
                {
                    view.Entities.Add(actor);
                }
            }
            foreach (var id in visible.Keys)
            {
                if (!current.ContainsKey(id))
                {
                    view.Removed.Add(id);
                }
            }
        }

        visible = current;
        view.Frame = ++frame;
    }
}
