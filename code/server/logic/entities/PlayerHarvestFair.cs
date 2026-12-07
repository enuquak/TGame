using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private readonly SemaphoreSlim fairGate = new(1, 1);

    internal async Task<FairResult> UseFairAsync(PlayerFairCommand request, ServerConfiguration config,
        TimeProvider clock, Func<FairBoardCommand, Task<FairBoard>> boardCall, CancellationToken stop)
    {
        RequireOwner(request.Owner);
        if (config.Farm is not { Fair: { } fair } farm || request.Command is not { } cmd)
        {
            throw FarmError(StatusCode.FailedPrecondition, "此处没有集市。");
        }
        var show = cmd.Action == "show";
        if (cmd.Action != "read" && !show)
        {
            throw FarmError(StatusCode.InvalidArgument, "未知集市操作。");
        }
        if (show && (string.IsNullOrWhiteSpace(cmd.RequestId) || cmd.RequestId.Length > 128 || cmd.HasHistory))
        {
            throw FarmError(StatusCode.InvalidArgument, "请使用当前展期和有效请求号。");
        }

        await fairGate.WaitAsync(stop);
        try
        {
            // 扣物和待上架凭据先一起落盘。未知结果按原凭据补办，共享展台已有此人时只确认。
            var previous = properties.FairEntry;
            if (previous is { Published: false })
            {
                await ConfirmExhibitAsync(previous, boardCall, stop);
            }

            long day = farm.GameDayAt(clock.GetUtcNow().ToUnixTimeMilliseconds());
            long current = (day - day % fair.CycleDays) * farm.DayMilliseconds;
            long period = cmd.HasHistory ? cmd.History : current;
            long previousPeriod = Math.Max(0, current - fair.CycleDays * farm.DayMilliseconds);
            if (period < 0 ||
                period > current ||
                (period != current && period != previousPeriod && properties.FairEntry?.StartAt != period &&
                 period % (fair.CycleDays * farm.DayMilliseconds) != 0))
            {
                throw FarmError(StatusCode.InvalidArgument, "无效展期。");
            }
            var board = await boardCall(new FairBoardCommand { StartAt = period, Owner = Id });
            if (show)
            {
                if (properties.FairEntry is { } entry && entry.RequestId == cmd.RequestId)
                {
                    if (entry.Item != cmd.Item || entry.StartAt != current || cmd.Day / fair.CycleDays != day / fair.CycleDays)
                    {
                        throw FarmError(StatusCode.AlreadyExists, "展品请求已经绑定。");
                    }
                }
                else
                {
                    if (board.Frozen || cmd.Day != day ||
                        board.Entries.Count >= fair.Capacity ||
                        board.Entries.Any(e => e.Owner == Id) ||
                        !fair.Exhibits.ContainsKey(cmd.Item) ||
                        Balance(cmd.Item) < 1)
                    {
                        throw FarmError(StatusCode.FailedPrecondition, "本届已结束、已参展、展位已满或材料不足。");
                    }
                    if (!properties.HasFairLegacyPaidThrough)
                    {
                        properties.FairLegacyPaidThrough = LegacyPaidThrough(previous?.StartAt, previous?.Paid == true);
                    }
                    var reserved = new SavedFairEntryState(logic, schema)
                    {
                        StartAt = current, Item = cmd.Item, RequestId = cmd.RequestId
                    };
                    properties.Inventory[cmd.Item] = Balance(cmd.Item) - 1;
                    properties.FairEntry = reserved;
                    board = await ConfirmExhibitAsync(reserved, boardCall, stop);
                    if (!properties.HasFairEntry)
                    {
                        throw FarmError(StatusCode.FailedPrecondition, "本届已收摊或席位已满，展品已退回。");
                    }
                }
            }
            await SaveFairAsync(stop);
            var result = new FairResult
            {
                Owner = Id, Day = day, Board = board, Previous = previousPeriod,
                Coins = Balance(config.MarketCurrency!), CanShow = period == current && !board.Frozen &&
                    board.Entries.Count < fair.Capacity && board.Entries.All(e => e.Owner != Id)
            };
            if (properties.FairEntry is { } last)
            {
                result.LastEntry = last.StartAt;
                if (board.Frozen && board.StartAt == last.StartAt && board.Entries.Any(e => e.Owner == Id))
                {
                    result.Award = board.Entries[0].Owner == Id ? board.FirstPrize : board.EntryPrize;
                }
            }
            foreach (var exhibit in board.Entries)
            {
                exhibit.Receipt = "";
            }
            foreach (var (item, points) in fair.Exhibits)
            {
                result.Items.Add(new FairItem { Id = item, Name = config.Items[item], Points = points, Stock = Balance(item) });
            }
            return result;
        }
        finally
        {
            fairGate.Release();
        }
    }

    private async Task<FairBoard> ConfirmExhibitAsync(SavedFairEntryState entry,
        Func<FairBoardCommand, Task<FairBoard>> boardCall, CancellationToken stop)
    {
        await SaveFairAsync(stop);
        var board = await boardCall(new FairBoardCommand
        {
            StartAt = entry.StartAt, Owner = Id, Item = entry.Published ? "" : entry.Item, RequestId = entry.RequestId
        });
        var own = board.Entries.FirstOrDefault(e => e.Owner == Id);
        if (own?.Receipt != entry.RequestId || own.Item != entry.Item)
        {
            if (entry.Published)
            {
                throw FarmError(StatusCode.DataLoss, "已确认的展品缺少展台凭据。");
            }
            properties.Inventory[entry.Item] = AddFarmAmount(Balance(entry.Item), 1);
            properties.ClearFairEntry();
        }
        else
        {
            entry.Published = true;
        }
        await SaveFairAsync(stop);
        return board;
    }

    // 旧版只有领完上届才允许换展。没有上次记录意味着此前成功上架的旧展期都已结清。
    internal static long LegacyPaidThrough(long? last, bool paid) =>
        last.HasValue ? last.Value - (paid ? 0 : 1) : long.MaxValue;

    private async Task SaveFairAsync(CancellationToken stop)
    {
        while (Archive.NeedsSave)
        {
            await Archive.SaveAsync(stop);
        }
    }
}
