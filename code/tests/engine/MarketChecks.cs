using System.Collections.Concurrent;
using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class MarketChecks
{
    // 用真实 Player 背包、归档及交易状态机，只把 Mongo 的单文档 CAS 替换为内存 CAS。
    private sealed class Orders : IMarketOrders
    {
        private readonly ConcurrentDictionary<string, Listing> rows = new();
        public Task<Listing> InsertOrReadAsync(Listing row, CancellationToken stop) =>
            Task.FromResult(rows.GetOrAdd(row.Order.Id, row));
        public Task<Listing> ReadOrderAsync(string id, CancellationToken stop) => Task.FromResult(rows[id]);
        public Task<bool> ReplaceAsync(Listing before, Listing after, CancellationToken stop) =>
            Task.FromResult(rows.TryUpdate(before.Order.Id, after, before));
        public Task<List<Listing>> PageAsync(MarketAction action, string owner, string cursor, int limit, CancellationToken stop) =>
            throw new NotSupportedException();
    }

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var currency = config.MarketCurrency!;
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var entities = new EntityManager(logic, services.Ids, new MemoryEntityRouters(new RouterMember(router, true)));
        var mongo = new MemoryArchiveCommands();
        using var store = new MongoEntityArchiveStore(new PhysicalTimeSource(), new EntityStorageOptions().CollectionName, mongo.ExecuteAsync);
        var persistence = new EntityPersistence(logic, services.Ids, store);
        var players = new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids);
        var seller = (await players.CreateAsync(stop)).Id;
        var buyer = (await players.CreateAsync(stop)).Id;
        var other = (await players.CreateAsync(stop)).Id;
        var orders = new Orders();
        var host = new ServerProcess(ProcessType.BaseSvr, 1).Name;
        var lost = false;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<MarketAck> Asset(string _, MarketAsset move, CancellationToken token)
        {
            var ack = await logic.InvokeAsync(async () =>
            {
                var player = (Player)entities.Find(move.Owner)!;
                return await player.ApplyMarketAsync(move, token);
            }, token);
            if (move.Owner == buyer && move.Delta < 0 && move.Item == currency && move.Delta == -7)
            {
                waiting.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            if (move.Receipt.EndsWith("/pay", StringComparison.Ordinal) && !lost)
            {
                lost = true;
                throw new RpcException(new Status(StatusCode.Unavailable, "模拟卖家收款后的应答丢失"));
            }
            return ack;
        }

        var market = new MarketExchange(orders,config,Asset);
        Task<MarketResult> Call(string id, MarketCommand cmd) => market.ExecuteAsync(id,host,cmd,stop);
        MarketCommand Buy(string id) => new() { Action = MarketAction.Buy, OrderId = id, RequestId = Guid.NewGuid().ToString("N") };
        var list = new MarketCommand { Action = MarketAction.List, RequestId = Guid.NewGuid().ToString("N"),
            Item = "wood", Quantity = 1, Price = 7 };
        await logic.InvokeAsync(async () =>
        {
            async Task Give(string owner, string item, int count)
            {
                var player = (Player)entities.Find(owner)!;
                await player.GrantMailAsync(new GameLetter { Id = "gift/" + owner, ItemId = item, Quantity = count },config,stop);
            }
            await Give(seller,list.Item,1);
            await Give(buyer,currency,10);
            await Give(other,currency,10);
        },stop);

        async Task Reject(Task operation, StatusCode expected)
        {
            try
            {
                await operation;
            }
            catch (RpcException error) when (error.StatusCode == expected)
            {
                return;
            }
            throw new Exception($"Expected {expected}");
        }

        // 余额不足后解锁；撤回两次只退一件。
        list.Price = 11;
        var first = (await Call(seller,list)).Orders.Single();
        await Reject(Call(other,Buy(first.Id)),StatusCode.FailedPrecondition);
        if ((await orders.ReadOrderAsync(first.Id,stop)).Order.Stage != MarketStage.Open)
        {
            throw new Exception("Insufficient funds must reopen the order.");
        }
        var cancel = new MarketCommand { Action = MarketAction.Cancel, OrderId = first.Id };
        await Call(seller,cancel);
        await Call(seller,cancel);

        list.RequestId = Guid.NewGuid().ToString("N");
        list.Price = 7;
        var last = (await Call(seller,list)).Orders.Single();
        if (!(await Call(seller,list)).Orders.Single().Equals(last))
        {
            throw new Exception("Listing replay changed the receipt.");
        }
        var winning = Buy(last.Id);
        var buying = Call(buyer,winning);
        await waiting.Task.WaitAsync(stop);
        try
        {
            await Reject(Call(other,Buy(last.Id)),StatusCode.FailedPrecondition);
            cancel.OrderId = last.Id;
            await Reject(Call(seller,cancel),StatusCode.FailedPrecondition);
        }
        finally
        {
            release.TrySetResult();
        }
        await Reject(buying,StatusCode.Unavailable);

        // 重登三个角色并重新创建结算器，重试卖家入账的未知结果。
        foreach (var id in new[] {seller,buyer,other})
        {
            await entities.DestroyAsync(id,stop);
            await players.LoadAsync(id,stop);
        }
        market = new MarketExchange(orders,config,Asset);
        var recovered = await market.ResumeAsync(await orders.ReadOrderAsync(last.Id,stop),stop);
        var receipt = (await Call(buyer,winning)).Orders.Single();
        if (receipt.Stage != MarketStage.Sold || !receipt.Equals(recovered.Order))
        {
            throw new Exception("Recovery must complete the original sale.");
        }

        // 买家先托管整单价。错误方向、自己接单和缺货都不能挪走托管金。
        var want = new MarketCommand
        {
            Action = MarketAction.Request, Item = list.Item, Quantity = 1, Price = 6, RequestId = Guid.NewGuid().ToString("N")
        };
        var request = (await Call(other, want)).Orders.Single();
        var supply = Buy(request.Id);
        await Reject(Call(buyer, supply), StatusCode.PermissionDenied);
        supply.Action = MarketAction.Supply;
        await Reject(Call(other, supply), StatusCode.PermissionDenied);
        await Reject(Call(seller, supply), StatusCode.FailedPrecondition);
        cancel.OrderId = request.Id;
        await Call(other, cancel);
        await Call(other, cancel);

        want.RequestId = Guid.NewGuid().ToString("N");
        request = (await Call(other, want)).Orders.Single();
        supply.OrderId = request.Id;
        supply.RequestId = Guid.NewGuid().ToString("N");
        var sold = (await Call(buyer, supply)).Orders.Single();
        if (sold.Buyer != other ||
            sold.Seller != buyer ||
            sold.Stage != MarketStage.Sold ||
            !sold.Equals((await Call(buyer, supply)).Orders.Single()))
        {
            throw new Exception("求购单交付或重放错误。");
        }
        await logic.InvokeAsync(async () =>
        {
            async Task Check(string id,long wood,long coins)
            {
                var player = (Player)entities.Find(id)!;
                var inventory = await player.ReadInventoryAsync(id,config,stop);
                long Count(string key) => inventory.Items.FirstOrDefault(item => item.ItemId == key)?.Quantity ?? 0;
                if (Count("wood") != wood || Count(currency) != coins)
                {
                    throw new Exception("Unexpected market balance for " + id);
                }
            }
            await Check(seller,0,7);
            await Check(buyer,0,9);
            await Check(other,1,4);
        },stop);
    }
}
