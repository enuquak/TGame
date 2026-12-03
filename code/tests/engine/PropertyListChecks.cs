using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static class PropertyListChecks
{
    internal static async Task RunAsync()
    {
        var schema = BusinessPropertySchema.Create();
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        await logic.InvokeAsync(() =>
        {
            var root = new BaseAttributesState(logic, schema);
            CheckTags(root);
            CheckItems(root, logic, schema);
            return Task.CompletedTask;
        });
    }

    private static void CheckTags(BaseAttributesState root)
    {
        var tags = root.Tags;
        var version = root.ChangeVersion;
        Require(!root.HasTags && !tags.IsPresent && tags.Count == 0, "读取空列表应保留缺省状态。");
        tags.Clear();
        Require(root.HasTags && tags.IsPresent && root.ChangeVersion > version, "首次清空应设置存在标记并标脏。");
        version = root.ChangeVersion;
        tags.Clear();
        Require(!tags.Remove("缺失") && root.ChangeVersion == version, "重复清空或移除缺失值不应标脏。");

        tags.Add("后");
        tags.Insert(0, "前");
        version = root.ChangeVersion;
        tags[1] = "末";
        Require(root.ChangeVersion > version && tags.SequenceEqual(["前", "末"]), "替换应标脏并保留顺序。");
        version = root.ChangeVersion;
        Reject<ArgumentNullException>(() => tags[0] = null!);
        Require(root.ChangeVersion == version && tags[0] == "前", "空值替换破坏了列表。");
        Require(tags.Remove("前") && root.ChangeVersion > version && tags.Single() == "末", "按值移除未生效。");

        using var iterator = tags.GetEnumerator();
        Require(iterator.MoveNext(), "枚举应能读取列表元素。");
        root.ClearTags();
        Require(!root.HasTags && root.Tags.Count == 0, "清除字段应恢复缺省状态。");
        Reject<InvalidOperationException>(() => tags.Add("旧引用"));
        Reject<InvalidOperationException>(() => _ = iterator.Current);
    }

    private static void CheckItems(BaseAttributesState root, LogicThread logic, PropertySchema schema)
    {
        var items = root.Items;
        var first = new AttributeDetailsState(logic, schema);
        var second = new AttributeDetailsState(logic, schema);
        var replacement = new AttributeDetailsState(logic, schema);
        items.Add(first);
        items.Add(second);
        var version = root.ChangeVersion;
        Reject<InvalidOperationException>(() => items[0] = second);
        Reject<InvalidOperationException>(() => items.Add(first));
        Reject<ArgumentOutOfRangeException>(() => items.Insert(3, replacement));
        Reject<ArgumentOutOfRangeException>(() => items[2] = replacement);
        Require(root.ChangeVersion == version && items.SequenceEqual([first, second]), "失败操作改变了列表或版本。");
        first.Label = "仍绑定";
        Require(root.ChangeVersion > version, "替换失败后旧元素失去了父关联。");
        version = root.ChangeVersion;
        second.Label = "仍绑定";
        Require(root.ChangeVersion > version, "重复挂载失败后元素失去了父关联。");

        items[0] = replacement;
        version = root.ChangeVersion;
        first.Label = "已替换";
        Require(root.ChangeVersion == version, "已替换的元素仍在通知宿主。");
        replacement.Label = "新元素";
        Require(root.ChangeVersion > version, "新元素未通知宿主。");

        items.RemoveAt(0);
        version = root.ChangeVersion;
        replacement.Rank = 1;
        Require(root.ChangeVersion == version && items.Single() == second, "按索引移除后仍有父关联。");
        items.Clear();
        version = root.ChangeVersion;
        second.Rank = 2;
        Require(root.ChangeVersion == version && root.HasItems && items.Count == 0, "清空列表应解绑并保留存在标记。");

        items.Add(first);
        root.ClearItems();
        version = root.ChangeVersion;
        first.Rank = 3;
        Require(root.ChangeVersion == version && !root.HasItems, "清除字段应释放子节点。");
        Reject<InvalidOperationException>(() => items.Clear());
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
