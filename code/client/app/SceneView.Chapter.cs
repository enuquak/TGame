namespace TGame.Client;

public partial class SceneView
{
    private ChapterProgress? chapter;
    private long nextClearRefresh;

    private void SetChapter(Admission source, ChapterProgress? value)
    {
        if (source == activeEntry && !source.IsYard && !lifetime.IsCancellationRequested)
        {
            chapter = value;
        }
    }

    private bool IsGuide(SceneEntity actor) =>
        chapter is { } current && InWorld && activeEntry.Name == current.World && actor.SpawnKey == current.GuideSpawn;

    private bool IsChapterTarget(SceneEntity actor) => chapter?.Target switch
    {
        "guide" or "return" => IsGuide(actor),
        "fish" => InWorld && activeEntry.Name == chapter.World && actor.SpawnKey == chapter.FishSpawn,
        "boss" => !InWorld && actor.WaveTarget,
        _ => false
    };
}
