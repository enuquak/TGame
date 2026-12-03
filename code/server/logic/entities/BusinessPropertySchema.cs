using Google.Protobuf.Reflection;
using TGame.Business.Properties;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public static class BusinessPropertySchema
{
    public static PropertySchema Create()
    {
        var schema = new PropertySchema(Read);
        foreach (var message in EntityStateReflection.Descriptor.MessageTypes)
        {
            if (message.GetOptions()?.GetExtension(PropertyOptionsExtensions.PropertyRoot) == true)
            {
                schema.RegisterRoot(message);
            }
        }

        return schema;
    }

    private static PropertyLabels Read(FieldDescriptor field)
    {
        var options = field.GetOptions();
        if (options is null)
        {
            return default;
        }

        bool? persistent = null;
        if (options.HasExtension(PropertyOptionsExtensions.Persistent))
        {
            persistent = options.GetExtension(PropertyOptionsExtensions.Persistent);
        }

        PropertyVisibility? visibility = null;
        if (options.HasExtension(PropertyOptionsExtensions.Visibility))
        {
            visibility = options.GetExtension(PropertyOptionsExtensions.Visibility) switch
            {
                Visibility.ServerOnly => PropertyVisibility.ServerOnly,
                Visibility.Owner => PropertyVisibility.Owner,
                Visibility.AllClients => PropertyVisibility.AllClients,
                _ => throw new InvalidDataException($"Invalid visibility on {field.FullName}.")
            };
        }

        return new PropertyLabels(persistent, visibility);
    }
}
