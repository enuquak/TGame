using System.Text.Json.Nodes;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Transport;

record QuestInput(string Source, string Id, string Target, bool MissingReceipt = false);
record QuestRequest(string Version, JsonObject Data, string Quest, QuestInput[] Events);

static class QuestPreview
{
    public static async Task<object> RunAsync(ServerConfiguration config, QuestRequest request)
    {
        if (!config.Quests.ContainsKey(request.Quest) || request.Events is not { Length: > 0 and <= 64 })
        {
            throw new InvalidDataException("请选择任务并提供 1 至 64 条预演事件。");
        }
        await using var runtime = new PreviewRuntime(config);
        await runtime.StartAsync();
        using var log = new GameLog();
        var methods = new EntityMethods();
        InventoryProtocol.Bind(methods, config);
        QuestProtocol.Bind(methods, config);
        var calls = new EntityDispatcher(runtime.Logic, runtime.Entities, methods, log);
        var storage = new EntityPersistence(runtime.Logic, runtime.Ids, new TemporaryArchive());
        var service = new PlayerService(runtime.Logic, runtime.Entities, BusinessPropertySchema.Create(), storage, runtime.Ids);
        var player = await service.CreateAsync();
        var id = player.Id;
        var trace = new List<object>();
        var previewChallenges = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in request.Events)
        {
            QuestEventResult? result = null;
            string? error = null;
            try
            {
                switch (input.Source)
                {
                    case "Gather":
                        if (!input.MissingReceipt)
                        {
                            await calls.CallAsync<SettlementReceipt>(id, new ApplyResourceSettlement
                            {
                                BaseId = id, SettlementId = input.Id, ItemId = input.Target, Quantity = 1
                            });
                        }
                        result = await calls.CallAsync<QuestEventResult>(id, new ConfirmedGather { BaseId = id, SettlementId = input.Id });
                        break;
                    case "Talk":
                        result = await calls.CallAsync<QuestEventResult>(id, new ConfirmedNpcTalk
                        {
                            BaseId = id, NpcId = input.Target, EventId = input.Id
                        });
                        break;
                    case "DungeonCleared":
                        if (!config.Encounters.ContainsKey(input.Target) || string.IsNullOrWhiteSpace(input.Id))
                        {
                            throw new InvalidDataException("通关预演需要已编排的副本和事件标识。");
                        }
                        // 预演只驱动临时 Player。同一输入事件始终关联同一挑战，以验证回执重放。
                        if (!previewChallenges.TryGetValue(input.Id, out var challenge))
                        {
                            challenge = runtime.Ids.GenId();
                            previewChallenges.Add(input.Id, challenge);
                        }
                        result = await calls.CallAsync<QuestEventResult>(id, new ConfirmedDungeonCleared
                        {
                            BaseId = id, DungeonKey = input.Target, SceneId = challenge, EventId = challenge
                        });
                        break;
                    default:
                        throw new InvalidDataException("未知事件来源。");
                }
            }
            catch (RpcException failure)
            {
                error = failure.Status.Detail;
            }
            var snapshot = await calls.CallAsync<QuestSnapshot>(id, new GetQuests { OwnerBaseId = id });
            var row = snapshot.Quests.Single(item => item.QuestId == request.Quest);
            trace.Add(new { input, matched = result?.MatchedSteps.GetValueOrDefault(request.Quest), error,
                row.StepNumber, row.TargetId, row.Count, row.Required, row.Completed });
        }
        return new { trace };
    }

    private sealed class TemporaryArchive : IEntityArchiveStore
    {
        private readonly Dictionary<string, ArchiveRecord> records = [];

        public Task<ArchiveRecord> ReadAsync(ArchiveRead request, CancellationToken stop) =>
            Task.FromResult(records[request.EntityId].Clone());

        public Task<ArchiveAck> WriteAsync(ArchiveWrite request, CancellationToken stop)
        {
            if (!records.TryGetValue(request.EntityId, out var record))
            {
                record = new ArchiveRecord { EntityId = request.EntityId, EntityType = request.EntityType };
                records.Add(request.EntityId, record);
            }
            if (record.Version != request.ExpectedVersion)
            {
                throw new InvalidDataException("预演存档版本冲突。");
            }
            foreach (var (field, value) in request.Fields)
            {
                record.Fields[field] = value;
            }
            foreach (var field in request.Removed)
            {
                record.Fields.Remove(field);
            }
            record.SchemaVersion = request.SchemaVersion;
            return Task.FromResult(new ArchiveAck { Version = ++record.Version });
        }
    }
}
