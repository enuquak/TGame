using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using org.apache.zookeeper;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using YamlDotNet.Serialization;

internal static partial class ActivityMongoChecks
{
    private const string PhysicalSeason = "gather/physical";
    private const string FirstSeason = "gather/first";
    private const string SkippedSeason = "gather/skipped";
    private const string NextSeason = "gather/next";
    private const string HeldSettlement = "confirmed-next-season";

    private static async Task CheckServerTimeAsync(TestServices services, Dictionary<string, object> document,
        string path, IMongoDatabase db, ushort port, CancellationToken stop)
    {
        var root = "/time07-" + Guid.NewGuid().ToString("N");
        var zk = (Dictionary<string, object>)document[ZooKeeperOptions.SectionName];
        zk["endpoint"] = $"127.0.0.1:{port}";
        zk["discoveryRoot"] = root;
        zk["workerRootPath"] = root + "/workers";

        var start = DateTimeOffset.UtcNow.AddDays(1);
        object Season(int hour, int rate, int prize) => new
        {
            name = "采集试验", itemId = "fish", pointsPerUnit = rate,
            startUtc = Stamp(start.AddHours(hour)), endUtc = Stamp(start.AddHours(hour + 1)),
            rewards = new[] { new { throughRank = 1, itemId = "wood", quantity = prize } }
        };
        document["activities"] = new { gather = new
        {
            physical = Season(-24, 1, 1), first = Season(0, 10, 5), skipped = Season(2, 10, 5), next = Season(4, 7, 3)
        } };
        File.WriteAllText(path, new SerializerBuilder().Build().Serialize(document));

        var config = new ServerConfiguration(path);
        var options = config.ZooKeeperOptions;
        var cleanup = new ZooKeeper(options.Endpoint, options.SessionTimeoutMilliseconds, new ZooKeeperSession());
        try
        {
            await using var gm = new ZooKeeperProxy(options, services.Log);
            await gm.InitializeAsync(stop);
            await gm.ClaimProcessAsync(ProcessType.GMSvr, stop);
            await CheckHarvestWindowsAsync(services, config, gm, path, db, start, stop);
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (await cleanup.existsAsync(root).WaitAsync(timeout.Token) is not null)
                {
                    await ZKUtil.deleteRecursiveAsync(cleanup, root).WaitAsync(timeout.Token);
                }
            }
            finally
            {
                await cleanup.closeAsync();
            }
        }
    }

    private static async Task CheckHarvestWindowsAsync(TestServices services, ServerConfiguration config,
        ZooKeeperProxy gm, string path, IMongoDatabase db, DateTimeOffset start, CancellationToken stop)
    {
        await using var logic = new LogicThread(config);
        logic.Start();
        var options = new EntityStorageOptions();
        await using var reader = new ZooKeeperProxy(config.ZooKeeperOptions, services.Log);
        await reader.InitializeAsync(stop);
        await reader.ClaimProcessAsync(ProcessType.DBMgrSvr, stop);
        await reader.InitializeServerClockAsync(new ServerClock(), stop);
        var serverTime = new ObservedTimeSource(reader);
        var delayed = new HarvestCommandGate(db, options.CollectionName);
        using var archive = new MongoEntityArchiveStore(serverTime, options.CollectionName, delayed.ExecuteAsync);
        using var recovered = new MongoAccountStore(config, options, serverTime);
        var (players, _, calls) = CreatePlayers(services, config, logic, archive);
        var a = await players.CreateAsync(stop);
        var b = await players.CreateAsync(stop);
        var archives = db.GetCollection<BsonDocument>(options.CollectionName);
        var physical = config.Activities.Single(p => p.Key == PhysicalSeason);
        var firstPeriod = config.Activities.Single(p => p.Key == FirstSeason);
        var nextPeriod = config.Activities.Single(p => p.Key == NextSeason);
        var retryTarget = start.AddHours(4).AddMinutes(15);
        Task<SettlementReceipt> Harvest(Player p, string id, int quantity) => HarvestAsync(calls, p, id, quantity, stop);

        await gm.ManageServerClockAsync(start.AddHours(-1), stop);
        await Harvest(a, "before-open", 100);
        await gm.ManageServerClockAsync(start.AddMinutes(59), stop);
        await Harvest(a, "first-point", 1);
        await Harvest(b, "reached-two", 2);
        await Harvest(a, "tied-at-two", 1);

        await CheckFactAsync(b.Id, "reached-two", 2, firstPeriod);
        var scores = db.GetCollection<BsonDocument>(options.CharacterCollectionName + "_activity_scores");
        if (await scores.Find(FilterDefinition<BsonDocument>.Empty).AnyAsync(stop))
        {
            throw new Exception("首次投影前应只有已确认的存档事实。");
        }

        // 真实服务器采样发生时，Mongo 中必须已经能查到该玩家的在途登记。
        var mail = db.GetCollection<BsonDocument>(options.CharacterCollectionName + EntityStorageOptions.MailCollectionSuffix);
        var pending = Builders<BsonDocument>.Filter.Eq("_id", a.Id) &
            Builders<BsonDocument>.Filter.Exists(MongoEntityArchiveStore.PendingHarvest);
        if (await archives.Find(pending).AnyAsync(stop))
        {
            throw new Exception("新回执尚未提交，玩家仍有前一次存档的在途登记。");
        }
        bool registeredAtSample = false;
        serverTime.BeforeNextRead = async token =>
        {
            registeredAtSample = await archives.Find(pending).AnyAsync(token);
        };
        var inFlight = Harvest(a, HeldSettlement, 4);
        try
        {
            await WaitForPauseAsync(delayed.Sampled.Task, inFlight, stop);
            var candidate = await delayed.Sampled.Task;
            if (!registeredAtSample || candidate != serverTime.LastSample || !firstPeriod.Contains(candidate))
            {
                throw new Exception("主 CAS 暂停时必须持有在途登记后取得的首期 gameAt。");
            }

            await gm.ManageServerClockAsync(start.AddHours(3).AddMinutes(30), stop);
            await FreezeFromBothProcessesAsync(serverTime, recovered, path, mail, $"activity/{FirstSeason}/{b.Id}", stop);

            var sealedHead = await archives.Find(pending).SingleAsync(stop);
            var floor = sealedHead[MongoEntityArchiveStore.FloorHarvest].AsBsonDateTime.MillisecondsSinceEpoch;
            if (floor < firstPeriod.End)
            {
                throw new Exception("两个结榜请求完成后，在途玩家的 activityFloor 仍早于首期截止。");
            }
            if (await mail.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: stop) != 1)
            {
                throw new Exception("两个维护进程结榜后，隔离库中应当只有首期榜首的一封邮件。");
            }
            await CheckRanksAsync(recovered, a.Id, PhysicalSeason, ActivityPhase.Closed, stop);
            await CheckRanksAsync(recovered, a.Id, FirstSeason, ActivityPhase.Closed, stop, (b.Id, "20"), (a.Id, "20"));
            await CheckRanksAsync(recovered, a.Id, SkippedSeason, ActivityPhase.Closed, stop);
            await CheckRanksAsync(recovered, a.Id, NextSeason, ActivityPhase.Upcoming, stop);
            await gm.ManageServerClockAsync(start.AddHours(4).AddMinutes(1), stop);
            await CheckRanksAsync(recovered, a.Id, NextSeason, ActivityPhase.Open, stop);
            // 将权威时间与刚刚投影的下期水位拉开，能区分重新采样和直接写入 activityFloor。
            await gm.ManageServerClockAsync(retryTarget, stop);
        }
        finally
        {
            delayed.Release.TrySetResult();
            await inFlight;
        }
        if (!delayed.OldSampleRejected || await archives.Find(pending).AnyAsync(stop))
        {
            throw new Exception("首期样本的实际 Mongo CAS 必须未匹配，成功重试后须清除在途登记。");
        }
        var committed = await CheckFactAsync(a.Id, HeldSettlement, 4, nextPeriod);
        if (committed != serverTime.LastSample || committed < retryTarget.ToUnixTimeMilliseconds())
        {
            throw new Exception("重试回执的 gameAt 必须等于放行后重新向 ZK 取得的样本。");
        }
        await Harvest(b, "next-only", 1);
        await gm.ManageServerClockAsync(start.AddHours(4).AddMinutes(30), stop);
        await CheckRanksAsync(recovered, a.Id, NextSeason, ActivityPhase.Open, stop, (a.Id, "28"), (b.Id, "7"));

        var firstMail = (await MailboxAsync(recovered, b.Id, stop)).Letters.Single();
        if (firstMail.Id != $"activity/{FirstSeason}/{b.Id}" || firstMail.ItemId != "wood" || firstMail.Quantity != 5)
        {
            throw new Exception("首期同分先达者的奖励邮件错误。");
        }
        await recovered.MailAsync(new StoredMailboxRequest
        {
            Owner = b.Id, Command = new MailCommand { Operation = MailOperation.Read, MailId = firstMail.Id }
        }, stop);
        await ClearDeliveryConfirmationAsync(db, options, FirstSeason, b.Id, stop);

        // 新一期暂时无法取时，首期仍能补确认原邮件、读取已冻结的最终名次。
        static Task ClockUnavailable(CancellationToken _) => Task.FromException(new IOException("模拟集群取时暂不可用。"));
        serverTime.BeforeNextRead = ClockUnavailable;
        await MongoArchiveChecks.ExpectErrorAsync(() => recovered.MaintainPeriodsAsync(stop), Grpc.Core.StatusCode.Unavailable);
        serverTime.BeforeNextRead = ClockUnavailable;
        var closed = await CheckRanksAsync(recovered, a.Id, FirstSeason, ActivityPhase.Closed, stop, (b.Id, "20"), (a.Id, "20"));
        if (closed.Rows[0].Reward != RankReward.Mailed)
        {
            throw new Exception("已冻结榜期的邮件确认应可独立于服务器取时恢复。");
        }

        var beforeClose = start.AddHours(4).AddMinutes(45);
        await gm.ManageServerClockAsync(beforeClose, stop);
        await WaitForBackgroundMailAsync(path, mail, $"activity/{NextSeason}/{a.Id}", stop, async token =>
        {
            var periods = db.GetCollection<BsonDocument>(options.CharacterCollectionName + "_activity_periods");
            var open = new BsonDocument { { "_id", NextSeason }, { "frozen", false },
                { "until", new BsonDocument("$gte", new BsonDateTime(beforeClose.UtcDateTime)) } };
            // 等到子进程实际处理了开放中的下一期，再由 GM 跨过截止点。
            while (!await periods.Find(open).AnyAsync(token))
            {
                await Task.Delay(25, token);
            }
            await gm.ManageServerClockAsync(start.AddHours(6), token);
        });
        await recovered.MaintainPeriodsAsync(stop);
        await recovered.MaintainPeriodsAsync(stop);
        var first = await CheckRanksAsync(recovered, a.Id, FirstSeason, ActivityPhase.Closed, stop, (b.Id, "20"), (a.Id, "20"));
        await CheckRanksAsync(recovered, a.Id, NextSeason, ActivityPhase.Closed, stop, (a.Id, "28"), (b.Id, "7"));
        var kept = (await MailboxAsync(recovered, b.Id, stop)).Letters.Single();
        var next = (await MailboxAsync(recovered, a.Id, stop)).Letters.Single();
        if (first.Rows[0].Reward != RankReward.Mailed ||
            kept.Id != firstMail.Id ||
            !kept.HasRead ||
            next.Id != $"activity/{NextSeason}/{a.Id}" ||
            next.ItemId != "wood" ||
            next.Quantity != 3 ||
            await mail.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: stop) != 2)
        {
            throw new Exception("重启并重复维护后，两期各应只有一封对应奖励，原邮件保留已读状态。");
        }

        async Task<long> CheckFactAsync(string player, string settlement, int quantity, HarvestPeriod gamePeriod)
        {
            var head = await archives.Find(new BsonDocument("_id", player)).SingleAsync(stop);
            var facts = head[MongoEntityArchiveStore.HarvestFacts].AsBsonDocument.Values;
            var fact = facts.Single(f => f["id"] == settlement);
            var at = fact["at"].AsBsonDateTime.MillisecondsSinceEpoch;
            var gameAt = fact["gameAt"].AsBsonDateTime.MillisecondsSinceEpoch;
            if (fact["quantity"].ToInt64() != quantity || !physical.Contains(at) || !gamePeriod.Contains(gameAt))
            {
                throw new Exception($"{settlement} 的 at={at} 应属 {physical.Key}，gameAt={gameAt} 应属 {gamePeriod.Key}。");
            }
            return gameAt;
        }
    }

    private static async Task<ActivityPage> CheckRanksAsync(MongoAccountStore store, string owner, string season, ActivityPhase phase,
        CancellationToken stop, params (string Player, string Score)[] expected)
    {
        var page = await store.RanksAsync(new StoredActivity { Owner = owner, Query = new ActivityQuery { Season = season } }, stop);
        var actualPhase = page.Seasons.Single(p => p.Key == season).Phase;
        var ranks = expected.Select((r, i) => ((long)i + 1, r.Player, r.Score)).ToArray();
        var actual = page.Rows.Select(r => (r.Rank, r.Player, r.Score)).ToArray();
        if (actualPhase != phase ||
            page.Frozen != (phase == ActivityPhase.Closed) ||
            !actual.SequenceEqual(ranks))
        {
            throw new Exception($"{season} 预期 {phase} [{string.Join(", ", ranks)}]，实际 {actualPhase} [{string.Join(", ", actual)}]。");
        }
        return page;
    }

    private static Task<MailboxResult> MailboxAsync(MongoAccountStore store, string owner, CancellationToken stop) =>
        store.MailAsync(new StoredMailboxRequest { Owner = owner, Command = new MailCommand { Operation = MailOperation.List } }, stop);

    private static async Task FreezeFromBothProcessesAsync(ObservedTimeSource time, MongoAccountStore store,
        string path, IMongoCollection<BsonDocument> mail, string id, CancellationToken stop)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 父进程已经读取未冻结的期号。子进程先封榜寄信，随后父进程用原快照完成竞争的 Freeze。
        time.BeforeNextRead = async token =>
        {
            entered.SetResult();
            await resume.Task.WaitAsync(token);
        };
        var competing = store.MaintainPeriodsAsync(stop);
        try
        {
            await WaitForPauseAsync(entered.Task, competing, stop);
            await WaitForBackgroundMailAsync(path, mail, id, stop);
        }
        finally
        {
            resume.TrySetResult();
            await competing;
        }
    }

    private static async Task WaitForPauseAsync(Task paused, Task operation, CancellationToken stop)
    {
        var first = await Task.WhenAny(paused, operation).WaitAsync(stop);
        await first;
        if (first == operation)
        {
            throw new Exception("操作在预定的采样或 CAS 暂停点之前结束。");
        }
    }

    private static async Task WaitForBackgroundMailAsync(string path, IMongoCollection<BsonDocument> mail, string id,
        CancellationToken stop, Func<CancellationToken, Task>? whileRunning = null)
    {
        var letter = mail.Find(new BsonDocument("_id", id));
        if (await letter.AnyAsync(stop))
        {
            throw new Exception($"后台启动前邮件 {id} 已经存在。");
        }

        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(ActivityMongoChecks).Assembly.Location);
        start.ArgumentList.Add("--activity-server-time");
        start.ArgumentList.Add("--reward-worker");
        start.ArgumentList.Add(path);
        using var worker = Process.Start(start) ?? throw new IOException("无法启动独立发奖进程。");
        var error = worker.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (whileRunning is not null)
            {
                await whileRunning(deadline.Token);
            }
            while (!await letter.AnyAsync(deadline.Token))
            {
                if (worker.HasExited)
                {
                    throw new Exception($"邮件 {id} 入库前维护进程已退出 ({worker.ExitCode})。{await error}");
                }
                await Task.Delay(40, deadline.Token);
            }
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(stop);
            if (worker.ExitCode != 0)
            {
                throw new Exception($"独立维护进程退出码 {worker.ExitCode}。{await error}");
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            throw new TimeoutException($"无榜单或邮箱查询时，Mongo 在 10 秒内未收到后台邮件 {id}。");
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync();
            }
        }
    }

    internal static async Task RunRewardWorkerAsync(string path, GameLog log, CancellationToken stop)
    {
        var config = new ServerConfiguration(path);
        var clock = new ServerClock();
        await using var reader = new ZooKeeperProxy(config.ZooKeeperOptions, log);
        await reader.InitializeAsync(stop);
        await reader.ClaimProcessAsync(ProcessType.DBMgrSvr, stop);
        await reader.InitializeServerClockAsync(clock, stop);
        using var store = new MongoAccountStore(config, new EntityStorageOptions(), reader);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var watch = reader.WatchServerClockAsync(clock, run.Token);
        var maintenance = ActivityMaintenance.RunAsync(store, log, reader.Process.Role, clock, run.Token);
        try
        {
            var shutdown = Console.In.ReadLineAsync(stop).AsTask();
            var finished = await Task.WhenAny(maintenance, watch, shutdown);
            await finished;
        }
        finally
        {
            run.Cancel();
            try
            {
                await Task.WhenAll(maintenance, watch);
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
            }
        }
    }

    private sealed class ObservedTimeSource(IServerTimeSource authority) : IServerTimeSource
    {
        internal Func<CancellationToken, Task>? BeforeNextRead;
        internal long LastSample { get; private set; }

        public async Task<long> ReadServerUnixMsAsync(CancellationToken stop)
        {
            var observe = Interlocked.Exchange(ref BeforeNextRead, null);
            if (observe is not null)
            {
                await observe(stop);
            }
            var sample = await authority.ReadServerUnixMsAsync(stop);
            LastSample = sample;
            return sample;
        }
    }

    private sealed class HarvestCommandGate(IMongoDatabase db, string collection)
    {
        internal bool OldSampleRejected { get; private set; }
        internal TaskCompletionSource<long> Sampled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task<BsonDocument> ExecuteAsync(BsonDocument command, CancellationToken stop)
        {
            var gameAt = HeldGameAt(command);
            bool held = gameAt is not null && Sampled.TrySetResult(gameAt.MillisecondsSinceEpoch);
            if (held)
            {
                await Release.Task.WaitAsync(stop);
            }

            var reply = await db.RunCommandAsync<BsonDocument>(command, cancellationToken: stop);
            if (held)
            {
                OldSampleRejected = reply["value"].IsBsonNull;
            }
            return reply;
        }

        private BsonDateTime? HeldGameAt(BsonDocument command)
        {
            if (command.GetValue("findAndModify", "") != collection)
            {
                return null;
            }
            var update = command["update"].AsBsonDocument;
            if (update.GetValue("$currentDate", BsonNull.Value) is not BsonDocument dates)
            {
                return null;
            }

            const string suffix = ".at";
            var set = update["$set"].AsBsonDocument;
            foreach (var key in dates.Names)
            {
                if (!key.StartsWith(MongoEntityArchiveStore.HarvestFacts + ".", StringComparison.Ordinal) ||
                    !key.EndsWith(suffix, StringComparison.Ordinal))
                {
                    continue;
                }
                var prefix = key[..^suffix.Length];
                if (set.GetValue(prefix + ".id", "") == HeldSettlement)
                {
                    return set[prefix + "." + MongoEntityArchiveStore.HarvestGameAt].AsBsonDateTime;
                }
            }
            return null;
        }
    }
}
