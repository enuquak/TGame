using Grpc.Core;
using MongoDB.Bson;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class FarmChecks
{
    private static async Task CheckFairAsync(ServerConfiguration config, Clock clock, FailedWrite writes,
        LogicThread logic, PlayerService players, EntityManager entities, Player first, MongoEntityArchiveStore store,
        Func<BsonDocument, CancellationToken, Task<BsonDocument>> execute, MongoAccountStore? mailbox, GameLog log, CancellationToken stop)
    {
        var farm = config.Farm!;
        var fair = farm.Fair ?? throw new Exception("示例河湾未加载丰收集市。");
        clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(6 * farm.DayMilliseconds);
        var second = await players.CreateAsync(stop);
        var read = new FairCommand { Action = "read" };
        var loseReply = false;
        async Task<FairBoard> Board(FairBoardCommand cmd)
        {
            var result = await store.FairBoardAsync(cmd, config, clock, stop);
            if (loseReply && cmd.Item.Length > 0)
            {
                loseReply = false;
                throw new RpcException(new Status(StatusCode.Unavailable, "展品已登记但回执丢失"));
            }
            return result;
        }
        Task<FairResult> Visit(Player player, FairCommand cmd) => logic.InvokeAsync(() =>
            player.UseFairAsync(new PlayerFairCommand { Owner = player.Id, Command = cmd }, config, clock, Board, stop), stop);
        async Task Supply(Player player, string item)
        {
            await logic.InvokeAsync(() => player.ApplyMarketAsync(new MarketAsset
            {
                Owner = player.Id, Item = item, Delta = 2, Receipt = item
            }, stop), stop);
        }
        await Supply(first, "radish");
        await Supply(second, "bean_omelet");
        var open = await Visit(first, read);
        FairCommand Show(string item) => new() { Action = "show", Item = item, Day = open.Day, RequestId = item };
        var radish = Show("radish");
        writes.Reject = true;
        await Refused(() => Visit(first, radish), StatusCode.Unavailable);
        loseReply = true;
        await Refused(() => Visit(first, radish), StatusCode.Unavailable);
        var firstId = first.Id;
        await entities.DestroyAsync(firstId, stop);
        first = await players.LoadAsync(firstId, stop);
        await Visit(first, radish);
        var exhibit = await Visit(first, radish);
        var spectator = await Visit(second, read);
        if (spectator.Board.Entries.Single().Owner != first.Id || exhibit.Items.Single(i => i.Id == "radish").Stock != 1)
        {
            throw new Exception("另一位角色看不到展品或重试重复扣除了萝卜。");
        }
        var shown = await Visit(second, Show("bean_omelet"));
        if (shown.Board.Entries.Count != 2 || shown.Board.Entries[0].Owner != second.Id)
        {
            throw new Exception("集市排序未反映两名参展者的真实展品。");
        }
        var secondId = second.Id;
        await entities.DestroyAsync(firstId, stop);
        await entities.DestroyAsync(secondId, stop);
        var gameClock = new ServerClock(clock);
        var prizes = new Dictionary<string, GameLetter>();
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Deliver(string owner, GameLetter letter, CancellationToken token)
        {
            if (mailbox != null)
            {
                await mailbox.DeliverFairPrizeAsync(owner, letter, token);
            }
            lock (prizes)
            {
                prizes.TryAdd(letter.Id, letter);
            }
            if (interrupted.TrySetResult())
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "首封奖邮件已落盘，确认丢失。"));
            }
        }
        Task Maintain(CancellationToken token) => store.MaintainFairsAsync(gameClock, Deliver, token);
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            var worker = ActivityMaintenance.RunAsync(Maintain, log, "DBMgrSvr", gameClock, lifetime.Token);
            try
            {
                gameClock.ApplyOffset(TimeSpan.FromSeconds(farm.DaySeconds * fair.CycleDays * 5L));
                await Task.WhenAny(worker, interrupted.Task).WaitAsync(stop);
                if (worker.IsCompleted)
                {
                    await worker;
                    throw new Exception("集市调度提前退出。");
                }
            }
            finally
            {
                lifetime.Cancel();
                try
                {
                    await worker;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                }
            }
        }
        // 两个角色仍离线，重建存储适配器；首次补投和竞争扫描共用同一封信的主键。
        using var reopened = new MongoEntityArchiveStore(new PhysicalTimeSource(), config.EntityStorage!.CollectionName, execute);
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            reopened.MaintainFairsAsync(gameClock, Deliver, stop)));
        var persisted = await execute(new BsonDocument
        {
            { "find", config.EntityStorage.CollectionName },
            { "filter", new BsonDocument("_id", new BsonRegularExpression("^harvest-fair/")) }
        }, stop);
        var rows = persisted["cursor"]["firstBatch"].AsBsonArray;
        if (rows.Count != 1 || !FairBoard.Parser.ParseFrom(rows.Single()["board"].AsByteArray).Frozen ||
            prizes.Count != 2)
        {
            throw new Exception("离线封榜、跳过空届或唯一邮件数量错误。");
        }
        async Task<GameLetter> CheckMail(string owner, int amount)
        {
            var id = $"harvest-fair/{open.Board.StartAt}/{owner}";
            var found = prizes[id];
            if (mailbox != null)
            {
                var page = await mailbox.MailAsync(new StoredMailboxRequest
                {
                    Owner = owner, Command = new MailCommand { Operation = MailOperation.List }
                }, stop);
                found = page.Letters.Single(m => m.Id.StartsWith("harvest-fair/"));
            }
            if (found.Id != id || found.Claimed || found.ItemId != config.MarketCurrency || found.Quantity != amount)
            {
                throw new Exception("离线奖励的归属、数量或领取状态错误。");
            }
            return found;
        }
        await CheckMail(firstId, fair.EntryPrize);
        var winnerMail = await CheckMail(secondId, fair.FirstPrize);
        clock.Now = gameClock.GetUtcNow();
        first = await players.LoadAsync(firstId, stop);
        second = await players.LoadAsync(secondId, stop);
        var history = new FairCommand { Action = "read", History = open.Board.StartAt };
        var winner = await Visit(second, history);
        var runner = await Visit(first, history);
        if (winner.Coins != 0 || runner.Coins != 0)
        {
            throw new Exception("读取展台直接加了奖励币。");
        }
        for (int i = 0; i < 2; i++)
        {
            await logic.InvokeAsync(() => second.GrantMailAsync(winnerMail, config, stop), stop);
        }
        if (mailbox != null)
        {
            var claim = await mailbox.MailAsync(new StoredMailboxRequest
            {
                Owner = secondId, ConfirmClaim = true,
                Command = new MailCommand { Operation = MailOperation.Claim, MailId = winnerMail.Id }
            }, stop);
            if (!claim.Letters.Single().Claimed)
            {
                throw new Exception("收件箱没有保存附件领取回执。");
            }
            await reopened.MaintainFairsAsync(gameClock, Deliver, stop);
            var page = await mailbox.MailAsync(new StoredMailboxRequest
            {
                Owner = secondId, Command = new MailCommand { Operation = MailOperation.List }
            }, stop);
            if (!page.Letters.Single(m => m.Id == winnerMail.Id).Claimed)
            {
                throw new Exception("重试后已经领取的附件重新变成可领取。");
            }
        }
        if ((await Visit(second, history)).Coins != fair.FirstPrize)
        {
            throw new Exception("重复领取同一封信应只增加一次余额。");
        }
        await Refused(() => Visit(first, Show("river_perch")), StatusCode.FailedPrecondition);
        await CheckFairDeadlineRaceAsync();
        await CheckLegacyPayoutAsync();

        async Task CheckLegacyPayoutAsync()
        {
            // 还原旧版已公示、仅第一位角色曾打开过展台的存档。
            var collection = config.EntityStorage!.CollectionName;
            Task<BsonDocument> Update(string key, BsonDocument change) => execute(new BsonDocument
            {
                { "findAndModify", collection }, { "query", new BsonDocument("_id", key) }, { "update", change }
            }, stop);
            await Update($"harvest-fair/{open.Board.StartAt}", new BsonDocument("$unset", new BsonDocument("fairDueAt", 1)));
            foreach (var owner in new[] { firstId, secondId })
            {
                var legacy = new Dictionary<int, object>
                {
                    [TGame.Business.Properties.SavedFairEntry.StartAtFieldNumber] = open.Board.StartAt,
                    [TGame.Business.Properties.SavedFairEntry.PaidFieldNumber] = owner == firstId
                };
                var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(legacy);
                var entry = TGame.Business.Properties.PlayerAttributes.FairEntryFieldNumber;
                var cutoff = TGame.Business.Properties.PlayerAttributes.FairLegacyPaidThroughFieldNumber;
                await Update(owner, new BsonDocument
                {
                    { "$unset", new BsonDocument($"fields.{cutoff}", 1) },
                    { "$set", new BsonDocument($"fields.{entry}", new BsonBinaryData(bytes)) }
                });
            }

            var recipients = new List<string>();
            await reopened.MaintainFairsAsync(gameClock, (owner, _, _) =>
            {
                recipients.Add(owner);
                return Task.CompletedTask;
            }, stop);
            if (!recipients.SequenceEqual([secondId]))
            {
                throw new Exception("旧榜迁移应仅补投尚未直接入账的角色。");
            }
        }

        async Task CheckFairDeadlineRaceAsync()
        {
            var commands = new MemoryArchiveCommands();
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pause = 1;
            async Task<BsonDocument> Intercept(BsonDocument command, CancellationToken token)
            {
                if (command.Contains("findAndModify") && Interlocked.Exchange(ref pause, 0) == 1)
                {
                    reached.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
                return await commands.ExecuteAsync(command, token);
            }
            using var ledger = new MongoEntityArchiveStore(new PhysicalTimeSource(), "fair_boundary", Intercept);
            var fresh = await players.CreateAsync(stop);
            await Supply(fresh, "radish");
            Task<FairResult> RaceVisit(FairCommand cmd) => logic.InvokeAsync(() =>
                fresh.UseFairAsync(new PlayerFairCommand { Owner = fresh.Id, Command = cmd }, config, clock,
                    b => ledger.FairBoardAsync(b, config, clock, stop), stop), stop);
            var offer = await RaceVisit(read);
            var command = new FairCommand { Action = "show", Item = "radish", Day = offer.Day, RequestId = "cutoff" };
            var inserting = RaceVisit(command);
            await reached.Task.WaitAsync(stop);
            FairBoard published;
            try
            {
                clock.Now = clock.Now.AddSeconds(farm.DaySeconds * fair.CycleDays * 2L);
                published = await ledger.FairBoardAsync(new FairBoardCommand
                {
                    StartAt = offer.Board.StartAt, Owner = second.Id
                }, config, clock, stop);
            }
            finally
            {
                release.TrySetResult();
            }
            await Refused(() => inserting, StatusCode.FailedPrecondition);
            var recovered = await RaceVisit(new FairCommand { Action = "read" });
            if (!published.Frozen || published.Entries.Count != 0 ||
                recovered.Items.Single(i => i.Id == "radish").Stock != 2 || recovered.Coins != 0)
            {
                throw new Exception("公示后的在途摆展改变了榜单或未退还展品。");
            }
        }
    }
}
