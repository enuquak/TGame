using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void ShowGuide(string target, GuideGiftResult guide)
    {
        OpenSheet("守桥人    ·    河湾往事");
        void Act(GuideAction action, string item = "") => Run(async () =>
        {
            var next = await game.GuideAsync(target, action, guide.Day, item);
            ShowGuide(target, next);
        });

        if (guide.Order is { } order)
        {
            Line($"第 {guide.Day} 日    ·    {order.Title}\n第 {order.DeadlineDay} 日开始时截止");
            Line(order.HasNextRainDay ? $"下次雨天    第 {order.NextRainDay} 日" : "预报期内无雨");
            Line($"{order.ItemName}    {order.Stock}/{order.Quantity}     酬金 {order.Coins}");
            if (order.RecipeName.Length > 0)
            {
                var unlock = order.RecipeKnown ? "已学会" : "交付后学会";
                Line($"{unlock}    {order.RecipeName}");
            }
            if (!order.Accepted)
            {
                Choice("接下委托", () => Act(GuideAction.AcceptOrder, order.Item));
            }
            else if (order.Delivered || order.Stock < order.Quantity)
            {
                Line(order.Delivered ? "本期已交付" : "已接单，物品尚未集齐。");
            }
            else
            {
                Choice("交付物品", () => Act(GuideAction.DeliverOrder, order.Item));
            }
        }

        var state = guide.Given ? "今天已送礼" : "每日可送一件";
        Line($"好感    {guide.Affection}/{guide.Threshold}    ·    {state}");
        foreach (var gift in guide.Gifts)
        {
            var name = $"{gift.Name} × {gift.Stock}    好感 +{gift.Points}";
            if (!guide.Given && gift.Stock > 0)
            {
                Choice($"送出  {name}", () => Act(GuideAction.Give, gift.Id));
            }
            else
            {
                Line(name);
            }
        }
        if (guide.Story.Length > 0)
        {
            Line(guide.Story);
            if (!guide.Claimed)
            {
                Choice("领取鱼汤食谱", () => Act(GuideAction.Claim));
            }
            else
            {
                Line("已学会守桥人鱼汤");
            }
        }
        Choice("刷新委托", () => Run(async () => ShowGuide(target, await game.GuideAsync(target))));
        Watch(3000, async () =>
        {
            var watch = refreshSheet;
            var next = await game.GuideAsync(target);
            if (!busy && watch == refreshSheet && !guide.Equals(next))
            {
                ShowGuide(target, next);
            }
        });
    }
}
