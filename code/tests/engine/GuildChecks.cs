using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;
using TGame.Server.Logic;

internal static class GuildChecks
{
    internal static async Task RunAsync(int port)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var client = new MongoClient($"mongodb://127.0.0.1:{port}/?serverSelectionTimeoutMS=2000");
        var database = client.GetDatabase($"guild_check_{Guid.NewGuid():N}");
        var collection = database.GetCollection<BsonDocument>(new TGame.Server.Engine.EntityStorageOptions().GuildCollectionName);
        var goal = TestNodes.LoadConfiguration().Farm!.GuildHallBuilders;
        var store = new GuildStore(collection, goal);
        var second = new GuildStore(collection, goal);
        try
        {
            var create = Command(GuildOperation.Create, name: "River");
            var river = (await store.ExecuteAsync("101", create, stop.Token)).GuildId;
            Check((await second.ExecuteAsync("101", create, stop.Token)).GuildId == river);
            await Reject(StatusCode.AlreadyExists, () => store.ExecuteAsync("103", Command(GuildOperation.Create, name: "river"), stop.Token));
            var hill = (await second.ExecuteAsync("103", Command(GuildOperation.Create, name: "Hill"), stop.Token)).GuildId;
            async Task<bool> Join(GuildStore host, GuildCommand command)
            {
                try
                {
                    await host.ExecuteAsync("102", command, stop.Token);
                    return true;
                }
                catch (RpcException e) when (e.StatusCode == StatusCode.AlreadyExists)
                {
                    return false;
                }
            }
            var joinRiver = Command(GuildOperation.Join, river);
            var joinHill = Command(GuildOperation.Join, hill);
            var wins = await Task.WhenAll(Join(store, joinRiver), Join(second, joinHill));
            Check(wins.Count(success => success) == 1);
            var winningJoin = wins[0] ? joinRiver : joinHill;
            await second.ExecuteAsync("102", winningJoin, stop.Token);
            Check(await second.FindGuildIdAsync("102", stop.Token) == winningJoin.GuildId);
            var observer = await store.ExecuteAsync("104", Command(GuildOperation.Find, name: "River"), stop.Token);
            Check(observer.GuildId == river && observer.Members.Count == 0 && observer.Leader.Length == 0);
            Console.WriteLine("PASS Mongo guild unique name, racing admissions, durable retry and private roster.");
            var leader = wins[0] ? "101" : "103";
            var id = winningJoin.GuildId;
            await Reject(StatusCode.FailedPrecondition, () => store.ExecuteAsync(leader, Command(GuildOperation.Leave, id), stop.Token));
            await Reject(StatusCode.PermissionDenied, () => store.ExecuteAsync("104", Command(GuildOperation.Remove, id, target: "102"), stop.Token));
            await store.ExecuteAsync(leader, Command(GuildOperation.Transfer, id, target: "102"), stop.Token);
            await Reject(StatusCode.PermissionDenied, () => store.ExecuteAsync(leader, Command(GuildOperation.Remove, id, target: "102"), stop.Token));
            var kick = Command(GuildOperation.Remove, id, target: leader);
            await store.ExecuteAsync("102", kick, stop.Token);
            await second.ExecuteAsync("102", kick, stop.Token);
            Check(await second.FindGuildIdAsync(leader, stop.Token) == null);
            await second.ExecuteAsync("102", Command(GuildOperation.Leave, id), stop.Token);
            Check(await store.FindGuildIdAsync("102", stop.Token) == null);
            await Reject(StatusCode.NotFound, () => store.ExecuteAsync("104", Command(GuildOperation.Join, id), stop.Token));
            await store.ExecuteAsync("104", Command(GuildOperation.Create, name: wins[0] ? "River" : "Hill"), stop.Token);
            Console.WriteLine("PASS transfer, lost privileges, removal, last-member dissolution and name reuse.");
            await using var services = new TestServices();
            await services.Ids.InitializeAsync(stop.Token);
            await DistributedGateChecks.RunAsync(services, stop.Token, guilds: store);
        }
        finally
        {
            await client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    private static GuildCommand Command(GuildOperation op, string guild = "", string name = "", string target = "") =>
        new() { Operation = op, GuildId = guild, Name = name, Target = target, RequestId = Guid.NewGuid().ToString("N") };

    private static void Check(bool passed)
    {
        if (!passed)
        {
            throw new Exception("Guild invariant failed.");
        }
    }

    private static async Task Reject(StatusCode expected, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RpcException ex) when (ex.StatusCode == expected)
        {
            return;
        }
        throw new Exception($"Expected guild rejection {expected}.");
    }
}
