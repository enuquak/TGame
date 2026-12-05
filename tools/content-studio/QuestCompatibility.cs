using System.Text.Json.Nodes;

record ProgressImpact(string Id, string Change, string Progress, bool Blocks);
record CompatibilityReport(bool HasBaseline, bool Draft, List<ProgressImpact> Rows)
{
    public bool CanPublish => HasBaseline && Rows.All(row => !row.Blocks);
}

static class QuestCompatibility
{
    public static CompatibilityReport Compare(JsonObject? published, JsonObject candidate, bool draft)
    {
        List<ProgressImpact> rows = [];
        if (published is null)
        {
            return new(false, draft, rows);
        }
        foreach (var (id, prior) in published)
        {
            if (!candidate.TryGetPropertyValue(id, out var next))
            {
                rows.Add(new(id, "删除或更换 ID", "旧角色保存的任务 ID 将失去定义。", true));
                continue;
            }
            var before = prior?["steps"]?.AsArray() ?? throw new InvalidDataException($"发布基线缺少 {id} 的步骤。");
            var after = next?["steps"]?.AsArray() ?? throw new InvalidDataException($"候选任务缺少 {id} 的步骤。");
            if (before.Count != after.Count)
            {
                rows.Add(new(id, $"步骤数 {before.Count} → {after.Count}", "旧步骤索引和已完成角色的完成标记无法自动迁移。", true));
            }
            for (var index = 0; index < Math.Min(before.Count, after.Count); index++)
            {
                if (!JsonNode.DeepEquals(before[index], after[index]))
                {
                    rows.Add(new(id, $"第 {index + 1} 步的顺序、条件或次数变化", "此步已有计数，历史回执仍引用旧步骤编号。", true));
                }
            }
            if (!JsonNode.DeepEquals(prior?["displayName"], next?["displayName"]))
            {
                rows.Add(new(id, "显示名称变化", "存档仍以原任务 ID 寻址。", false));
            }
        }
        foreach (var id in candidate.Select(pair => pair.Key).Except(published.Select(pair => pair.Key)))
        {
            rows.Add(new(id, "新增任务 ID", "已有任务的步骤索引保持有效。", false));
        }
        return new(true, draft, rows);
    }
}
