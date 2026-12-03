using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static class NestedPropertyChecks
{
    // 业务根类型不能赋给 Child；用相同 descriptor 单独验证根节点的挂载限制。
    private sealed class Probe(LogicThread logic, PropertySchema schema, bool root)
        : PropertyNode(logic, schema, AttributeDetails.Descriptor, root)
    {
        public Probe? Child
        {
            get => GetNode<Probe>(AttributeDetails.ChildFieldNumber);
            set => SetNode(AttributeDetails.ChildFieldNumber, value);
        }
    }

    internal static async Task RunAsync()
    {
        var config = TestNodes.LoadConfiguration();
        var schema = BusinessPropertySchema.Create();
        await using var logic = new LogicThread(config);
        await using var other = new LogicThread(config);
        logic.Start();
        other.Start();
        await logic.InvokeAsync(() =>
        {
            CheckPathsAndDetach(logic, schema);
            CheckOwnership(logic, other, schema);
            return Task.CompletedTask;
        });
    }

    private static void CheckPathsAndDetach(LogicThread logic, PropertySchema schema)
    {
        var root = new BaseAttributesState(logic, schema);
        Require(!root.HasScratch && root.Scratch is null && !root.HasDetails && root.Details is null,
            "新根节点的嵌套属性应为空。");

        var leaf = new AttributeDetailsState(logic, schema);
        var branch = new AttributeDetailsState(logic, schema) { Child = leaf };
        root.Scratch = branch;
        var version = root.ChangeVersion;
        leaf.Rank = 1;
        Require(root.ChangeVersion > version && !root.HasPersistentChanges,
            "Scratch.Child.Rank 的变化应传到根，且受 Scratch 的非持久化标签限制。");

        root.Scratch = null;
        Require(!root.HasScratch && root.Scratch is null, "赋 null 应清除 Scratch。");
        root.Details = branch;
        version = root.ChangeVersion;
        leaf.Label = "持久值";
        Require(root.ChangeVersion > version && root.IsPersistentDirty(BaseAttributes.DetailsFieldNumber),
            "Details.Child.Label 的变化应传到 Details。");
        foreach (var field in BaseAttributes.Descriptor.Fields.InFieldNumberOrder())
        {
            if (field.FieldNumber != BaseAttributes.DetailsFieldNumber)
            {
                Require(!root.IsPersistentDirty(field.FieldNumber), $"无关顶层属性 {field.Name} 被标脏。");
            }
        }

        var replacement = new AttributeDetailsState(logic, schema);
        branch.Child = replacement;
        version = root.ChangeVersion;
        leaf.Label = "已替换";
        Require(root.ChangeVersion == version, "替换后旧子节点仍在通知根。");
        replacement.Label = "新值";
        Require(root.ChangeVersion > version, "替换后的新子节点未通知根。");

        root.ClearDetails();
        Require(!root.HasDetails && root.Details is null, "ClearDetails 应清除节点及其存在标记。");
        version = root.ChangeVersion;
        replacement.Label = "已清除";
        Require(root.ChangeVersion == version, "清除后旧子树仍在通知根。");
    }

    private static void CheckOwnership(LogicThread logic, LogicThread other, PropertySchema schema)
    {
        var old = new AttributeDetailsState(logic, schema);
        var held = new AttributeDetailsState(logic, schema);
        var target = new AttributeDetailsState(logic, schema) { Child = old };
        var source = new AttributeDetailsState(logic, schema) { Child = held };
        var root = new BaseAttributesState(logic, schema) { Details = target, Scratch = source };
        var version = root.ChangeVersion;
        Reject(() => target.Child = held, "同一个节点不能有两个父节点。");
        Require(source.Child == held && target.Child == old, "重复挂载破坏了原有引用。");

        var otherRoot = new BaseAttributesState(logic, schema);
        var otherChild = new AttributeDetailsState(logic, schema);
        otherRoot.Details = otherChild;
        Reject(() => otherRoot.Details = target, "不能把已挂载的节点移到另一个根。");
        Require(root.Details == target && otherRoot.Details == otherChild, "跨根挂载破坏了原有引用。");

        var foreign = new AttributeDetailsState(other, schema);
        Reject(() => target.Child = foreign, "不能挂载属于其他逻辑线程的节点。");
        Require(target.HasChild && target.Child == old && root.ChangeVersion == version,
            "挂载失败应保留旧值和根版本。");
        old.Label = "仍然挂载";
        Require(root.ChangeVersion > version, "挂载失败后旧节点失去了父关联。");

        root.ClearDetails();
        var tail = new AttributeDetailsState(logic, schema);
        old.Child = tail;
        Reject(() => old.Child = target, "不能把祖先挂到后代。");
        Require(target.Child == old && old.Child == tail, "拒绝环时应保留原有子树。");

        schema.RegisterRoot(AttributeDetails.Descriptor);
        var parent = new Probe(logic, schema, false);
        var previous = new Probe(logic, schema, false);
        var rootNode = new Probe(logic, schema, true);
        parent.Child = previous;
        Reject(() => parent.Child = rootNode, "不能把根节点挂为子节点。");
        Require(parent.Child == previous, "拒绝根节点时应保留旧值。");
    }

    private static void Reject(Action attach, string message)
    {
        try
        {
            attach();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        throw new Exception(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
