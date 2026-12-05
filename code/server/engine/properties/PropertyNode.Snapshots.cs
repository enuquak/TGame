using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace TGame.Server.Engine;

public abstract partial class PropertyNode
{
    private const int SnapshotMaxDepth = 1000;

    private static readonly JsonSerializerOptions SnapshotScalars = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static readonly JsonDocumentOptions SnapshotJson = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = SnapshotMaxDepth
    };

    public PropertySnapshot CaptureFull() => Capture(null);

    public PropertySnapshot CaptureVisible(bool owner) =>
        Capture(owner ? PropertyVisibility.Owner : PropertyVisibility.AllClients);

    private PropertySnapshot Capture(PropertyVisibility? audience)
    {
        Logic.VerifyAccess();
        var fields = new Dictionary<int, ByteString>();
        foreach (int number in values.Keys)
        {
            if (TryCaptureField(number, out var bytes, audience))
            {
                fields.Add(number, bytes);
            }
        }

        return new PropertySnapshot(fields);
    }

    internal bool TryCaptureField(int number, out ByteString bytes, PropertyVisibility? audience = null)
    {
        Logic.VerifyAccess();
        bytes = ByteString.Empty;
        if (!HasField(number))
        {
            return false;
        }

        var labels = Labels(number);
        if (!Included(labels, audience))
        {
            return false;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = SnapshotMaxDepth }))
        {
            WriteSnapshotField(writer, Descriptor.FindFieldByNumber(number), labels, values[number], audience);
        }

        bytes = ByteString.CopyFrom(buffer.WrittenSpan);
        return true;
    }

    private static bool Included(EffectivePropertyLabels labels, PropertyVisibility? audience) =>
        audience is { } minimum ? labels.Visibility >= minimum : labels.Persistent;

    private static void WriteSnapshotField(Utf8JsonWriter writer, FieldDescriptor field,
        EffectivePropertyLabels labels, object value, PropertyVisibility? audience)
    {
        if (!field.IsRepeated)
        {
            WriteSnapshotValue(writer, field, labels, value, audience);
            return;
        }

        var collection = (PropertyCollection)value;
        writer.WriteStartArray();
        if (field.IsMap)
        {
            var keyField = field.MessageType.FindFieldByName("key");
            var valueField = field.MessageType.FindFieldByName("value");
            foreach (var (key, item) in collection.ExportElements())
            {
                writer.WriteStartArray();
                WriteSnapshotValue(writer, keyField, labels, key!, audience);
                WriteSnapshotValue(writer, valueField, labels, item, audience);
                writer.WriteEndArray();
            }
        }
        else
        {
            foreach (var (_, item) in collection.ExportElements())
            {
                WriteSnapshotValue(writer, field, labels, item, audience);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteSnapshotValue(Utf8JsonWriter writer, FieldDescriptor field,
        EffectivePropertyLabels labels, object value, PropertyVisibility? audience)
    {
        if (field.FieldType == FieldType.Bytes)
        {
            writer.WriteBase64StringValue(((ByteString)value).Span);
            return;
        }

        if (field.FieldType != FieldType.Message)
        {
            JsonSerializer.Serialize(writer, value, SnapshotScalarType(field), SnapshotScalars);
            return;
        }

        var child = (PropertyNode)value;
        writer.WriteStartObject();
        foreach (var (number, item) in child.values)
        {
            var member = child.Descriptor.FindFieldByNumber(number);
            var effective = child.Schema.ResolveField(labels, member);
            if (Included(effective, audience) && child.HasField(number))
            {
                writer.WritePropertyName(number.ToString(CultureInfo.InvariantCulture));
                WriteSnapshotField(writer, member, effective, item, audience);
            }
        }

        writer.WriteEndObject();
    }

    public void RestoreFull(PropertySnapshot snapshot)
    {
        VerifyMutation();
        if (!isRoot)
        {
            throw new InvalidOperationException("A full property snapshot must be restored on the entity's root.");
        }

        ArgumentNullException.ThrowIfNull(snapshot);
        var staged = NewSnapshotNode();
        foreach (var (number, bytes) in snapshot.Fields)
        {
            var field = staged.SnapshotField(number);
            var labels = Schema.ResolveField(null, field);
            if (labels.Persistent)
            {
                using var document = JsonDocument.Parse(bytes.Memory, SnapshotJson);
                staged.ReadSnapshotField(field, labels, document.RootElement);
            }
        }

        InstallSnapshot(staged);
    }

    private FieldDescriptor SnapshotField(int number) => Descriptor.FindFieldByNumber(number)
        ?? throw new InvalidDataException($"{Descriptor.FullName} 没有编号为 {number} 的字段。");

    private void ReadSnapshotField(FieldDescriptor field, EffectivePropertyLabels labels, JsonElement json)
    {
        int number = field.FieldNumber;
        if (!field.IsRepeated)
        {
            var value = ReadSnapshotValue(number, field, labels, json);
            if (value is PropertyNode child)
            {
                AttachChild(number, child);
            }

            values.Add(number, value);
            return;
        }

        var elements = json.EnumerateArray();
        var collection = SnapshotCollection(number);
        collection.MakeEmpty();
        if (!field.IsMap)
        {
            foreach (var item in elements)
            {
                collection.AddRestored(null, ReadSnapshotValue(number, field, labels, item));
            }

            return;
        }

        var keyField = field.MessageType.FindFieldByName("key");
        var valueField = field.MessageType.FindFieldByName("value");
        foreach (var pair in elements)
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2)
            {
                throw new InvalidDataException($"{field.FullName} 的 map 条目必须包含键和值。");
            }

            var key = ReadSnapshotValue(number, keyField, labels, pair[0]);
            var value = ReadSnapshotValue(number, valueField, labels, pair[1]);
            collection.AddRestored(key, value);
        }
    }

    private object ReadSnapshotValue(int number, FieldDescriptor field, EffectivePropertyLabels labels, JsonElement json)
    {
        if (field.FieldType == FieldType.Bytes)
        {
            return ByteString.CopyFrom(json.GetBytesFromBase64());
        }

        if (field.FieldType != FieldType.Message)
        {
            var scalar = json.Deserialize(SnapshotScalarType(field), SnapshotScalars)
                ?? throw new InvalidDataException($"{field.FullName} 不能为 null。");
            if (json.ValueKind == JsonValueKind.Number &&
                (scalar is double d && !double.IsFinite(d) || scalar is float f && !float.IsFinite(f)))
            {
                throw new InvalidDataException($"{field.FullName} 超出浮点数范围。");
            }

            return scalar;
        }

        var child = NewSnapshotChild(number);
        foreach (var property in json.EnumerateObject())
        {
            string name = property.Name;
            if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int childNumber) ||
                childNumber.ToString(CultureInfo.InvariantCulture) != name)
            {
                throw new InvalidDataException($"{field.FullName} 的子字段编号无效：{name}。");
            }

            var member = child.SnapshotField(childNumber);
            var effective = Schema.ResolveField(labels, member);
            if (effective.Persistent)
            {
                child.ReadSnapshotField(member, effective, property.Value);
            }
        }

        return child;
    }

    private static Type SnapshotScalarType(FieldDescriptor field) => field.FieldType switch
    {
        FieldType.Int32 or FieldType.SInt32 or FieldType.SFixed32 => typeof(int),
        FieldType.Int64 or FieldType.SInt64 or FieldType.SFixed64 => typeof(long),
        FieldType.UInt32 or FieldType.Fixed32 => typeof(uint),
        FieldType.UInt64 or FieldType.Fixed64 => typeof(ulong),
        FieldType.Float => typeof(float),
        FieldType.Double => typeof(double),
        FieldType.Bool => typeof(bool),
        FieldType.String => typeof(string),
        FieldType.Enum => field.EnumType.ClrType,
        _ => throw new InvalidDataException($"不支持快照字段类型 {field.FieldType}。")
    };
}
