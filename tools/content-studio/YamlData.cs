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

    // 只换标量时按 YAML 源位置倒序替换，保留缩进、行尾、注释及同文件其他分区。
    private static bool CollectEdits(string source, YamlNode node, JsonNode? value, List<(int Start, int End, string Text)> edits)
    {
        if (JsonNode.DeepEquals(ToJson(node, 0), value))
        {
            return true;
        }
        if (node is YamlMappingNode mapping && value is JsonObject obj && mapping.Children.Count == obj.Count)
        {
            return obj.All(pair => mapping.Children.TryGetValue(pair.Key, out var child) && CollectEdits(source, child, pair.Value, edits));
        }
        if (node is YamlSequenceNode sequence && value is JsonArray array)
        {
            if (EditRows(source, sequence, array, edits))
            {
                return true;
            }
            return sequence.Children.Count == array.Count && sequence.Children
                .Select((child, index) => CollectEdits(source, child, array[index], edits)).All(success => success);
        }
        if (node is YamlScalarNode && value is JsonValue scalar)
        {
            var options = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            edits.Add((checked((int)node.Start.Index), checked((int)node.End.Index), scalar.ToJsonString(options)));
            return true;
        }
        return false;
    }

    // 任务步骤通常是每行一个流式映射。调序时复用整行，行尾注释随对应步骤移动。
    private static bool EditRows(string source, YamlSequenceNode sequence, JsonArray next,
        List<(int Start, int End, string Text)> edits)
    {
        if (sequence.Children.Count == 0 || next.Count == 0 ||
            sequence.Children.Any(row => row is not YamlMappingNode || row.Start.Line != row.End.Line))
        {
            return false;
        }

        var lines = new List<(int Start, int End, string Prefix, string Text, JsonNode? Value)>();
        foreach (var row in sequence.Children)
        {
            int start = checked((int)row.Start.Index);
            int end = checked((int)row.End.Index);
            int line = source.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
            int stop = source.IndexOf('\n', end);
            stop = stop == -1 ? source.Length : stop + 1;
            var prefix = source[line..start];
            if (prefix.Trim() != "-" || (lines.Count > 0 && line != lines[^1].End))
            {
                return false;
            }
            lines.Add((line, stop, prefix, source[line..stop], ToJson(row, 0)));
        }

        var old = sequence.Children.Select(row => ToJson(row, 0)).ToArray();
        bool reorder = next.Select((row, index) => index < old.Length && !JsonNode.DeepEquals(row, old[index]) &&
            old.Any(item => JsonNode.DeepEquals(item, row))).Any(move => move);
        if (next.Count == old.Length && !reorder)
        {
            return false;
        }

        var used = new HashSet<int>();
        var output = new StringBuilder();
        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        foreach (var row in next)
        {
            int index = Enumerable.Range(0, lines.Count).FirstOrDefault(i => !used.Contains(i) &&
                JsonNode.DeepEquals(lines[i].Value, row), -1);
            if (index >= 0)
            {
                used.Add(index);
                output.Append(lines[index].Text.TrimEnd('\r', '\n'));
            }
            else
            {
                output.Append(lines[0].Prefix).Append(row?.ToJsonString());
            }
            output.Append(newline);
        }
        if (!lines[^1].Text.EndsWith('\n'))
        {
            output.Length -= newline.Length;
        }
        edits.Add((lines[0].Start, lines[^1].End, output.ToString()));
        return true;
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
        if (original != null && previous != null)
        {
            List<(int Start, int End, string Text)> edits = [];
            bool bom = original.AsSpan().StartsWith(Encoding.UTF8.GetPreamble());
            var text = Encoding.UTF8.GetString(original, bom ? 3 : 0, original.Length - (bom ? 3 : 0));
            if (CollectEdits(text, previous, data, edits))
            {
                foreach (var edit in edits.OrderByDescending(item => item.Start))
                {
                    text = text.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.Text);
                }
                var bytes = Encoding.UTF8.GetBytes(bom ? "\uFEFF" + text : text);
                if (!JsonNode.DeepEquals(ToJson(Parse(bytes).Children[root], 0), data))
                {
                    throw new InvalidDataException("无法无损替换源节点，请检查源配置。");
                }
                return bytes;
            }
        }
        document.Children[root] = updated;
        using var output = new StringWriter();
        new YamlStream(new YamlDocument(document)).Save(output, assignAnchors: false);
        return Encoding.UTF8.GetBytes(output.ToString());
    }
}
