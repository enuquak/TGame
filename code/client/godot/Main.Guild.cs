using Godot;
using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Guild(GuildOperation action = GuildOperation.Mine, string guild = "", string name = "",
        string target = "", string notice = "") => Run(async () =>
    {
        var result = await game.GuildAsync(action, guild, name, target, notice);
        if (action == GuildOperation.Find)
        {
            GuildSearch(name, result);
            return;
        }
        // 变更回执只含公会编号，成员身份和权限以重新查询的结果为准。
        var mine = action == GuildOperation.Mine ? result : await game.GuildAsync();
        if (mine.GuildId.Length == 0)
        {
            GuildSearch();
            return;
        }
        ShowGuild(mine);
    });

    private void GuildSearch(string name = "", GuildResult? found = null)
    {
        OpenSheet("公会与会馆");
        var input = new LineEdit { PlaceholderText = "输入公会名称", MaxLength = 40, Text = name };
        content.AddChild(input);
        Choice("查找公会", () => Guild(GuildOperation.Find, name: input.Text.Trim()));
        if (found != null)
        {
            if (found.GuildId.Length == 0)
            {
                Line("未找到这个公会。");
            }
            else
            {
                Choice($"加入  {found.Name}", () => Guild(GuildOperation.Join, found.GuildId));
            }
        }
        Choice("创建公会", () => Guild(GuildOperation.Create, name: input.Text.Trim()));
        Choice("刷新我的公会", () => Guild());
    }

    private void ShowGuild(GuildResult mine)
    {
        OpenSheet("村庄会馆");
        bool leader = mine.Leader == game.Entry.BaseId;
        Line($"{mine.Name}    ·    {mine.Members.Count} 人");
        Choice("公会聊天", () => Chat(ChatChannel.Guild));
        Choice("刷新公会", () => Guild());
        if (mine.Hall is { } hall)
        {
            Line($"会馆共建    {hall.Builders}/{hall.Goal} 人");
            if (hall.Builders < hall.Goal)
            {
                if (!hall.Contributed)
                {
                    Choice("参与共建", () => Guild(GuildOperation.BuildHall, mine.GuildId));
                }
                Line("每人可参与一次，竣工后开放公告。");
            }
            else
            {
                Line(hall.Notice.Length == 0 ? "暂无公会公告" : hall.Notice);
                if (leader)
                {
                    var input = new LineEdit { PlaceholderText = "新公告，留空可清除", MaxLength = 160 };
                    content.AddChild(input);
                    Choice("更新公告", () => Guild(GuildOperation.PostNotice, mine.GuildId, notice: input.Text.Trim()));
                }
            }
        }
        foreach (var id in mine.Members)
        {
            Line(id == mine.Leader ? $"{id}    会长" : id);
            if (leader && id != game.Entry.BaseId)
            {
                Choice("移交会长", () => Confirm($"将会长移交给 {id}？",
                    () => Guild(GuildOperation.Transfer, mine.GuildId, target: id), () => ShowGuild(mine)));
                Choice("移除成员", () => Confirm($"将 {id} 移出公会？",
                    () => Guild(GuildOperation.Remove, mine.GuildId, target: id), () => ShowGuild(mine)));
            }
        }
        Choice("离开公会", () => Confirm($"离开 {mine.Name}？",
            () => Guild(GuildOperation.Leave, mine.GuildId), () => ShowGuild(mine)));
    }
}
