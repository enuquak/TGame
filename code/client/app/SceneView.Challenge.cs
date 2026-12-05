namespace TGame.Client;

public partial class SceneView
{
    private async Task RestartChallengeAsync(Admission source)
    {
        if (!CanTravel || activeEntry != source || string.IsNullOrEmpty(snapshot?.ChallengeId))
        {
            return;
        }

        await TravelAsync(source);
        if (InWorld && CanTravel)
        {
            await TravelAsync(activeEntry);
        }
    }
}
