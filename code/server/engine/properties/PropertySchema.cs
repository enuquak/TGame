using Google.Protobuf.Reflection;

namespace TGame.Server.Engine;

public enum PropertyVisibility
{
    ServerOnly,
    Owner,
    AllClients
}

public readonly record struct PropertyLabels(bool? Persistent, PropertyVisibility? Visibility);

public readonly record struct EffectivePropertyLabels(bool Persistent, PropertyVisibility Visibility);

public sealed class PropertySchema(Func<FieldDescriptor, PropertyLabels> read)
{
    private readonly HashSet<MessageDescriptor> roots = [];
    private readonly Dictionary<FieldDescriptor, PropertyLabels> declarations = [];

    public void RegisterRoot(MessageDescriptor root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (roots.Contains(root))
        {
            return;
        }

        var pending = new Dictionary<FieldDescriptor, PropertyLabels>();
        void Collect(MessageDescriptor message)
        {
            foreach (var field in message.Fields.InFieldNumberOrder())
            {
                if (declarations.ContainsKey(field) || pending.ContainsKey(field))
                {
                    continue;
                }

                pending.Add(field, read(field));
                if (ChildMessage(field) is { } child)
                {
                    Collect(child);
                }
            }
        }

        Collect(root);
        foreach (var (field, labels) in pending)
        {
            declarations.Add(field, labels);
        }

        roots.Add(root);
    }

    public PropertyLabels Declared(FieldDescriptor field) => declarations[field];

    public EffectivePropertyLabels Resolve(MessageDescriptor root, params int[] path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!roots.Contains(root))
        {
            throw new ArgumentException($"属性根类型尚未注册：{root.FullName}", nameof(root));
        }

        EffectivePropertyLabels? parent = null;
        var message = root;
        for (int index = 0; index < path.Length; index++)
        {
            var field = message.FindFieldByNumber(path[index])
                ?? throw new ArgumentException($"{message.FullName} 没有编号为 {path[index]} 的字段。", nameof(path));
            var effective = ResolveField(parent, field);
            if (index == path.Length - 1)
            {
                return effective;
            }

            parent = effective;
            message = ChildMessage(field)
                ?? throw new ArgumentException($"{field.FullName} 没有子字段。", nameof(path));
        }

        throw new ArgumentException("属性路径不能为空。", nameof(path));
    }

    public EffectivePropertyLabels ResolveField(EffectivePropertyLabels? parent, FieldDescriptor field)
    {
        var labels = Declared(field);
        if (parent is not { } ancestor)
        {
            return new(labels.Persistent ?? false, labels.Visibility ?? PropertyVisibility.ServerOnly);
        }

        bool persistent = ancestor.Persistent && labels.Persistent != false;
        var visibility = labels.Visibility ?? ancestor.Visibility;
        if (visibility > ancestor.Visibility)
        {
            visibility = ancestor.Visibility;
        }

        return new(persistent, visibility);
    }

    private static MessageDescriptor? ChildMessage(FieldDescriptor field)
    {
        if (field.IsMap)
        {
            // map 路径直接进入 value，跳过 protobuf 的合成条目。
            field = field.MessageType.FindFieldByName("value");
        }

        return field.FieldType == FieldType.Message ? field.MessageType : null;
    }
}
