using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public static class GuideGiftProtocol
{
    public static void Bind(EntityMethods methods, ServerConfiguration config, TimeProvider clock) =>
        methods.BindRequest<Player, ApplyGuideGift, GuideGiftResult>((player, request, stop) =>
            player.GuideGiftAsync(request, config, clock, stop));
}

public sealed partial class Player
{
    internal async Task<GuideGiftResult> GuideGiftAsync(ApplyGuideGift request, ServerConfiguration config,
        TimeProvider clock, CancellationToken stop)
    {
        RequireOwner(request.Owner);
        if (config.Farm is not { Guide: { } guide } farm)
        {
            throw FarmError(StatusCode.FailedPrecondition, "守桥人赠礼未开放。");
        }
        var cmd = request.Command ?? throw FarmError(StatusCode.InvalidArgument, "缺少赠礼指令。");
        var day = farm.GameDayAt(clock.GetUtcNow().ToUnixTimeMilliseconds());
        var key = farm.Meals[guide.Recipe].UnlockKey;
        if (cmd.Action != GuideAction.Read && (string.IsNullOrWhiteSpace(cmd.RequestId) || cmd.RequestId.Length > 128))
        {
            throw FarmError(StatusCode.InvalidArgument, "需要请求号。");
        }
        switch (cmd.Action)
        {
            case GuideAction.Read:
                break;
            case GuideAction.AcceptOrder:
            case GuideAction.DeliverOrder:
                ChangeVillageOrder(cmd, config, farm, day);
                break;
            case GuideAction.Claim:
                if (properties.GuideAffection < guide.Threshold)
                {
                    throw FarmError(StatusCode.FailedPrecondition, "守桥人还未讲起往事。");
                }
                UnlockRecipe(key);
                break;
            case GuideAction.Give:
                if (properties.HasGuideGiftRequest && properties.GuideGiftRequest == cmd.RequestId)
                {
                    if (properties.GuideGiftItem != cmd.Item || properties.GuideGiftDay != cmd.Day)
                    {
                        throw FarmError(StatusCode.AlreadyExists, "赠礼请求与原礼物不符。");
                    }
                    break;
                }
                if (cmd.Day != day || (properties.HasGuideGiftDay && properties.GuideGiftDay >= day))
                {
                    throw FarmError(StatusCode.FailedPrecondition, "请换日并刷新后再赠礼。");
                }
                if (!guide.Gifts.TryGetValue(cmd.Item, out var points) || Balance(cmd.Item) < 1)
                {
                    throw FarmError(StatusCode.FailedPrecondition, "没有可赠送的这件礼物。");
                }
                properties.Inventory[cmd.Item] = Balance(cmd.Item) - 1;
                properties.GuideAffection += Math.Min(points, int.MaxValue - properties.GuideAffection);
                properties.GuideGiftDay = day;
                properties.GuideGiftRequest = cmd.RequestId;
                properties.GuideGiftItem = cmd.Item;
                break;
            default:
                throw FarmError(StatusCode.InvalidArgument, "未知赠礼操作。");
        }
        await Archive.SaveAsync(stop);
        var result = new GuideGiftResult
        {
            Owner = Id, Day = day, Threshold = guide.Threshold, Affection = properties.GuideAffection,
            Given = properties.HasGuideGiftDay && properties.GuideGiftDay >= day,
            Claimed = properties.RecipeUnlocks.GetValueOrDefault(key),
            Story = properties.GuideAffection >= guide.Threshold ? guide.Story : ""
        };
        foreach (var (item, points) in guide.Gifts)
        {
            result.Gifts.Add(new GuideGiftItem { Id = item, Name = config.Items[item], Points = points, Stock = Balance(item) });
        }
        result.Order = ReadVillageOrder(config, farm, day);
        return result;
    }
}
