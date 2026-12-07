using Grpc.Core;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class FarmChecks
{
    private static async Task CheckGuideAsync(ServerConfiguration config, Clock clock, FailedWrite writes, LogicThread logic,
        PlayerService players, EntityManager entities, Player player, CancellationToken stop)
    {
        Task<GuideGiftResult> Call(Player owner, GuideCommand cmd) => logic.InvokeAsync(() =>
            owner.GuideGiftAsync(new ApplyGuideGift { Owner = owner.Id, Command = cmd }, config, clock, stop), stop);
        foreach (var item in new[] { "river_perch", "radish" })
        {
            await logic.InvokeAsync(() => player.ApplyMarketAsync(new MarketAsset
            {
                Owner = player.Id, Item = item, Delta = 2, Receipt = item
            }, stop), stop);
        }
        var read = new GuideCommand();
        var day = (await Call(player, read)).Day;
        var gift = new GuideCommand { Action = GuideAction.Give, Item = "river_perch", Day = day, RequestId = "first" };
        writes.Reject = true;
        await Refused(() => Call(player, gift), StatusCode.Unavailable);
        await Call(player, gift);
        var first = await Call(player, gift);
        if (first.Affection != 3 || first.Gifts.Single(i => i.Id == gift.Item).Stock != 1 || first.Story.Length > 0)
        {
            throw new Exception("偏好赠礼或重投扣费错误。");
        }
        gift.RequestId = "second";
        gift.Item = "radish";
        await Refused(() => Call(player, gift), StatusCode.FailedPrecondition);
        clock.Now = clock.Now.AddSeconds(config.Farm!.DaySeconds);
        gift.Day++;
        var second = await Call(player, gift);
        var claim = new GuideCommand { Action = GuideAction.Claim, RequestId = "claim" };
        await Call(player, claim);
        await Call(player, claim);
        var id = player.Id;
        await entities.DestroyAsync(id, stop);
        player = await players.LoadAsync(id, stop);
        var restored = await Call(player, read);
        var separate = await Call(await players.CreateAsync(stop), read);
        if (restored.Story.Length == 0 || restored.Story != second.Story || !restored.Claimed ||
            restored.Affection != 4 || separate.Affection != 0 || separate.Claimed)
        {
            throw new Exception("故事、奖励或角色隔离错误。");
        }
        var cooked = await logic.InvokeAsync(() => player.ApplyFarmAsync(new ApplyFarmCommand
        {
            BaseId = id, Command = new FarmCommand
            {
                Operation = FarmOperation.Cook, Crop = "bridgekeeper_fish_soup", RequestId = "soup", ExpectedRevision = 1
            }
        }, config, clock, stop), stop);
        if (cooked.Meals.Single(m => m.Recipe == "bridgekeeper_fish_soup").Stock != 1)
        {
            throw new Exception("学会的食谱没有产出鱼汤。");
        }
    }
}
