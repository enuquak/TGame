using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed class ChatStore(IMongoCollection<BsonDocument> characters)
{
    private readonly object gate = new();
    private readonly IMongoCollection<BsonDocument> messages =
        characters.Database.GetCollection<BsonDocument>(characters.CollectionNamespace.CollectionName + EntityStorageOptions.ChatCollectionSuffix);
    private Task? chatIndexes;

    internal async Task<ChatPage> ExecuteAsync(StoreChat request, GuildStore guilds, CancellationToken stop)
    {
        var cmd = request.Command ?? throw AccountDirectory.Error(StatusCode.InvalidArgument, "Missing chat command.");
        string? guildId = null;
        if (cmd.Channel == ChatChannel.Guild)
        {
            guildId = await guilds.FindGuildIdAsync(request.Sender, stop);
        }
        var scope = ChatScope.Resolve(request, guildId);
        await EnsureChatIndexesAsync(stop);
        if (cmd.Channel == ChatChannel.Private)
        {
            var recipient = Builders<BsonDocument>.Filter.Eq("playerId", cmd.Recipient) &
                Builders<BsonDocument>.Filter.Ne("soulId", "");
            if (!await characters.Find(recipient).AnyAsync(stop))
            {
                throw AccountDirectory.Error(StatusCode.NotFound, "Private recipient is unavailable.");
            }
        }

        return cmd.Send == null
            ? await ListChatAsync(messages, scope, cmd.After, stop)
            : await SendChatAsync(messages, scope, request, stop);
    }

    private Task EnsureChatIndexesAsync(CancellationToken stop)
    {
        lock (gate)
        {
            if (chatIndexes == null || chatIndexes.IsFaulted || chatIndexes.IsCanceled)
            {
                var keys = Builders<BsonDocument>.IndexKeys;
                chatIndexes = Task.WhenAll(
                    messages.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys.Ascending("scope").Ascending("sequence"),
                        new CreateIndexOptions { Unique = true }), cancellationToken: stop),
                    characters.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys.Ascending("playerId")), cancellationToken: stop));
            }
            return chatIndexes.WaitAsync(stop);
        }
    }

    private static ChatMessage ReadMessage(BsonDocument row) => new()
    {
        Id = row["_id"].AsString, Sequence = row["sequence"].AsInt64, Sender = row["sender"].AsString,
        SenderName = row["senderName"].AsString, Text = row["text"].AsString, Created = row["created"].AsInt64
    };

    private static async Task<ChatPage> SendChatAsync(IMongoCollection<BsonDocument> messages, ChatScope scope,
        StoreChat request, CancellationToken stop)
    {
        var send = request.Command.Send;
        var id = request.Sender + "/" + send.RequestId;
        var byId = new BsonDocument("_id", id);
        var room = new BsonDocument("scope", scope.Key);
        var descending = Builders<BsonDocument>.Sort.Descending("sequence");
        var page = new ChatPage { Scope = scope.Key, Label = scope.Label };

        // 以一次原子 insert 同时提交顺序与幂等键，适用于 standalone Mongo。
        // 竞争失败后重读尾部，读者已越过的游标以前不会出现迟到插入。
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var prior = await messages.Find(byId).FirstOrDefaultAsync(stop);
            if (prior != null)
            {
                if (prior["scope"].AsString != scope.Key || prior["text"].AsString != send.Text)
                {
                    throw AccountDirectory.Error(StatusCode.AlreadyExists, "Chat request was used for another message.");
                }
                page.Messages.Add(ReadMessage(prior));
                return page;
            }

            var last = await messages.Find(room).Sort(descending).Project(new BsonDocument("sequence", 1)).FirstOrDefaultAsync(stop);
            var row = new BsonDocument
            {
                { "_id", id }, { "scope", scope.Key }, { "sequence", checked((last?["sequence"].AsInt64 ?? 0L) + 1L) },
                { "sender", request.Sender }, { "senderName", string.IsNullOrWhiteSpace(request.SenderName) ? request.Sender : request.SenderName },
                { "text", send.Text }, { "created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
            };
            try
            {
                await messages.InsertOneAsync(row, cancellationToken: stop);
                page.Messages.Add(ReadMessage(row));
                return page;
            }
            catch (MongoWriteException error) when (error.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                // 同号重发和同频道末尾争抢都收敛到上面的重新读取。
            }
        }
    }

    private static async Task<ChatPage> ListChatAsync(IMongoCollection<BsonDocument> messages, ChatScope scope, string after,
        CancellationToken stop)
    {
        var filters = Builders<BsonDocument>.Filter;
        var room = filters.Eq("scope", scope.Key);
        if (after.Length > 0)
        {
            var saved = await messages.Find(room & filters.Eq("_id", after)).Project(new BsonDocument("sequence", 1))
                .FirstOrDefaultAsync(stop) ?? throw AccountDirectory.Error(StatusCode.InvalidArgument, "Unknown chat cursor.");
            room &= filters.Gt("sequence", saved["sequence"].AsInt64);
        }

        var rows = await messages.Find(room).SortBy(row => row["sequence"]).Limit(ChatScope.PageSize + 1).ToListAsync(stop);
        var page = new ChatPage { Scope = scope.Key, Label = scope.Label, NextCursor = after, HasMore = rows.Count > ChatScope.PageSize };
        page.Messages.Add(rows.Take(ChatScope.PageSize).Select(ReadMessage));
        if (page.Messages.Count > 0)
        {
            page.NextCursor = page.Messages[^1].Id;
        }
        return page;
    }
}
