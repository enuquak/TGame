using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static class PropertyMapChecks
{
    internal static async Task RunAsync()
    {
        var schema = BusinessPropertySchema.Create();
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        await logic.InvokeAsync(() =>
        {
            CheckCounters(new BaseAttributesState(logic, schema));
            CheckSlots(new BaseAttributesState(logic, schema), logic, schema);
            return Task.CompletedTask;
        });
    }

    private static void CheckCounters(BaseAttributesState root)
    {
        var counters = root.Counters;
        var version = root.ChangeVersion;
        Require(!counters.IsPresent && !root.HasCounters && counters.Count == 0, "读取空 map 应保留缺省状态。");
        Reject<ArgumentNullException>(() => counters[null!] = 1);
        Require(!counters.Remove("缺失") && !root.HasCounters && root.ChangeVersion == version,
            "非法键和移除缺失键都不应改变缺省状态。");

        counters.Clear();
        Require(counters.IsPresent && root.HasCounters && root.ChangeVersion > version &&
            root.IsPersistentDirty(BaseAttributes.CountersFieldNumber), "首次清空应设置存在标记并标脏。");
        version = root.ChangeVersion;
        counters.Clear();
        Require(root.ChangeVersion == version, "重复清空不应标脏。");

        var keys = counters.Keys;
        var values = counters.Values;
        counters.Add("次数", 0);
        Require(counters.ContainsKey("次数") && root.ChangeVersion > version, "添加默认值应保留键并标脏。");
        version = root.ChangeVersion;
        counters["次数"] = 0;
        Reject<ArgumentException>(() => counters.Add("次数", 7));
        Require(counters["次数"] == 0 && root.ChangeVersion == version, "相同值或重复键改变了原状态。");
        counters["次数"] = 2;
        Require(counters.TryGetValue("次数", out var count) && count == 2 && root.ChangeVersion > version,
            "索引器替换应更新值并标脏。");
        version = root.ChangeVersion;
        Require(counters.Remove("次数") && root.ChangeVersion > version && root.HasCounters &&
            !counters.TryGetValue("次数", out _), "删除最后一个键应标脏并保留存在标记。");

        counters["新键"] = 3;
        using var pairs = counters.GetEnumerator();
        using var keyIterator = keys.GetEnumerator();
        using var valueIterator = values.GetEnumerator();
        Require(pairs.MoveNext() && pairs.Current.Equals(KeyValuePair.Create("新键", 3L)) &&
            keyIterator.MoveNext() && keyIterator.Current == "新键" &&
            valueIterator.MoveNext() && valueIterator.Current == 3, "键、值和键值对枚举应反映当前内容。");

        root.ClearCounters();
        Require(!root.HasCounters && root.Counters.Count == 0, "清除字段应恢复缺省状态。");
        Reject<InvalidOperationException>(() => counters.Add("旧引用", 4));
        Reject<InvalidOperationException>(() => keys.GetEnumerator());
        Reject<InvalidOperationException>(() => values.GetEnumerator());
        Reject<InvalidOperationException>(() => _ = pairs.Current);
        Reject<InvalidOperationException>(() => _ = keyIterator.Current);
        Reject<InvalidOperationException>(() => valueIterator.MoveNext());
    }

    private static void CheckSlots(BaseAttributesState root, LogicThread logic, PropertySchema schema)
    {
        var slots = root.Slots;
        var first = new AttributeDetailsState(logic, schema);
        var second = new AttributeDetailsState(logic, schema);
        var replacement = new AttributeDetailsState(logic, schema);
        slots.Add("主", first);
        slots["副"] = second;
        var version = root.ChangeVersion;
        Reject<ArgumentException>(() => slots.Add("主", replacement));
        Reject<ArgumentNullException>(() => slots["主"] = null!);
        Reject<InvalidOperationException>(() => slots["主"] = second);
        Reject<InvalidOperationException>(() => slots.Add("新", first));
        Require(slots.Count == 2 && slots["主"] == first && slots["副"] == second && root.ChangeVersion == version,
            "失败操作改变了键、值或版本。");
        first.Label = "仍绑定";
        Require(root.ChangeVersion > version, "挂载失败后旧值失去了父关联。");

        slots["主"] = replacement;
        version = root.ChangeVersion;
        first.Rank = 1;
        Require(root.ChangeVersion == version, "替换后旧值仍在通知宿主。");
        replacement.Label = "新值";
        Require(root.ChangeVersion > version && root.IsPersistentDirty(BaseAttributes.SlotsFieldNumber) &&
            !root.IsPersistentDirty(BaseAttributes.DetailsFieldNumber), "嵌套值变更应沿 Slots 路径传到根。");

        Require(slots.Remove("主"), "应能移除消息值。");
        version = root.ChangeVersion;
        replacement.Rank = 2;
        Require(root.ChangeVersion == version, "删除键后消息值仍在通知宿主。");
        slots.Clear();
        version = root.ChangeVersion;
        second.Rank = 3;
        Require(root.ChangeVersion == version && root.HasSlots && slots.Count == 0, "清空应解绑所有消息值。");

        slots.Add("复用", first);
        root.ClearSlots();
        version = root.ChangeVersion;
        first.Rank = 4;
        Require(root.ChangeVersion == version && !root.HasSlots, "清除字段应释放重新挂载的消息值。");
    }

    private static void Reject<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new Exception($"应抛出 {typeof(TException).Name}。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
