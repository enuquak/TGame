using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Activities(string season = "", string cursor = "") => Run(async () =>
    {
        var page = await game.ActivitiesAsync(season, cursor);
        OpenSheet("活动排行榜");
        if (page.Seasons.Count == 0)
        {
            Line("暂时没有活动");
            Choice("刷新", () => Activities());
            return;
        }

        var current = page.Seasons.FirstOrDefault(row => row.Key == page.Season) ?? throw Wire.Missing("season");
        var bag = await game.InventoryAsync();
        string Name(string id) => bag.Catalog.Names.GetValueOrDefault(id, id);
        var state = current.Phase switch
        {
            ActivityPhase.Open => "进行中",
            ActivityPhase.Upcoming => "未开始",
            _ => "已结束"
        };
        Line($"{current.Name}    ·    {state}\n每采集 1 份{Name(current.ItemId)}得 {current.PointsPerUnit} 分");
        var start = DateTimeOffset.FromUnixTimeMilliseconds(current.Start);
        var end = DateTimeOffset.FromUnixTimeMilliseconds(current.End);
        Line($"开始    {start:yyyy-MM-dd HH:mm} UTC\n结束    {end:yyyy-MM-dd HH:mm} UTC");
        foreach (var reward in current.Rewards)
        {
            Line($"前 {reward.ThroughRank} 名    {Name(reward.ItemId)} × {reward.Quantity}");
        }
        if (page.Mine is { } mine)
        {
            var prize = mine.Reward switch
            {
                RankReward.PendingClose => "待结榜",
                RankReward.PendingMail => "待发奖",
                RankReward.Mailed => "已投递至邮箱",
                _ => "未获排名奖励"
            };
            Line($"我的积分 {mine.Score}    第 {mine.Rank} 名    {prize}");
        }
        else
        {
            Line("我的积分 0    暂未上榜");
        }
        if (page.Rows.Count == 0)
        {
            Line("本期暂无采集积分。");
        }
        foreach (var row in page.Rows)
        {
            Line($"{row.Rank}    {row.Name}    {row.Score} 分");
        }
        if (page.NextCursor.Length > 0)
        {
            Choice("下一页", () => Activities(current.Key, page.NextCursor));
        }
        Choice("刷新榜单", () => Activities(current.Key));
        Choice("查看奖励邮件", () => Mailbox());
        foreach (var other in page.Seasons.Where(row => row.Key != current.Key))
        {
            Choice($"{other.Name}    {other.Key}", () => Activities(other.Key));
        }
    });
}
