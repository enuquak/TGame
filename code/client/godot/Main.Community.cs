using Godot;
using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Team()
    {
        if (busy || stopped)
        {
            return;
        }
        OpenSheet("结伴同行");
        Line($"我的编号  {game.Entry.BaseId}");
        if (game.View.Combat is { } combat)
        {
            Line($"挑战人数  {combat.PartySize}");
            if (combat.PartyCode is { Length: > 0 } invitation)
            {
                Choice("复制组队邀请码", () => DisplayServer.ClipboardSet(invitation));
            }
        }
        if (game.InWorld)
        {
            var code = new LineEdit { PlaceholderText = "队长的邀请码" };
            content.AddChild(code);
            Choice("加入矿洞挑战", () =>
            {
                if (code.Text.Trim().Length > 0)
                {
                    Travel(code: code.Text.Trim());
                }
            });
        }
        Choice("复制我的编号", () => DisplayServer.ClipboardSet(game.Entry.BaseId));
        if (IsDemo)
        {
            Line("试玩支持同场景和组队。好友、聊天与跨账号共耕需要连接已配置数据库的 Gate。");
            return;
        }
        Choice("好友与小院", () => Friends());
        Choice("场景聊天", () => Chat());
    }

    private void Friends(string cursor = "") => Run(async () =>
    {
        var page = await game.FriendsAsync(cursor);
        ShowFriends(page);
    });

    private void ShowFriends(FriendResult page)
    {
        OpenSheet("好友与小院");
        var other = new LineEdit { PlaceholderText = "好友角色编号" };
        content.AddChild(other);
        Choice("申请好友", () => Run(async () =>
        {
            var entry = await game.ApplyAsync(other.Text.Trim());
            ShowFriends(await game.FriendsAsync());
            Notice(entry.Status == FriendStatus.Accepted ? "你们已经是好友。" : "等待确认好友申请。");
        }));
        Choice("刷新列表", () => Friends());
        foreach (var row in page.Entries)
        {
            Line($"{row.OtherName}   {row.OtherId}");
            if (row.Status == FriendStatus.Accepted)
            {
                if (game.InWorld)
                {
                    Choice("拜访小院", () => Travel(yard: true, owner: row.OtherId));
                }
                else if (game.Entry.IsYard && !game.Entry.IsYardGuest)
                {
                    Choice("邀请共耕", () => Member(LandAction.AddMember, row.OtherId));
                }
                Choice("私聊", () => Chat(row.OtherId));
            }
            else if (row.Incoming)
            {
                Choice("接受申请", () => Respond(row, FriendOperation.Accept));
                Choice("拒绝申请", () => Respond(row, FriendOperation.Reject));
            }
            else
            {
                Line("等待对方确认");
            }
        }
        if (page.NextCursor.Length > 0)
        {
            Choice("下一页", () => Friends(page.NextCursor));
        }
    }

    private void Respond(FriendEntry row, FriendOperation action) => Run(async () =>
    {
        await game.RespondAsync(row, action);
        ShowFriends(await game.FriendsAsync());
    });

    private void Chat(string recipient = "") => Run(async () =>
    {
        var page = await game.ReadChatAsync(recipient);
        OpenSheet(page.Label);
        var draft = new LineEdit { PlaceholderText = "写一条消息", MaxLength = 500 };
        content.AddChild(draft);

        var history = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        void ShowMessages()
        {
            var lines = page.Messages.Select(message => $"{message.SenderName}    {message.Text}");
            history.Text = string.Join("\n", lines);
        }

        void Send() => Run(async () =>
        {
            var text = draft.Text.Trim();
            if (text.Length == 0)
            {
                return;
            }
            await game.SendChatAsync(recipient, page.Scope, text);
            if (GodotObject.IsInstanceValid(draft))
            {
                draft.Clear();
            }
            await RefreshAsync();
        });

        async Task RefreshAsync()
        {
            var next = await game.ReadChatAsync(recipient, page);
            if (next.Messages.Count > 0 && GodotObject.IsInstanceValid(history))
            {
                page = next;
                ShowMessages();
            }
        }

        draft.TextSubmitted += _ => Send();
        Choice("发送", Send);
        Choice("读取下一批消息", () => Run(RefreshAsync));
        content.AddChild(history);
        ShowMessages();
        draft.GrabFocus();
    });
}
