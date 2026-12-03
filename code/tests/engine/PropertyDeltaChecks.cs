using System.Text.Json.Nodes;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static class PropertyDeltaChecks
{
    internal static async Task RunAsync()
    {
        var schema = BusinessPropertySchema.Create();
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        await logic.InvokeAsync(() =>
        {
            CheckFilteredDelta(logic, schema);
            CheckRetryAndConfirmation(logic, schema);
            CheckForeignConfirmation(logic, schema);
            return Task.CompletedTask;
        });
    }

    private static void CheckFilteredDelta(LogicThread logic, PropertySchema schema)
    {
        AttributeDetailsState Branch(string label) => new(logic, schema)
        {
            Label = label,
            TransientNote = "临时"
        };

        var details = Branch("详情");
        var item = Branch("物品");
        var slot = Branch("槽位");
        var root = new BaseAttributesState(logic, schema) { Details = details, Title = "保留" };
        root.Items.Add(item);
        root.Slots.Add("A", slot);
        var baseline = root.CaptureForSave(full: true);
        Require(baseline.IsFull && baseline.Values.Fields.Count == 4 && baseline.Removed.Count == 0,
            "首次全量应包含四个已赋值的持久字段。");
        root.ConfirmSave(baseline);

        root.SessionNote = "仅会话";
        root.Scratch = Branch("临时路径");
        details.Rank = 1;
        item.Rank = 2;
        slot.Rank = 3;
        var delta = root.CaptureDelta();
        details.Rank = 4;
        item.Rank = 5;
        slot.Rank = 6;

        Require(!delta.IsFull && delta.Values.Fields.Count == 3 && delta.Removed.Count == 0,
            "差量应只包含发生持久修改的三个顶层字段。");
        JsonObject Expected(string label, long rank) => new()
        {
            [AttributeDetails.LabelFieldNumber.ToString()] = label,
            [AttributeDetails.RankFieldNumber.ToString()] = rank
        };

        CheckValue(delta, BaseAttributes.DetailsFieldNumber, Expected("详情", 1));
        CheckValue(delta, BaseAttributes.ItemsFieldNumber, new JsonArray(Expected("物品", 2)));
        CheckValue(delta, BaseAttributes.SlotsFieldNumber, new JsonArray(new JsonArray("A", Expected("槽位", 3))));
    }

    private static void CheckRetryAndConfirmation(LogicThread logic, PropertySchema schema)
    {
        var root = new BaseAttributesState(logic, schema) { Title = "旧标题", Score = 9 };
        root.Items.Add(new AttributeDetailsState(logic, schema));
        root.ConfirmSave(root.CaptureForSave(full: true));

        root.ClearTitle();
        root.Items.Clear();
        root.Score = 0;
        var pending = root.CaptureForSave(full: false);
        // 模拟首次写入失败，未收到确认就重新捕获。
        var retry = root.CaptureDelta();
        foreach (var snapshot in new[] { pending, retry })
        {
            Require(!snapshot.IsFull && snapshot.Removed.SequenceEqual(new[] { BaseAttributes.TitleFieldNumber }),
                "清除标题应在首次差量和重试差量中都只删除标题。");
            Require(snapshot.Values.Fields.Count == 2, "显式空列表和零分应各占一个存入字段。");
            CheckValue(snapshot, BaseAttributes.ItemsFieldNumber, new JsonArray());
            CheckValue(snapshot, BaseAttributes.ScoreFieldNumber, JsonValue.Create(0)!);
        }

        root.Title = "新标题";
        root.ConfirmSave(retry);
        var remaining = root.CaptureDelta();
        Require(remaining.Values.Fields.Count == 1 && remaining.Removed.Count == 0,
            "确认后应清除未再修改的分数和列表，仅保留等待期间重设的标题。");
        CheckValue(remaining, BaseAttributes.TitleFieldNumber, JsonValue.Create("新标题")!);
        root.ConfirmSave(remaining);
        Require(!root.HasPersistentChanges, "确认最新标题后应清除全部持久脏标记。");
    }

    private static void CheckForeignConfirmation(LogicThread logic, PropertySchema schema)
    {
        var source = new BaseAttributesState(logic, schema) { Score = 1 };
        var other = new BaseAttributesState(logic, schema) { Score = 2 };
        var snapshot = source.CaptureDelta();
        try
        {
            other.ConfirmSave(snapshot);
        }
        catch (ArgumentException)
        {
            Require(source.HasPersistentChanges && other.HasPersistentChanges, "错误确认应保留双方的脏值。");
            return;
        }

        throw new Exception("确认另一实体的快照应抛出 ArgumentException。");
    }

    private static void CheckValue(PropertySaveSnapshot snapshot, int number, JsonNode expected)
    {
        var actual = JsonNode.Parse(snapshot.Values.Fields[number].Span);
        Require(JsonNode.DeepEquals(actual, expected), $"差量字段 {number} 预期为 {expected}，实际为 {actual}。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
