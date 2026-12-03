using System.Text.Json.Nodes;
using Google.Protobuf;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static class PropertySnapshotChecks
{
    // 超过 double 能精确表示的整数范围。
    private const long LargeValue = 9_007_199_254_740_993L;

    internal static async Task RunAsync()
    {
        var schema = BusinessPropertySchema.Create();
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        await logic.InvokeAsync(() =>
        {
            CheckPathsAndIsolation(logic, schema);
            CheckPresence(logic, schema);
            CheckInvalidRestore(logic, schema);
            return Task.CompletedTask;
        });
    }

    private static void CheckPathsAndIsolation(LogicThread logic, PropertySchema schema)
    {
        AttributeDetailsState Branch(string label)
        {
            return new AttributeDetailsState(logic, schema)
            {
                TransientNote = "临时",
                Child = new AttributeDetailsState(logic, schema) { Label = label, TransientNote = "深层临时" }
            };
        }

        var root = new BaseAttributesState(logic, schema)
        {
            Score = LargeValue,
            SessionNote = "会话",
            Scratch = Branch("临时路径"),
            Details = Branch("详情")
        };
        root.Scratch.Rank = 8;
        root.Items.Add(Branch("第一项"));
        root.Items.Add(Branch("第二项"));
        root.Slots.Add("01", Branch("槽位"));
        root.Counters.Add("余额", -LargeValue);

        var snapshot = root.CaptureFull();
        root.Score = 1;
        root.Details.Child!.Label = "已修改";
        root.Items[0].Child!.Label = "已修改";
        root.Items.RemoveAt(1);
        root.Slots["01"].Child!.Label = "已修改";
        root.Counters.Clear();

        Require(snapshot.Fields.Count == 5 && !snapshot.Fields.ContainsKey(BaseAttributes.ScratchFieldNumber) &&
            !snapshot.Fields.ContainsKey(BaseAttributes.SessionNoteFieldNumber), "快照应排除临时字段及 Scratch 整棵子树。");

        JsonObject ExpectedBranch(string label) => new()
        {
            [AttributeDetails.ChildFieldNumber.ToString()] = new JsonObject
            {
                [AttributeDetails.LabelFieldNumber.ToString()] = label
            }
        };

        CheckJson(snapshot, BaseAttributes.DetailsFieldNumber, ExpectedBranch("详情"));
        CheckJson(snapshot, BaseAttributes.ItemsFieldNumber, new JsonArray(ExpectedBranch("第一项"), ExpectedBranch("第二项")));
        CheckJson(snapshot, BaseAttributes.SlotsFieldNumber, new JsonArray(new JsonArray("01", ExpectedBranch("槽位"))));

        var restored = new BaseAttributesState(logic, schema);
        restored.RestoreFull(snapshot);
        Require(restored.HasScore && restored.Score == LargeValue && restored.Counters["余额"] == -LargeValue,
            "恢复应保留标量和 map 值的 64 位整数精度。");
        Require(!restored.HasScratch && !restored.HasSessionNote && restored.Details?.Child?.Label == "详情",
            "同类型节点应按各自路径恢复。");
        Require(restored.Items.Count == 2 && restored.Items[0].Child?.Label == "第一项" &&
            restored.Items[1].Child?.Label == "第二项" && restored.Slots["01"].Child?.Label == "槽位",
            "恢复应保留列表顺序、字符串键及其嵌套值。");
        Require(!restored.HasPersistentChanges, "恢复嵌套属性后根节点应保持干净。");
        restored.Slots["01"].Child!.Label = "恢复后修改";
        Require(restored.IsPersistentDirty(BaseAttributes.SlotsFieldNumber), "恢复的子节点应沿原路径标脏。");
        CheckJson(snapshot, BaseAttributes.SlotsFieldNumber, new JsonArray(new JsonArray("01", ExpectedBranch("槽位"))));
    }

    private static void CheckPresence(LogicThread logic, PropertySchema schema)
    {
        var root = new BaseAttributesState(logic, schema);
        _ = root.Tags.Count;
        _ = root.Counters.Count;
        var absent = root.CaptureFull();

        root.Score = 0;
        root.Tags.Clear();
        root.Counters.Clear();
        var present = root.CaptureFull();
        Require(absent.Fields.Count == 0 && present.Fields.Count == 3, "缺省字段应省略，显式默认值和空集合应占有字段编号。");
        CheckJson(present, BaseAttributes.TagsFieldNumber, new JsonArray());
        CheckJson(present, BaseAttributes.CountersFieldNumber, new JsonArray());

        var fields = new Dictionary<int, ByteString>(present.Fields);
        var copied = new PropertySnapshot(fields);
        fields.Clear();
        if (copied.Fields is IDictionary<int, ByteString> exposed)
        {
            try
            {
                exposed.Remove(BaseAttributes.ScoreFieldNumber);
                throw new Exception("Fields 允许移除快照字段。");
            }
            catch (NotSupportedException)
            {
                // 只读字典可以实现 IDictionary，但必须拒绝写操作。
            }
        }

        var restored = new BaseAttributesState(logic, schema);
        restored.RestoreFull(copied);
        Require(restored.HasScore && restored.Score == 0 && restored.HasTags && restored.Tags.Count == 0 &&
            restored.HasCounters && restored.Counters.Count == 0 && !restored.HasPersistentChanges,
            "独立快照应恢复显式零值和显式空集合，并保持干净。");
        restored.RestoreFull(absent);
        Require(!restored.HasScore && !restored.HasTags && !restored.HasCounters && !restored.HasPersistentChanges,
            "恢复缺省快照应移除原有持久字段及存在标记。");
    }

    private static void CheckInvalidRestore(LogicThread logic, PropertySchema schema)
    {
        var item = new AttributeDetailsState(logic, schema) { Label = "原元素" };
        var root = new BaseAttributesState(logic, schema) { Title = "原值", SessionNote = "临时值" };
        root.Items.Add(item);
        var version = root.ChangeVersion;
        var invalid = new PropertySnapshot(new Dictionary<int, ByteString>
        {
            [BaseAttributes.TitleFieldNumber] = ByteString.CopyFromUtf8("\"替换值\""),
            [BaseAttributes.ItemsFieldNumber] = ByteString.CopyFromUtf8($"[{{}},{{\"{AttributeDetails.RankFieldNumber}\":[]}}]")
        });

        try
        {
            root.RestoreFull(invalid);
        }
        catch (Exception)
        {
            Require(root.Title == "原值" && root.SessionNote == "临时值" && root.Items.Count == 1 &&
                root.Items[0] == item && item.Label == "原元素", "解析失败改变了现有属性或列表元素。");
            Require(root.ChangeVersion == version && root.IsPersistentDirty(BaseAttributes.TitleFieldNumber) &&
                root.IsPersistentDirty(BaseAttributes.ItemsFieldNumber), "解析失败改变了现有版本或脏标记。");
            item.Label = "仍然挂载";
            Require(root.ChangeVersion > version, "解析失败使原元素失去了父关联。");
            return;
        }

        throw new Exception("恢复接受了 rank 值为数组的持久字段。");
    }

    private static void CheckJson(PropertySnapshot snapshot, int number, JsonNode expected)
    {
        var actual = JsonNode.Parse(snapshot.Fields[number].Span);
        Require(JsonNode.DeepEquals(actual, expected), $"字段 {number} 的 JSON 内容不符，预期 {expected}，实际 {actual}。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
