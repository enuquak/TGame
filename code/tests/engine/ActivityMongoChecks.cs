using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf.WellKnownTypes;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame;
using TGame.Business;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Logic;
using YamlDotNet.Serialization;

internal static class ActivityMongoChecks
{
    internal static async Task RunAsync(TestServices services, string mongod, CancellationToken stop)
    {
        var temp = Directory.CreateTempSubdirectory("tgame-rank-");
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var info = new ProcessStartInfo(mongod) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var option in new[] { "--dbpath", temp.FullName, "--bind_ip", "127.0.0.1", "--port",
            number.ToString(CultureInfo.InvariantCulture), "--setParameter", "diagnosticDataCollectionEnabled=false", "--logpath", Path.Combine(temp.FullName, "mongo.log") })
        {
            info.ArgumentList.Add(option);
        }

        using var process = Process.Start(info) ?? throw new IOException("Could not start isolated mongod.");
        var secretKey = "TGAME_RANK_CHECK_" + Guid.NewGuid().ToString("N");
        try
        {
            var endpoint = "127.0.0.1:" + number;
            using var bootstrap = new MongoClient("mongodb://" + endpoint + "/?serverSelectionTimeoutMS=5000");
            var db = bootstrap.GetDatabase("rank_check");
            var password = Guid.NewGuid().ToString("N");
            await db.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "createUser", "rank_test" }, { "pwd", password },
                { "roles", new BsonArray { new BsonDocument { { "role", "readWrite" }, { "db", db.DatabaseNamespace.DatabaseName } } } }
            }, cancellationToken: stop);
            Environment.SetEnvironmentVariable(secretKey, password);
            var document = ConfigurationFixture.CreateDocument();
            document["items"] = new { fish = "鲜鱼", wood = "原木" };
            document["mongo"] = new { endpoint, databaseName = db.DatabaseNamespace.DatabaseName,
                authenticationDatabase = db.DatabaseNamespace.DatabaseName, userName = "rank_test",
                serverSelectionTimeoutSeconds = 3, passwordVariables = new { dbmgr = secretKey } };
            var end = DateTimeOffset.UtcNow.AddSeconds(6);
            object Rules(int rate, int quantity) => new { gather = new { trial = new { name = "采集试验", itemId = "fish",
                startUtc = Stamp(end.AddMinutes(-1)), endUtc = Stamp(end), pointsPerUnit = rate,
                rewards = new[] { new { throughRank = 1, itemId = "wood", quantity } } } } };
            document["activities"] = Rules(10, 5);
            var path = Path.Combine(temp.FullName, "test.yaml");
            File.WriteAllText(path, new SerializerBuilder().Build().Serialize(document));
            var original = new ServerConfiguration(path);
            document["activities"] = Rules(99, 88);
            File.WriteAllText(path, new SerializerBuilder().Build().Serialize(document));
            await CheckAsync(services, original, new ServerConfiguration(path), end, db, stop);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretKey, null);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync();
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    temp.Delete(recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 5)
                {
                    await Task.Delay(100);
                }
            }
        }
    }

    private static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static async Task CheckAsync(TestServices services, ServerConfiguration config,
        ServerConfiguration changed, DateTimeOffset end, IMongoDatabase db, CancellationToken stop)
    {
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var options = new EntityStorageOptions();
        using var archive = new MongoEntityArchiveStore(config, options, new PhysicalTimeSource());
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(),
            new EntityPersistence(logic, services.Ids, archive), services.Ids);
        var methods = new EntityMethods();
        InventoryProtocol.Bind(methods, config);
        var calls = new EntityDispatcher(logic, entities, methods, services.Log);
        var a = await players.CreateAsync(stop);
        var b = await players.CreateAsync(stop);
        var c = await players.CreateAsync(stop);
        Task<SettlementReceipt> Harvest(Player p, string id, int quantity) => calls.CallAsync<SettlementReceipt>(p.Id,
            new ApplyResourceSettlement { BaseId = p.Id, ItemId = "fish", Quantity = quantity, SettlementId = id }, stop);
        Task<ActivityPage> Read(MongoAccountStore store, string cursor = "", int limit = 10) => store.RanksAsync(new StoredActivity
        {
            Owner = a.Id, Query = new ActivityQuery { Season = "gather/trial", Limit = limit, Cursor = cursor }
        }, stop);

        string liveCursor;
        using (var live = new MongoAccountStore(config, options))
        {
            await live.MaintainPeriodsAsync(stop);
            await Harvest(b, "first", 2);
            await Harvest(a, "second", 2);
            await Harvest(a, "second", 2);
            await Harvest(c, "third", 1);
            var first = await Read(live, limit: 1);
            if (first.Rows.Single().Player != b.Id || first.Mine.Rank != 2 || first.Mine.Score != "20" || first.NextCursor.Length == 0)
            {
                throw new Exception("同分顺序、重投积分或本人名次错误。");
            }
            await Harvest(c, "fourth", 3);
            liveCursor = first.NextCursor;
            var next = await Read(live, liveCursor);
            if (!next.Rows.Select(r => r.Player).SequenceEqual(new[] { a.Id, c.Id }) || next.Rows[1].Score != "10")
            {
                throw new Exception("翻页受新的积分写入影响。");
            }
        }

        // 截止时没有维护进程；恢复后从已确认的存档事实补齐最后一笔并封榜。
        var wait = end.AddMilliseconds(30) - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, stop);
        }
        using var resumed = new MongoAccountStore(changed, options);
        await Harvest(a, "second", 2);
        await Harvest(a, "outside", 100);
        try
        {
            await Read(resumed, liveCursor);
            throw new Exception("封榜后仍然可以读取旧的活动榜页。");
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.FailedPrecondition)
        {
        }
        var final = await Read(resumed);
        if (!final.Frozen || !final.Rows.Select(r => r.Player).SequenceEqual(new[] { c.Id, b.Id, a.Id }) ||
            final.Rows[0].Score != "40" || final.Mine.Score != "20" || final.Mine.Rank != 3)
        {
            throw new Exception("恢复封榜未使用正确的截止位置。");
        }

        await resumed.MaintainPeriodsAsync(stop);
        var mailId = "activity/gather/trial/" + c.Id;
        Task<MailboxResult> Mail(MongoAccountStore store, MailOperation op, bool confirm = false) =>
            store.MailAsync(new StoredMailboxRequest
            {
                Owner = c.Id, Command = new MailCommand { Operation = op, MailId = op == MailOperation.List ? "" : mailId },
                ConfirmClaim = confirm
            }, stop);
        var gift = (await Mail(resumed, MailOperation.Claim)).Letters.Single();
        if (gift.Id != mailId || gift.ItemId != "wood" || gift.Quantity != 5)
        {
            throw new Exception("榜首附件与冻结规则不一致。");
        }
        await logic.InvokeAsync(() => c.GrantMailAsync(gift, config, stop), stop);
        await logic.InvokeAsync(() => c.GrantMailAsync(gift, config, stop), stop);
        await Mail(resumed, MailOperation.Claim, true);

        // 在隔离库重建“邮件已写入，投递确认尚未保存”的持久状态。
        var prefix = options.CharacterCollectionName + "_activity_";
        await db.GetCollection<BsonDocument>(prefix + "final").UpdateOneAsync(new BsonDocument("player", c.Id),
            Builders<BsonDocument>.Update.Set("sent", false), cancellationToken: stop);
        await db.GetCollection<BsonDocument>(prefix + "periods").UpdateOneAsync(new BsonDocument("_id", "gather/trial"),
            Builders<BsonDocument>.Update.Set("awarded", false), cancellationToken: stop);
        using var recovery = new MongoAccountStore(changed, options);
        await recovery.MaintainPeriodsAsync(stop);
        var letters = await Mail(recovery, MailOperation.List);
        var bag = await calls.CallAsync<InventorySnapshot>(c.Id, new GetInventory { OwnerBaseId = c.Id }, stop);
        var board = await Read(recovery);
        if (letters.Letters.Count != 1 ||
            !letters.Letters[0].Claimed ||
            bag.Items.Single(i => i.ItemId == "wood").Quantity != 5 ||
            board.Rows[0].Reward != RankReward.Mailed ||
            board.Mine.Reward != RankReward.NoReward)
        {
            throw new Exception("邮件确认丢失后的补发改变了领取状态、数量或排名。");
        }

        var topology = TestNodes.LoadConfiguration();
        var gate = services.CreateNode(new ServerProcess(ProcessType.GateSvr, 1), topology);
        var host = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), topology);
        var database = services.CreateNode(new ServerProcess(ProcessType.DBMgrSvr, 1), topology);
        players.BindGate(host, calls, calls, config, new ConfiguredSceneChecks.MemoryDirectory(), methods);
        RegistrationServices.BindStorage(database, recovery);
        await using var toBase = new MemoryPeerConnection(gate, 1, host, 2, services.Ids.GenId(), stop);
        await using var toDatabase = new MemoryPeerConnection(host, 2, database, 3, services.Ids.GenId(), stop);
        while (!gate.ConnectedPeers(ProcessType.BaseSvr).Any() || !host.ConnectedPeers(ProcessType.DBMgrSvr).Any())
        {
            await Task.Delay(5, stop);
        }

        var control = new PlayerControl
        {
            SessionId = Guid.NewGuid().ToString("N"), PlayerId = c.Id,
            SoulId = await logic.InvokeAsync(() => Task.FromResult(c.SoulId), stop)
        };
        await gate.CallPeerAsync<Empty>(host.Name, new ClaimGatePlayer { Control = control }, stop);
        var query = new GateActivity { Control = control, Query = new ActivityQuery { Season = "gather/trial" } };
        var owned = await gate.CallPeerAsync<ActivityPage>(host.Name, query, stop);
        if (owned.Owner != c.Id || owned.Mine.Reward != RankReward.Mailed || owned.Mine.Rank != 1)
        {
            throw new Exception("Gate、Base、DBMgr 实际路由没有返回所控角色的结榜结果。");
        }
        control.SessionId = Guid.NewGuid().ToString("N");
        try
        {
            await gate.CallPeerAsync<ActivityPage>(host.Name, query, stop);
            throw new Exception("未绑定的会话可以读取角色活动。");
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.PermissionDenied)
        {
        }
    }
}
