using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Handbook()
    {
        if (busy || stopped)
        {
            return;
        }
        OpenSheet("河湾手册");
        if (game.NeedsConfirmation)
        {
            Choice("确认上次操作", () => Run(async () =>
            {
                await game.ConfirmAsync();
                CloseSheet();
                Notice("操作已确认，请重新打开对应面板查看结果。");
            }));
        }
        Choice("章节与任务", Journal);
        if (game.InWorld)
        {
            Choice("河湾地图与钓讯", Guidebook);
        }
        if (!game.Entry.IsYard)
        {
            Choice("继续剧情", () => Run(() => ReadStoryAsync(reportEmpty: true)));
        }
        if (game.InWorld)
        {
            Choice(map.Outline == null ? "显示世界分块" : "隐藏世界分块", () => Run(async () =>
            {
                map.Outline = map.Outline == null ? await game.WorldBlocksAsync() : null;
                CloseSheet();
            }));
        }
        if (IsDemo)
        {
            Line("内存试玩不保存账号。邮箱、活动、交易所和公会需要带数据库的 Gate。");
            return;
        }
        Choice("交易所", () => Market());
        Choice("角色邮箱", () => Mailbox());
        Choice("活动排行榜", () => Activities());
        Choice("公会与会馆", () => Guild());
    }

    private void Journal() => Run(async () =>
    {
        var log = await game.QuestsAsync();
        var bag = await game.InventoryAsync();
        OpenSheet("章节与任务");
        if (log.Chapter is { } chapter)
        {
            Line(chapter.Objective);
            if (chapter.LampLit)
            {
                Line("桥灯已点亮");
            }
        }
        foreach (var row in log.Quests)
        {
            var target = row.TargetName;
            if (target.Length == 0)
            {
                target = bag.Catalog.Names.GetValueOrDefault(row.TargetId, row.TargetId);
            }
            var objective = row.Source switch
            {
                "Gather" => $"采集 {target}",
                "Talk" => $"与 {target} 交谈",
                "DungeonCleared" => $"通关 {target}",
                _ => target
            };
            var state = row.Completed ? "已完成" : $"第 {row.StepNumber}/{row.TotalSteps} 步";
            Line($"{row.DisplayName}    ·    {state}\n{objective}    {row.Count}/{row.Required}");
        }
        Choice("返回手册", Handbook);
    });

    private async Task ReadStoryAsync(StoryFrame? current = null, bool skip = false, bool reportEmpty = false)
    {
        var frame = await game.StoryAsync(current, skip);
        if (frame == null)
        {
            if (current != null)
            {
                CloseSheet();
            }
            if (reportEmpty)
            {
                Notice("当前没有待继续的剧情。");
            }
            return;
        }
        OpenSheet($"河湾故事    {frame.Cursor + 1} / {frame.Total}");
        map.Spotlight = frame.Cue == "spotlight";
        Line(map.Spotlight ? "一束光照亮了战场。" : frame.Text);
        Choice("继续", () => Run(() => ReadStoryAsync(frame)));
        Choice("跳过这段剧情", () => Run(() => ReadStoryAsync(frame, skip: true)));
    }

    private void Interact(SceneEntity target) => Run(async () =>
    {
        if (target.DeepFishing != null && DeepFishingHint() is { } restriction)
        {
            Notice(restriction);
            return;
        }
        var result = await game.InteractAsync(target);
        Notice(result.Message);
        if (result.QuestChanged)
        {
            await game.QuestsAsync();
        }
        if (target.Kind == ActorKind.Npc && result.QuestChanged)
        {
            ShowGuide(target.Id, await game.GuideAsync(target.Id));
        }
        if (result.Defeated)
        {
            await ReadStoryAsync();
        }
    });
}
