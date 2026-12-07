using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    private const int MailPageSize = 30;
    private static readonly FilterDefinitionBuilder<BsonDocument> MailFilter = Builders<BsonDocument>.Filter;
    private Task? mailIndex;

    private async Task EnsureMailIndexAsync(IMongoCollection<BsonDocument> box, CancellationToken stop)
    {
        Task creating;
        lock (gate)
        {
            if (mailIndex == null || mailIndex.IsFaulted || mailIndex.IsCanceled)
            {
                var keys = Builders<BsonDocument>.IndexKeys.Ascending("recipient").Ascending("deleted")
                    .Descending("created").Descending("_id");
                mailIndex = box.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys), cancellationToken: stop);
            }
            creating = mailIndex;
        }
        await creating.WaitAsync(stop);
    }

    internal Task<MailboxResult> MailAsync(StoredMailboxRequest request, CancellationToken stop) =>
        ConfirmAsync(async storage =>
        {
            var owner = request.Owner;
            var cmd = request.Command;
            if (!IdText.IsValid(owner) || cmd is null)
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid mailbox owner or command.");
            }

            var box = storage.Mail;
            await EnsureMailIndexAsync(box, stop);
            var own = MailFilter.Eq("recipient", owner);
            if (cmd.Operation == MailOperation.List)
            {
                if (config.WelcomeMail is { } gift)
                {
                    await DeliverAsync(box, "welcome/" + owner, owner, "", gift.Subject, gift.Body,
                        gift.ItemId, gift.Quantity, false, stop);
                }
                return await ListMailAsync(box, own, cmd.MailId, stop);
            }

            if (cmd.Operation == MailOperation.Send)
            {
                AccountDirectory.ValidateRequestId(cmd.RequestId);
                if (!IdText.IsValid(cmd.Recipient) || !ValidText(cmd.Subject, 80) || !ValidText(cmd.Body, 1000))
                {
                    throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid recipient, subject or message.");
                }
                var recipient = MailFilter.Eq("playerId", cmd.Recipient) & MailFilter.Ne("soulId", "");
                if (!await storage.Characters.Find(recipient).AnyAsync(stop))
                {
                    throw AccountDirectory.Error(StatusCode.NotFound, "Recipient does not exist.");
                }

                var sent = await DeliverAsync(box, owner + "/" + cmd.RequestId, cmd.Recipient, owner,
                    cmd.Subject, cmd.Body, "", 0, true, stop);
                return MailResult(sent);
            }

            if (string.IsNullOrWhiteSpace(cmd.MailId) || cmd.MailId.Length > 200)
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid mail ID.");
            }
            var selected = own & MailFilter.Eq("_id", cmd.MailId);
            if (cmd.Operation == MailOperation.Delete)
            {
                var canDelete = MailFilter.Eq("quantity", 0) | MailFilter.Eq("claimed", true);
                var deleted = await box.UpdateOneAsync(selected & canDelete,
                    Builders<BsonDocument>.Update.Set("deleted", true), cancellationToken: stop);
                if (deleted.MatchedCount != 1)
                {
                    throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Claim attachments before deleting mail.");
                }
                return new MailboxResult();
            }

            var live = selected & MailFilter.Eq("deleted", false);
            var change = Builders<BsonDocument>.Update.Set("read", true);
            if (cmd.Operation == MailOperation.Claim)
            {
                live &= MailFilter.Gt("quantity", 0);
                if (request.ConfirmClaim)
                {
                    change = change.Set("claimed", true);
                }
            }
            else if (cmd.Operation != MailOperation.Read)
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Unknown mail operation.");
            }
            var row = await box.FindOneAndUpdateAsync(live, change,
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, stop);
            return MailResult(row ?? throw AccountDirectory.Error(StatusCode.NotFound, "Mail or attachment is unavailable."));
        });

    private static bool ValidText(string value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum &&
        value.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t');

    internal Task DeliverFairPrizeAsync(string owner, GameLetter prize, CancellationToken stop) =>
        ConfirmAsync(storage => DeliverAsync(storage.Mail, prize.Id, owner, "", prize.Subject, prize.Body,
            prize.ItemId, prize.Quantity, true, stop));

    private static async Task<BsonDocument> DeliverAsync(IMongoCollection<BsonDocument> box, string id,
        string recipient, string sender, string subject, string body, string itemId, int quantity,
        bool verifyPayload, CancellationToken stop)
    {
        var filter = MailFilter.Eq("_id", id);
        var update = Builders<BsonDocument>.Update.SetOnInsert("recipient", recipient)
            .SetOnInsert("sender", sender).SetOnInsert("subject", subject).SetOnInsert("body", body)
            .SetOnInsert("item", itemId).SetOnInsert("quantity", quantity)
            .SetOnInsert("created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .SetOnInsert("read", false).SetOnInsert("claimed", false).SetOnInsert("deleted", false);
        BsonDocument row;
        try
        {
            row = await box.FindOneAndUpdateAsync(filter, update,
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After }, stop);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            row = await box.Find(filter).FirstAsync(stop);
        }
        if (verifyPayload &&
            (row["recipient"] != recipient ||
             row["sender"] != sender ||
             row["subject"] != subject ||
             row["body"] != body ||
             row["item"] != itemId ||
             row["quantity"] != quantity))
        {
            throw AccountDirectory.Error(StatusCode.AlreadyExists, "Mail request is bound to another message.");
        }
        return row;
    }

    private static async Task<MailboxResult> ListMailAsync(IMongoCollection<BsonDocument> box,
        FilterDefinition<BsonDocument> own, string cursor, CancellationToken stop)
    {
        var filter = own & MailFilter.Eq("deleted", false);
        if (cursor.Length > 0)
        {
            var last = await box.Find(own & MailFilter.Eq("_id", cursor)).FirstOrDefaultAsync(stop)
                ?? throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid mail cursor.");
            var stamp = last["created"].AsInt64;
            filter &= MailFilter.Lt("created", stamp) |
                (MailFilter.Eq("created", stamp) & MailFilter.Lt("_id", cursor));
        }

        var sort = Builders<BsonDocument>.Sort.Descending("created").Descending("_id");
        var rows = await box.Find(filter).Sort(sort).Limit(MailPageSize + 1).ToListAsync(stop);
        var result = new MailboxResult();
        result.Letters.AddRange(rows.Take(MailPageSize).Select(Letter));
        if (rows.Count > MailPageSize)
        {
            result.NextCursor = result.Letters[^1].Id;
        }
        return result;
    }

    private static MailboxResult MailResult(BsonDocument row)
    {
        var result = new MailboxResult();
        result.Letters.Add(Letter(row));
        return result;
    }

    private static GameLetter Letter(BsonDocument row) => new()
    {
        Id = row["_id"].AsString, Sender = row["sender"].AsString,
        Subject = row["subject"].AsString, Body = row["body"].AsString,
        ItemId = row["item"].AsString, Quantity = row["quantity"].AsInt32,
        HasRead = row["read"].AsBoolean, Claimed = row["claimed"].AsBoolean, Created = row["created"].AsInt64
    };
}
