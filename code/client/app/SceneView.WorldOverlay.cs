namespace TGame.Client;

public partial class SceneView
{
    private bool showWorldBlocks;
    private long nextWorldRead;
    private long worldReadGeneration;
    private string? worldReadError;
    private WorldOutlineView? worldOutline;

    private void SetWorldOverlay(bool enabled)
    {
        showWorldBlocks = enabled;
        nextWorldRead = 0;
        worldReadGeneration++;
        worldOutline = null;
        worldReadError = null;
    }

    private async Task RefreshWorldOverlayAsync(Admission visit)
    {
        if (!showWorldBlocks || scene is null || Environment.TickCount64 < nextWorldRead)
        {
            return;
        }
        var generation = worldReadGeneration;
        nextWorldRead = Environment.TickCount64 + 500;
        try
        {
            var reply = await scene.CallAsync("worldBlocks", new(), lifetime.Token);
            if (generation == worldReadGeneration && visit == activeEntry)
            {
                worldOutline = WorldOutlineView.Read(reply, visit);
                worldReadError = null;
            }
        }
        catch (Exception error) when (error is GateRejectedException or InvalidDataException)
        {
            if (generation == worldReadGeneration)
            {
                worldOutline = null;
                worldReadError = "分块数据暂不可用。";
                nextWorldRead = Environment.TickCount64 + 2000;
            }
        }
    }
}
