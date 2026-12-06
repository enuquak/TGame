using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;
using TGame.Transport;
using Empty = Google.Protobuf.WellKnownTypes.Empty;

internal static class BaseEntityIntegrationChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken token)
    {
        var config = TestNodes.LoadConfiguration();
        var gate = services.CreateNode(new ServerProcess(ProcessType.GateSvr, 1), config);
        var host = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), config);
        var db = services.CreateNode(new ServerProcess(ProcessType.DBMgrSvr, 1), config);
        var routerProcess = new ServerProcess(ProcessType.RouterSvr, 1);
        var router = services.CreateNode(routerProcess, config);
        const long hostGeneration = 2;
        var member = new DiscoveredProcess(routerProcess, string.Empty, 3);
        host.UpdateRouterMembership([member]);

        var ownership = new RouterOwnership((name, _) =>
            Task.FromResult<long?>(name == host.Name ? hostGeneration : null));
        ownership.Bind(router.Methods);
        await using var logic = new LogicThread(config);
        await using var routerLogic = new LogicThread(config);
        logic.Start();
        routerLogic.Start();
        var entities = new EntityManager(logic, services.Ids, host);
        var methods = new EntityMethods();
        BaseEntityProtocol.Bind(methods);
        var dispatcher = new EntityDispatcher(logic, entities, methods, services.Log);
        var calls = new EntityRouting(host, dispatcher, ownership);
        calls.Bind();
        var routerEntities = new EntityManager(routerLogic, services.Ids, router);
        var routerDispatcher = new EntityDispatcher(routerLogic, routerEntities, new EntityMethods(), services.Log);
        new EntityRouting(router, routerDispatcher, ownership).Bind();

        var options = new EntityStorageOptions { Members = [db.Name], QueueCapacity = 1 };
        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), options.CollectionName, mongo.ExecuteAsync);
        new EntityArchiveEndpoint(db, options, new EntityStorageQueue(options), store).Bind();
        var client = new EntityArchiveClient(host, options);
        var schema = BusinessPropertySchema.Create();
        var persistence = new EntityPersistence(logic, services.Ids, client);
        new BaseEntityService(logic, entities, schema, persistence).Bind(host);

        await using var gateLink = new MemoryPeerConnection(gate, 1, host, hostGeneration, services.Ids.GenId(), token);
        await using var routerLink = new MemoryPeerConnection(host, hostGeneration, router, member.Generation, services.Ids.GenId(), token);
        await using var dbLink = new MemoryPeerConnection(host, hostGeneration, db, 4, services.Ids.GenId(), token);

        Task<BaseCounterOpened> OpenAsync(ServerNode caller, OpenBaseCounter request) =>
            caller.CallPeerAsync<BaseCounterOpened>(host.Name, request, token);

        var create = new OpenBaseCounter { Create = new Empty() };
        await MongoArchiveChecks.ExpectErrorAsync(() => OpenAsync(gate, new OpenBaseCounter()), StatusCode.InvalidArgument);
        await MongoArchiveChecks.ExpectErrorAsync(() => OpenAsync(router, create), StatusCode.PermissionDenied);
        var opened = await OpenAsync(gate, create);
        var id = opened.EntityId;
        var read = new ArchiveRead { EntityId = id, EntityType = BaseCounterEntity.ArchiveType };
        const string first = "胜场";
        const string second = "助攻";
        const string notice = "本次会话";

        await AdjustAsync(first, 5, 5);
        await AdjustAsync(second, 3, 8);
        await MongoArchiveChecks.ExpectErrorAsync(() => calls.AdjustAsync(id, second, long.MaxValue, token), StatusCode.InvalidArgument);
        await calls.ReceiveNoticeAsync(id, notice, token);
        await logic.InvokeAsync(async () =>
        {
            var entity = FindCounter();
            if (entity.Properties.SessionNote != notice)
            {
                throw new Exception("通知未写入实体的临时属性。");
            }

            await entity.SaveAsync(token);
        }, token);
        await CheckArchiveAsync(1, second, 5, 3);

        await AdjustAsync(first, 4, 12);
        await logic.InvokeAsync(() => FindCounter().SaveAsync(token), token);
        await CheckArchiveAsync(2, first, 9, 3);
        var writes = mongo.Commands.Where(c => c.GetValue("findAndModify", "").AsString == options.CollectionName).ToArray();
        if (writes.Length != 2 ||
            !writes[0]["update"].AsBsonDocument.Contains("fields") ||
            !writes[1]["update"].AsBsonDocument.TryGetValue("$set", out var delta) ||
            !delta.AsBsonDocument.Contains($"fields.{BaseAttributes.ScoreFieldNumber}") ||
            delta.AsBsonDocument.Contains($"fields.{BaseAttributes.TagsFieldNumber}"))
        {
            throw new Exception("首次保存应写入完整字段，第二次保存应仅更新变更字段并保留标签列表。");
        }

        await AdjustAsync(second, -1, 11);
        await entities.DestroyAsync(id, token);
        await CheckArchiveAsync(3, second, 9, 2);
        await MongoArchiveChecks.ExpectErrorAsync(() => calls.AdjustAsync(id, first, 1, token), StatusCode.Unavailable);

        var restored = await OpenAsync(gate, new OpenBaseCounter { LoadId = id });
        if (restored.EntityId != id)
        {
            throw new Exception("按 ID 读档后返回的实体身份已改变。");
        }

        await logic.InvokeAsync(() =>
        {
            if (FindCounter().Properties.HasSessionNote)
            {
                throw new Exception("恢复后的实体保留了上次会话的临时属性。");
            }

            return Task.CompletedTask;
        }, token);
        await AdjustAsync(first, 2, 13);
        await entities.DestroyAsync(id, token);
        await CheckArchiveAsync(4, first, 11, 2);

        BaseCounterEntity FindCounter() => entities.Find(id) as BaseCounterEntity
            ?? throw new Exception($"Base 未激活计数实体 {id}。");

        async Task AdjustAsync(string key, long amount, long expected)
        {
            var result = await calls.AdjustAsync(id, key, amount, token);
            if (result.Value != expected)
            {
                throw new Exception($"调整 {key} 后应返回总分 {expected}，实际返回 {result.Value}。");
            }
        }

        async Task CheckArchiveAsync(long version, string label, long firstCount, long secondCount)
        {
            var record = await client.ReadAsync(read, token);
            if (record.Version != version ||
                record.EntityId != id ||
                record.EntityType != BaseCounterEntity.ArchiveType ||
                record.Fields.ContainsKey(BaseAttributes.SessionNoteFieldNumber))
            {
                throw new Exception($"版本 {version} 的存档身份、版本或非持久字段不符。");
            }

            await logic.InvokeAsync(() =>
            {
                var state = new BaseAttributesState(logic, schema);
                state.RestoreFull(new PropertySnapshot(record.Fields));
                if (state.Score != firstCount + secondCount ||
                    state.Details?.Label != label ||
                    !state.Tags.SequenceEqual([first, second]) ||
                    state.Counters.Count != 2 ||
                    state.Counters[first] != firstCount ||
                    state.Counters[second] != secondCount)
                {
                    throw new Exception($"版本 {version} 的总分、最近调整项、标签顺序或分项计数不符。");
                }

                return Task.CompletedTask;
            }, token);
        }
    }
}
