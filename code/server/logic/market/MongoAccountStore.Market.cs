using Google.Protobuf;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore : IMarketOrders
{
    private static IMongoCollection<BsonDocument> Orders(Collections storage) =>
        storage.Characters.Database.GetCollection<BsonDocument>(storage.Characters.CollectionNamespace.CollectionName + "_market");

    private static BsonDocument Encode(Listing row) => new()
    {
        { "_id", row.Order.Id }, { "seller", row.Order.Seller }, { "buyer", row.Order.Buyer },
        { "stage", (int)row.Order.Stage }, { "revision", row.Revision }, { "order", row.Order.ToByteArray() },
        { "sellerHost", row.SellerHost }, { "buyerHost", row.BuyerHost }, { "attempt", row.Attempt }
    };

    private static Listing DecodeOrder(BsonDocument doc) => new(MarketOrder.Parser.ParseFrom(doc["order"].AsByteArray),
        doc["sellerHost"].AsString, doc["buyerHost"].AsString, doc["attempt"].AsString, doc["revision"].ToInt64());

    public Task<Listing> InsertOrReadAsync(Listing row, CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var orders = Orders(storage);
        try
        {
            await orders.InsertOneAsync(Encode(row), cancellationToken: stop);
            return row;
        }
        catch (MongoWriteException error) when (error.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await orders.Find(new BsonDocument("_id", row.Order.Id)).FirstAsync(stop);
            return DecodeOrder(existing);
        }
    });

    public Task<Listing> ReadOrderAsync(string id, CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var doc = await Orders(storage).Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(stop);
        return doc == null ? throw AccountDirectory.Error(StatusCode.NotFound, "Order not found.") : DecodeOrder(doc);
    });

    public Task<bool> ReplaceAsync(Listing previous, Listing next, CancellationToken stop) => ConfirmAsync(async storage =>
    {
        var match = new BsonDocument { { "_id", previous.Order.Id }, { "revision", previous.Revision } };
        var reply = await Orders(storage).ReplaceOneAsync(match, Encode(next), cancellationToken: stop);
        return reply.ModifiedCount == 1;
    });

    public Task<List<Listing>> PageAsync(MarketAction action, string owner, string cursor, int limit, CancellationToken stop) =>
        ConfirmAsync(async storage =>
        {
            var f = Builders<BsonDocument>.Filter;
            var filter = f.Gt("_id", cursor);
            if (action == MarketAction.Browse)
            {
                filter &= f.Eq("stage", (int)MarketStage.Open);
            }
            else
            {
                if (owner.Length > 0)
                {
                    filter &= f.Eq("seller", owner) | f.Eq("buyer", owner);
                }
                if (action == MarketAction.Pending)
                {
                    filter &= f.In("stage", new[] { (int)MarketStage.Escrow, (int)MarketStage.Charging,
                        (int)MarketStage.Delivering, (int)MarketStage.Paying, (int)MarketStage.Returning });
                }
            }
            var docs = await Orders(storage).Find(filter).SortBy(doc => doc["_id"]).Limit(limit).ToListAsync(stop);
            return docs.Select(DecodeOrder).ToList();
        });
}
