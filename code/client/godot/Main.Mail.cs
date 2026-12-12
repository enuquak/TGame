using Godot;
using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Mailbox(string cursor = "") => Run(async () =>
        ShowMailbox(await game.MailAsync(mailId: cursor)));

    private void ShowMailbox(MailboxResult page)
    {
        OpenSheet("角色邮箱");
        Line($"我的编号    {game.Entry.BaseId}");
        Choice("写信", () => Compose());
        Choice("刷新收件箱", () => Mailbox());
        if (page.Letters.Count == 0)
        {
            Line("收件箱为空");
        }
        foreach (var letter in page.Letters)
        {
            var state = letter.HasRead ? "已读" : "未读";
            if (!letter.Claimed && letter.Quantity > 0)
            {
                state += " · 附件";
            }
            Choice($"{state}    {letter.Subject}", () => Read(letter));
        }
        if (page.NextCursor.Length > 0)
        {
            Choice("更早的邮件", () => Mailbox(page.NextCursor));
        }
    }

    private void Read(GameLetter letter) => Run(async () =>
    {
        if (!letter.HasRead)
        {
            await game.MailAsync(MailOperation.Read, letter.Id);
        }
        OpenSheet("信件");
        var sender = letter.Sender.Length == 0 ? "系统" : letter.Sender;
        Line($"{letter.Subject}\n来自    {sender}");
        Line(letter.Body);
        if (letter.Sender.Length > 0)
        {
            Choice("回复", () => Compose(letter.Sender));
        }
        if (letter.Quantity > 0)
        {
            var bag = await game.InventoryAsync();
            var item = bag.Catalog.Names.GetValueOrDefault(letter.ItemId, letter.ItemId);
            Line($"附件    {item} × {letter.Quantity}");
            if (letter.Claimed)
            {
                Line("已领取");
            }
            else
            {
                Choice("领取附件", () => MailAction(letter, MailOperation.Claim));
            }
        }
        if (letter.Claimed || letter.Quantity == 0)
        {
            Choice("删除信件", () => Confirm($"删除《{letter.Subject}》？",
                () => MailAction(letter, MailOperation.Delete), () => Read(letter)));
        }
        Choice("返回收件箱", () => Mailbox());
    });

    private void MailAction(GameLetter letter, MailOperation action) => Run(async () =>
    {
        await game.MailAsync(action, letter.Id);
        ShowMailbox(await game.MailAsync());
        Notice(action == MailOperation.Claim ? "附件已放入背包。" : "信件已删除。");
    });

    private void Compose(string to = "")
    {
        OpenSheet("写信");
        var target = new LineEdit { PlaceholderText = "收件角色编号", Text = to };
        var subject = new LineEdit { PlaceholderText = "标题", MaxLength = 80 };
        var body = new TextEdit
        {
            PlaceholderText = "正文，最多 1000 字", CustomMinimumSize = new Vector2(0, 146),
            WrapMode = TextEdit.LineWrappingMode.Boundary
        };
        content.AddChild(target);
        content.AddChild(subject);
        content.AddChild(body);
        Choice("寄出", () => Run(async () =>
        {
            var text = body.Text.Trim();
            if (target.Text.Trim().Length == 0 || subject.Text.Trim().Length == 0 || text.Length is 0 or > 1000)
            {
                Notice("请填好收件人、标题和 1 至 1000 字的正文。");
                return;
            }
            await game.SendMailAsync(target.Text.Trim(), subject.Text.Trim(), text);
            ShowMailbox(await game.MailAsync());
            Notice("信件已寄出。");
        }));
        Choice("返回收件箱", () => Mailbox());
    }
}
