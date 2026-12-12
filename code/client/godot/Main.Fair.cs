using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Fair(long? period = null, long? previous = null) =>
        Run(async () => ShowFair(await game.FairAsync(period), period, previous));

    private void ShowFair(FairResult fair, long? period, long? previous)
    {
        var board = fair.Board;
        OpenSheet("丰收集市");
        if (board == null)
        {
            Line("本期还没有展台。");
            Choice("查看本届", () => Fair());
            return;
        }
        var remembered = board.Entries.Count > 0 ? board.StartAt : previous;
        Line(board.Frozen ? "公示中" : "开市中    ·    每人展出一件");
        Line("按分数由高到低评选，同分时角色编号较小者居前。");
        if (board.CloseAt > 0)
        {
            var end = DateTimeOffset.FromUnixTimeMilliseconds(board.CloseAt).ToLocalTime();
            Line($"收展    {end:MM-dd HH:mm:ss}\n第一名 {board.FirstPrize} 币，其余 {board.EntryPrize} 币，奖励通过系统邮件发放。");
        }
        if (fair.CanShow)
        {
            foreach (var item in fair.Items)
            {
                var text = $"{item.Name}    {item.Points} 分    库存 {item.Stock}";
                if (item.Stock == 0)
                {
                    Line(text);
                    continue;
                }
                Choice($"展出  {text}", () => Run(async () =>
                {
                    var next = await game.FairAsync(item: item.Id, day: fair.Day);
                    ShowFair(next, null, board.StartAt);
                }));
            }
        }
        if (fair.Award > 0)
        {
            Line($"本届获得 {fair.Award} 币，请在邮箱领取。");
        }
        foreach (var row in board.Entries)
        {
            var player = row.Owner == game.Entry.BaseId ? "我" : row.Owner;
            Line($"{row.Name}    {row.Points} 分    ·    {player}");
        }
        Choice("刷新本届", () => Fair(previous: remembered));
        Choice("上届", () => Fair(fair.Previous, remembered));
        if (fair.HasLastEntry)
        {
            Choice("我最近参展的一届", () => Fair(fair.LastEntry, remembered));
        }
        if (previous.HasValue && previous != board.StartAt)
        {
            Choice("刚看过的展台", () => Fair(previous, remembered));
        }
        Choice("回到菜圃", Farm);
        if (!board.Frozen)
        {
            Watch(5000, async () =>
            {
                var watch = refreshSheet;
                var next = await game.FairAsync(period);
                if (!busy && watch == refreshSheet && !fair.Equals(next))
                {
                    ShowFair(next, period, remembered);
                }
            });
        }
    }
}
