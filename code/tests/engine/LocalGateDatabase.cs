using MongoDB.Bson;
using MongoDB.Driver;
using TGame;

// 仅用于本进程启动的临时 MongoDB，保留与正常 Gate 一致的配置和账号认证路径。
internal static class LocalGateDatabase
{
    internal static async Task UseAsync(int port, CancellationToken stop, Func<ServerConfiguration, IMongoDatabase, Task> run)
    {
        var name = "local_gate_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        var variable = "TGAME_" + name;
        using var client = new MongoClient($"mongodb://127.0.0.1:{port}/?serverSelectionTimeoutMS=2000");
        var database = client.GetDatabase(name);
        var folder = Directory.CreateTempSubdirectory("tgame-local-gate-");
        bool created = false;
        try
        {
            await database.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "createUser", name }, { "pwd", password }, { "roles", new BsonArray { "readWrite" } }
            }, cancellationToken: stop);
            created = true;
            Environment.SetEnvironmentVariable(variable, password);
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "config"), "*.yaml"))
            {
                File.Copy(file, Path.Combine(folder.FullName, Path.GetFileName(file)));
            }
            var ops = Path.Combine(folder.FullName, "ops.yaml");
            File.WriteAllText(ops, File.ReadAllText(ops).Replace("127.0.0.1:37017", $"127.0.0.1:{port}")
                .Replace("guildCollectionName: guilds", "guildCollectionName: chat_check_guilds")
                .Replace("tgame_test", name).Replace("TGAME_DBMGR_MONGO_PASSWORD", variable));
            var config = ServerConfiguration.Load(Path.Combine(folder.FullName, "server.yaml"));
            if (config.Mongo?.Endpoint != $"127.0.0.1:{port}" || config.Mongo.DatabaseName != name)
            {
                throw new InvalidDataException("临时配置没有指向当前试玩库。");
            }
            await run(config, database);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            if (created)
            {
                await database.RunCommandAsync<BsonDocument>(new BsonDocument("dropAllUsersFromDatabase", 1));
                await client.DropDatabaseAsync(name);
            }
            folder.Delete(true);
        }
    }
}
