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
            Line($"挑战人数  {combat.PartySize}    ·    队伍共享生命");
            Choice("查看口粮与进食", Meals);
            if (!combat.Down && combat.PartySize <= 1 && !game.View.InLowerMine && game.View.ChallengeId is { Length: > 0 })
            {
                Choice("重新开始挑战", () => Confirm("结束本次挑战，重新进入矿洞？", RestartChallenge, Team));
            }
            if (combat.PartyCode is { Length: > 0 } invitation)
            {
                Line($"邀请码    {invitation}");
                Choice("复制组队邀请码", () =>
                {
                    DisplayServer.ClipboardSet(invitation);
                    Notice("邀请码已复制，请只分享给队友。");
                });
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
        Choice("公会与会馆", () => Guild());
        Choice("场景聊天", () => Chat(ChatChannel.Scene));
        var friend = new LineEdit { PlaceholderText = "私聊对象的角色编号" };
        content.AddChild(friend);
        Choice("打开私聊", () => Chat(ChatChannel.Private, friend.Text.Trim()));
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
                Choice("私聊", () => Chat(ChatChannel.Private, row.OtherId));
                Choice("解除好友关系", () => Confirm($"与 {row.OtherName} 解除好友关系？",
                    () => Respond(row, FriendOperation.Remove), () => ShowFriends(page)));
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

    private void Confirm(string text, Action accept, Action cancel)
    {
        OpenSheet("请确认");
        Line(text);
        Choice("确认", accept);
        Choice("取消", cancel);
    }

    private readonly Dictionary<string, string> drafts = [];

    private void Chat(ChatChannel channel, string recipient = "") => Run(async () =>
    {
        var page = await game.ReadChatAsync(channel, recipient);
        OpenSheet(page.Label);
        var draft = new LineEdit
        {
            PlaceholderText = "写一条消息", MaxLength = 500, Text = drafts.GetValueOrDefault(page.Scope, "")
        };
        draft.TextChanged += text =>
        {
            if (text.Length == 0)
            {
                drafts.Remove(page.Scope);
            }
            else
            {
                drafts[page.Scope] = text;
            }
        };
        content.AddChild(draft);

        var history = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        var messages = new List<string>();
        void ShowMessages()
        {
            foreach (var row in page.Messages)
            {
                var time = DateTimeOffset.FromUnixTimeMilliseconds(row.Created).ToLocalTime();
                messages.Add($"{time:HH:mm}    {row.SenderName}    {row.Text}");
            }
            if (messages.Count > 100)
            {
                messages.RemoveRange(0, messages.Count - 100);
            }
            history.Text = string.Join("\n", messages.AsEnumerable().Reverse());
        }

        void Send() => Run(async () =>
        {
            var text = draft.Text.Trim();
            if (text.Length == 0)
            {
                return;
            }
            await game.SendChatAsync(channel, recipient, page.Scope, text);
            if (draft.Text.Trim() == text)
            {
                drafts.Remove(page.Scope);
                draft.Clear();
            }
            await RefreshAsync();
        });

        async Task RefreshAsync()
        {
            var next = await game.ReadChatAsync(channel, recipient, page);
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
        Watch(2000, RefreshAsync);
    });
}
