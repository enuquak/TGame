namespace TGame.Client;

public partial class SceneView
{
    private bool retryingWave;
    private string? retryToken;
    private string? retryRequest;
    private bool Down => snapshot?.Combat?.Down == true;

    private string WarningStyle(HeavyWarning warning) => FormattableString.Invariant(
        $"--offset-x:{warning.X - CameraX};--offset-y:{CameraY - warning.Y};--diameter:{2L * warning.Radius}");

    private async Task RetryWaveAsync(Admission source, string token)
    {
        if (!CanTravel || scene is null || !Down || acting || source != activeEntry ||
            token != snapshot?.Combat?.RetryToken || string.IsNullOrEmpty(token))
        {
            return;
        }

        if (retryToken != token)
        {
            retryRequest = Guid.NewGuid().ToString("N");
            retryToken = token;
        }
        retryingWave = true;
        try
        {
            var reply = await scene.CallAsync("retryWave", new()
            {
                ["version"] = source.Version, ["requestId"] = retryRequest, ["retryToken"] = token
            }, lifetime.Token);
            if (source != activeEntry || lifetime.IsCancellationRequested)
            {
                return;
            }
            var next = SceneSnapshot.Read(reply, source) ?? throw new InvalidDataException("重试回执与当前入场不匹配。");
            snapshot = next;
            ClearActions();
            poses.Clear();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsSceneError(ex))
        {
            actionMessage = $"本波重试未确认：{ex.Message}";
        }
        finally
        {
            retryingWave = false;
        }
    }
}
