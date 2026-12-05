namespace TGame.Server.Engine;

public sealed record SceneLocation(string SceneId, string EntryId);

public interface ISceneDirectory
{
    Task<IAsyncDisposable> PublishAsync(SceneDefinition definition, SceneLocation location, CancellationToken stop);
    Task<SceneLocation?> ResolveAsync(SceneDefinition definition, CancellationToken stop);
}
