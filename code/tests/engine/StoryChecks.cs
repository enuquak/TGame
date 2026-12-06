using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class StoryChecks
{
    private static ServerConfiguration LoadSharedTargets()
    {
        var folder = Directory.CreateTempSubdirectory("tgame-story-");
        try
        {
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "config"), "*.yaml"))
            {
                File.Copy(file, Path.Combine(folder.FullName, Path.GetFileName(file)));
            }
            var stories = Path.Combine(folder.FullName, "stories.yaml");
            var entry = Path.Combine(folder.FullName, ServerConfiguration.FileName);
            var explicitScenes = File.ReadAllText(stories).ReplaceLineEndings("\n");
            File.WriteAllText(stories, explicitScenes.Replace("    scene: MainWorld\n", ""));
            if (ServerConfiguration.Load(entry).Stories["mossling_intro"].Scene != "MainWorld")
            {
                throw new Exception("唯一的旧目标应解析到世界场景。");
            }
            var encounters = Path.Combine(folder.FullName, "encounters.yaml");
            File.WriteAllText(encounters, File.ReadAllText(encounters).Replace("key: reed-warden", "key: mossling"));
            try
            {
                ServerConfiguration.Load(entry);
                throw new Exception("跨场景同名目标必须指定 scene。");
            }
            catch (InvalidDataException e) when (e.Message.Contains("specify scene"))
            {
            }
            File.WriteAllText(stories, explicitScenes.Replace("target: reed-warden", "target: mossling"));
            return ServerConfiguration.Load(entry);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        await services.Ids.InitializeAsync(stop);
        var config = LoadSharedTargets();
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var commands = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(
            new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, commands.ExecuteAsync);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var player = await players.CreateAsync(stop);
        var id = player.Id;
        var admission = new SceneAdmission { SceneId = "1001", SceneName = "MainWorld" };
        Task<StoryFrame> Call(GateStory request) => logic.InvokeAsync(() => player.StoryAsync(request, admission, config, stop), stop);
        var death = new GateStory { KilledSpawn = "mossling", KilledSceneId = admission.SceneId };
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
            throw new Exception("世界击杀不应重启已完成剧情或开启同名副本剧情。");
        }

        admission = new SceneAdmission { SceneId = "2002", SceneName = "FirstDungeon" };
        try
        {
            await Call(death);
            throw new Exception("旧实例的击杀回执不能用于新入场。");
        }
        catch (Grpc.Core.RpcException e) when (e.StatusCode == Grpc.Core.StatusCode.FailedPrecondition)
        {
        }
        player = await players.CreateAsync(stop);
        death.KilledSceneId = admission.SceneId;
        var dungeon = await Call(death);
        if (dungeon.StoryId != "reed_warden_falls")
        {
            throw new Exception("副本同名波次怪物应开启副本剧情。");
        }
        var finish = new StoryChoice { StoryId = dungeon.StoryId, Cursor = dungeon.Cursor, Skip = true };
        if ((await Call(new GateStory { Choice = finish })).StoryId.Length != 0)
        {
            throw new Exception("副本击杀不应排入世界剧情。");
        }
    }
}
