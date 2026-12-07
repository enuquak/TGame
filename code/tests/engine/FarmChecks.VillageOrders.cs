using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class FarmChecks
{
    private static async Task CheckVillageOrdersAsync(ServerConfiguration config, Clock clock, FailedWrite writes,
        LogicThread logic, PlayerService players, EntityManager entities, EntityDispatcher calls, Player player,
        CancellationToken stop)
    {
        var farm = config.Farm!;
        var id = player.Id;
        var other = await players.CreateAsync(stop);
        Task<GuideGiftResult> Visit(GuideCommand cmd, string? owner = null) =>
            calls.CallAsync<GuideGiftResult>(owner ?? id, new ApplyGuideGift { Owner = owner ?? id, Command = cmd }, stop);
        Task<FarmResult> Farm(FarmCommand cmd) =>
            calls.CallAsync<FarmResult>(id, new ApplyFarmCommand { BaseId = id, Command = cmd }, stop);
        var read = new GuideCommand();
        var cook = new FarmCommand { Operation = FarmOperation.Cook, Crop = "smoked_eel", RequestId = "cook", ExpectedRevision = 1 };
        GuideCommand Command(GuideAction action, GuideGiftResult view) => new()
        {
            Action = action, Item = view.Order.Item, Day = view.Day, RequestId = Guid.NewGuid().ToString("N")
        };
        void AtDay(int day) => clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(day * farm.DayMilliseconds);
        async Task Supply(string item, int amount)
        {
            await logic.InvokeAsync(() => player.ApplyMarketAsync(new MarketAsset
            {
                Owner = id, Item = item, Delta = amount, Receipt = item
            }, stop), stop);
        }

        var legacy = ConfigureFarm(node =>
        {
            var guide = (YamlDotNet.RepresentationModel.YamlMappingNode)node["guide"];
            guide.Children.Remove("orders");
        });
        var legacyView = await logic.InvokeAsync(() => player.GuideGiftAsync(
            new ApplyGuideGift { Owner = id, Command = read }, legacy, clock, stop), stop);
        if (legacyView.Order != null || legacyView.Gifts.Count == 0)
        {
            throw new Exception("旧配置应保留守桥人赠礼。");
        }
        AtDay(2);
        var sunnyOrder = await Visit(read);
        var oldDelivery = Command(GuideAction.DeliverOrder, sunnyOrder);
        if (sunnyOrder.Order.Item != "radish" || sunnyOrder.Order.NextRainDay != 5)
        {
            throw new Exception("普通委托或雨日预报错误。");
        }
        await Visit(Command(GuideAction.AcceptOrder, sunnyOrder));
        await Refused(() => Visit(oldDelivery), StatusCode.FailedPrecondition);
        await Supply("radish", 2);
        await Visit(oldDelivery);
        await Visit(oldDelivery);
        AtDay(3);
        await Refused(() => Visit(oldDelivery), StatusCode.Aborted);
        var rainOrder = await Visit(read);
        if (rainOrder.Order is not { Item: "cloud_eel", Quantity: 1, DeadlineDay: 4, NextRainDay: 5, Accepted: false })
        {
            throw new Exception("雨后应发布独立的限期云斑鳗委托。");
        }
        await Supply("cloud_eel", 3);
        await Supply("wood", 1);
        await Refused(() => Farm(cook), StatusCode.FailedPrecondition);
        var accept = Command(GuideAction.AcceptOrder, rainOrder);
        var deliver = Command(GuideAction.DeliverOrder, rainOrder);
        await Refused(() => Visit(deliver), StatusCode.FailedPrecondition);
        await Visit(accept);
        await entities.DestroyAsync(id, stop);
        player = await players.LoadAsync(id, stop);
        writes.Reject = true;
        await Refused(() => Visit(deliver), StatusCode.Unavailable);
        await Visit(deliver);
        await entities.DestroyAsync(id, stop);
        player = await players.LoadAsync(id, stop);
        var repeat = await Visit(deliver);
        var separate = await Visit(read, other.Id);
        if (repeat.Order is not { Delivered: true, Stock: 2, RecipeKnown: true } ||
            separate.Order.Accepted || separate.Order.RecipeKnown)
        {
            throw new Exception("重登、重复交付或角色隔离错误。");
        }
        var cooked = await Farm(cook);
        if (cooked.Coins != 10 || cooked.Meals.Single(m => m.Recipe == cook.Crop).Stock != 1)
        {
            throw new Exception("熏鳗未真正制成或委托报酬重复。");
        }

        AtDay(303);
        await Refused(() => Visit(deliver), StatusCode.Aborted);
        var later = await Visit(read);
        if (later.Order.Accepted || later.Order.Item != "cloud_eel" || later.Order.Stock != 1)
        {
            throw new Exception("快进后未换期或烹饪材料数量错误。");
        }
        await Visit(Command(GuideAction.AcceptOrder, later));
        var done = await Visit(Command(GuideAction.DeliverOrder, later));
        var final = await Farm(new FarmCommand { Operation = FarmOperation.Read });
        if (!done.Order.Delivered || done.Order.Stock != 0 || final.Coins != 16)
        {
            throw new Exception("后续委托期应能再接同类委托并领取本期报酬。");
        }
    }
}
