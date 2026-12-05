using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class StoryChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        await services.Ids.InitializeAsync(stop);
        var config = TestNodes.LoadConfiguration();
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var commands = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new EntityStorageOptions().CollectionName, commands.ExecuteAsync);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var player = await players.CreateAsync(stop);
        var id = player.Id;
        Task<StoryFrame> Call(GateStory request) => logic.InvokeAsync(() => player.StoryAsync(request, config, stop), stop);
        var death = new GateStory { KilledSpawn = "mossling" };
        var first = await Call(death);
        if (first.StoryId != "mossling_intro" || first.Cursor != 0 || first.Kind != "text")
        {
            throw new Exception("剧情首帧错误。");
        }

        var choice = new GateStory { Choice = new StoryChoice { StoryId = first.StoryId, Cursor = 0 } };
        var cue = await Call(choice);
        await entities.DestroyAsync(id, stop);
        player = await players.LoadAsync(id, stop);
        if (cue.Cue != "spotlight" || !cue.Equals(await Call(new())) ||
            !cue.Equals(await Call(choice)) || !cue.Equals(await Call(death)))
        {
            throw new Exception("读档或重试改变了剧情游标。");
        }

        choice.Choice.Skip = true;
        choice.Choice.Cursor = cue.Cursor;
        await Call(choice);
        await entities.DestroyAsync(id, stop);
        player = await players.LoadAsync(id, stop);
        if ((await Call(death)).StoryId.Length != 0)
        {
            throw new Exception("跳过的剧情被重投开启。");
        }
    }
}
