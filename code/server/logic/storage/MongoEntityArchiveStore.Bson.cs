using System.Globalization;
using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using TGame.Transport;

namespace TGame.Server.Logic;

internal sealed partial class MongoEntityArchiveStore
{
    private static BsonDocument Encode(ArchiveWrite request)
    {
        var fields = new BsonDocument();
        foreach (var (number, bytes) in request.Fields)
        {
            if (number <= 0)
            {
                throw Error(StatusCode.InvalidArgument, "Archive field numbers must be positive.");
            }

            fields.Add(number.ToString(CultureInfo.InvariantCulture), new BsonBinaryData(bytes.ToByteArray()));
        }

        return new BsonDocument
        {
            { "_id", request.EntityId },
            { "entityType", request.EntityType },
            { "schemaVersion", request.SchemaVersion },
            { "version", request.ExpectedVersion + 1 },
            { "fields", fields }
        };
    }

    private static ArchiveRecord Decode(BsonValue value, string id)
    {
        if (value is not BsonDocument document ||
            document.GetValue("_id", BsonNull.Value) is not BsonString storedId ||
            storedId.Value != id ||
            document.GetValue("entityType", BsonNull.Value) is not BsonString type ||
            string.IsNullOrWhiteSpace(type.Value) ||
            document.GetValue("fields", BsonNull.Value) is not BsonDocument fields)
        {
            throw InvalidRecord();
        }

        long schema = ReadPositiveInteger(document, "schemaVersion");
        if (schema > int.MaxValue)
        {
            throw InvalidRecord();
        }

        var record = new ArchiveRecord
        {
            EntityId = id,
            EntityType = type.Value,
            SchemaVersion = (int)schema,
            Version = ReadPositiveInteger(document, "version")
        };
        foreach (var field in fields)
        {
            if (!int.TryParse(field.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                number <= 0 ||
                number.ToString(CultureInfo.InvariantCulture) != field.Name ||
                record.Fields.ContainsKey(number) ||
                field.Value is not BsonBinaryData bytes ||
                bytes.SubType != BsonBinarySubType.Binary)
            {
                throw InvalidRecord();
            }

            record.Fields.Add(number, ByteString.CopyFrom(bytes.Bytes));
        }

        return record;
    }

    private static long ReadPositiveInteger(BsonDocument document, string name)
    {
        var value = document.GetValue(name, BsonNull.Value);
        if (value.BsonType is not (BsonType.Int32 or BsonType.Int64) || value.ToInt64() <= 0)
        {
            throw InvalidRecord();
        }

        return value.ToInt64();
    }

    private static void ValidateIdentity(string? id, string? type)
    {
        if (!IdText.IsValid(id) || string.IsNullOrWhiteSpace(type))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid persistent entity identity.");
        }
    }

    private static RpcException InvalidRecord() => Error(StatusCode.DataLoss, "Malformed MongoDB archive or command reply.");

    private static RpcException Error(StatusCode code, string detail) => new(new Status(code, detail));
}
