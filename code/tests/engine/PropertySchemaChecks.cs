using Google.Protobuf.WellKnownTypes;
using TGame.Business.Properties;
using TGame.Server.Engine;
using TGame.Server.Logic;
using static TGame.Server.Engine.PropertyVisibility;

internal static class PropertySchemaChecks
{
    public static void Run()
    {
        var schema = BusinessPropertySchema.Create();
        var root = BaseAttributes.Descriptor;
        var details = AttributeDetails.Descriptor;

        Equal(new PropertyLabels(null, null), schema.Declared(root.FindFieldByNumber(5)));
        Equal(new PropertyLabels(false, Owner), schema.Declared(root.FindFieldByNumber(4)));
        Equal(new PropertyLabels(true, null), schema.Declared(root.FindFieldByNumber(2)));
        Equal(new PropertyLabels(null, null), schema.Declared(details.FindFieldByNumber(1)));
        Equal(new PropertyLabels(false, null), schema.Declared(details.FindFieldByNumber(2)));
        Equal(new PropertyLabels(true, AllClients), schema.Declared(details.FindFieldByNumber(3)));

        Equal(new EffectivePropertyLabels(true, Owner), schema.Resolve(root, 1));
        Equal(new EffectivePropertyLabels(true, ServerOnly), schema.Resolve(root, 2));
        Equal(new EffectivePropertyLabels(false, ServerOnly), schema.Resolve(root, 5));
        foreach (int child in new[] { 1, 3 })
        {
            Equal(new EffectivePropertyLabels(true, AllClients), schema.Resolve(root, 3, child));
            Equal(new EffectivePropertyLabels(false, Owner), schema.Resolve(root, 4, child));
        }

        Equal(new EffectivePropertyLabels(false, AllClients), schema.Resolve(root, 3, 2));
        Equal(new EffectivePropertyLabels(false, Owner), schema.Resolve(root, 4, 2));
        CheckCollectionPaths();
        Console.WriteLine("PASS property declarations and effective labels along nested and collection paths.");
    }

    private static void CheckCollectionPaths()
    {
        var root = Struct.Descriptor;
        var fields = root.FindFieldByNumber(Struct.FieldsFieldNumber);
        var list = Value.Descriptor.FindFieldByNumber(Value.ListValueFieldNumber);
        var schema = new PropertySchema(field =>
        {
            if (field == fields)
            {
                return new(true, AllClients);
            }

            if (field == list)
            {
                return new(null, Owner);
            }

            return default;
        });
        schema.RegisterRoot(root);

        // Struct.fields 的 map 值与 ListValue.values 的重复元素都指向 Value。
        Equal(new EffectivePropertyLabels(true, AllClients),
            schema.Resolve(root, Struct.FieldsFieldNumber, Value.StringValueFieldNumber));
        Equal(new EffectivePropertyLabels(true, Owner),
            schema.Resolve(root, Struct.FieldsFieldNumber, Value.ListValueFieldNumber,
                ListValue.ValuesFieldNumber, Value.StringValueFieldNumber));
    }

    private static void Equal<T>(T expected, T actual) where T : IEquatable<T>
    {
        if (!expected.Equals(actual))
        {
            throw new InvalidOperationException($"期望 {expected}，实际 {actual}。");
        }
    }
}
