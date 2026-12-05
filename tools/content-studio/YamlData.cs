using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

static class YamlData
{
    private static YamlMappingNode Parse(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
        var yaml = new YamlStream();
        yaml.Load(reader);
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode document)
        {
            throw new InvalidDataException("配置文件须为单个 YAML 映射。");
        }
        return document;
    }

    public static bool Includes(SortedDictionary<string, byte[]> files, string name, string target, HashSet<string> visited)
    {
        if (!visited.Add(name) || !files.TryGetValue(name, out var bytes))
        {
            return false;
        }
        if (!Parse(bytes).Children.TryGetValue("include", out var node) || node is not YamlSequenceNode includes)
        {
            return false;
        }
        return includes.Children.OfType<YamlScalarNode>().Select(item => item.Value + ".yaml")
            .Any(child => child == target || Includes(files, child, target, visited));
    }

    public static JsonObject Mapping(SortedDictionary<string, byte[]> files, string name, string root)
    {
        if (!files.TryGetValue(name, out var bytes))
        {
            return new JsonObject();
        }
        if (!Parse(bytes).Children.TryGetValue(root, out var node) || node is not YamlMappingNode)
        {
            throw new InvalidDataException($"{name} 缺少映射 {root}。");
        }
        return ToJson(node, 0)!.AsObject();
    }

    private static JsonNode? ToJson(YamlNode node, int depth)
    {
        if (depth > 64 || !node.Anchor.IsEmpty || !node.Tag.IsEmpty)
        {
            throw new InvalidDataException("当前编辑器不支持带锚点、显式标签或嵌套过深的内容。");
        }
        if (node is YamlSequenceNode sequence)
        {
            return new JsonArray(sequence.Children.Select(child => ToJson(child, depth + 1)).ToArray());
        }
        if (node is YamlMappingNode mapping)
        {
            var result = new JsonObject();
            foreach (var (key, value) in mapping.Children)
            {
                if (key is not YamlScalarNode scalar || scalar.Value is null)
                {
                    throw new InvalidDataException("内容键须为标量。");
                }
                result.Add(scalar.Value, ToJson(value, depth + 1));
            }
            return result;
        }
        var leaf = (YamlScalarNode)node;
        if (leaf.Style == ScalarStyle.Plain && leaf.Value is { Length: > 0 } raw)
        {
            if (int.TryParse(raw, out var number) && number.ToString() == raw)
            {
                return JsonValue.Create(number);
            }
            if (raw is "true" or "false")
            {
                return JsonValue.Create(raw == "true");
            }
        }
        return JsonValue.Create(leaf.Value);
    }

    // 复用未改节点，未知映射和标量随所属记录保留。
    private static YamlNode FromJson(JsonNode? value, YamlNode? previous)
    {
        if (previous != null && JsonNode.DeepEquals(value, ToJson(previous, 0)))
        {
            return previous;
        }
        if (value is JsonObject obj)
        {
            var result = new YamlMappingNode();
            foreach (var (key, child) in obj)
            {
                YamlNode? old = null;
                (previous as YamlMappingNode)?.Children.TryGetValue(key, out old);
                result.Add(key, FromJson(child, old));
            }
            return result;
        }
        if (value is JsonArray array)
        {
            var result = new YamlSequenceNode();
            for (int index = 0; index < array.Count; index++)
            {
                var old = (previous as YamlSequenceNode)?.Children.ElementAtOrDefault(index);
                result.Add(FromJson(array[index], old));
            }
            return result;
        }
        if (value?.GetValueKind() == JsonValueKind.String)
        {
            return new YamlScalarNode(value.GetValue<string>()) { Style = ScalarStyle.DoubleQuoted };
        }
        return new YamlScalarNode(value?.ToJsonString() ?? "null");
    }

    public static byte[] Replace(byte[]? original, string root, JsonObject data)
    {
        var document = original == null ? new YamlMappingNode() : Parse(original);
        document.Children.TryGetValue(root, out var previous);
        var updated = FromJson(data, previous);
        if (original != null && ReferenceEquals(updated, previous))
        {
            return original;
        }
        document.Children[root] = updated;
        using var output = new StringWriter();
        new YamlStream(new YamlDocument(document)).Save(output, assignAnchors: false);
        return Encoding.UTF8.GetBytes(output.ToString());
    }
}
