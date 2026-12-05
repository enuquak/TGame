using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using TGame;
using TGame.Business;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Transport;
using YamlDotNet.Serialization;

internal static class AccountStorageStartupChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var process = new ServerProcess(ProcessType.DBMgrSvr, 1);
        var login = new ServerProcess(ProcessType.LoginSvr, 1);
        var key = "TGAME_TEST_" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(AppContext.BaseDirectory, key + ".yaml");
        var doc = ConfigurationFixture.CreateDocument();
        var storage = new Dictionary<string, object> { ["members"] = new[] { process.Name }, ["queueCapacity"] = 1 };
        doc["entityStorage"] = storage;
        // 专属空变量和无效端口，不使用机器上的业务配置或凭据。
        doc["mongo"] = new Dictionary<string, object>
        {
            ["endpoint"] = "127.0.0.1:invalid-port", ["databaseName"] = "test", ["authenticationDatabase"] = "test",
            ["userName"] = "test", ["serverSelectionTimeoutSeconds"] = 1,
            ["passwordVariables"] = new Dictionary<string, string> { ["dbmgr"] = key }
        };
        try
        {
            ServerConfiguration Load()
            {
                File.WriteAllText(path, new SerializerBuilder().Build().Serialize(doc));
                return ServerConfiguration.Load(path);
            }

            var defaults = Load().EntityStorage!;
            if (defaults.AccountCollectionName != "login_accounts" ||
                defaults.CharacterCollectionName != "login_characters" ||
                defaults.GuildCollectionName != "guilds")
            {
                throw new Exception("旧配置应继续使用原有账号、角色和公会集合。");
            }

            storage["accountCollectionName"] = "custom_accounts";
            storage["characterCollectionName"] = "system.invalid";
            try
            {
                Load();
                throw new Exception("应拒绝 Mongo 系统集合名。");
            }
            catch (InvalidDataException)
            {
            }

            storage["characterCollectionName"] = "custom_characters";
            foreach (var invalid in new[] { "   ", "custom_characters", "custom_characters_mail", "custom_characters_chat" })
            {
                storage["guildCollectionName"] = invalid;
                try
                {
                    Load();
                    throw new Exception("应拒绝空白或冲突的公会集合名。");
                }
                catch (InvalidDataException)
                {
                }
            }

            storage["guildCollectionName"] = "custom_guilds";
            var config = Load();
            if (config.EntityStorage!.AccountCollectionName != "custom_accounts" ||
                config.EntityStorage.CharacterCollectionName != "custom_characters" ||
                config.EntityStorage.GuildCollectionName != "custom_guilds")
            {
                throw new Exception("未载入 YAML 指定的账号、角色和公会集合。");
            }
            var registrations = new ServiceCollection();
            ServerServices.AddProcessServices(registrations, config, services.Log);
            registrations.AddSingleton(process);
            registrations.AddSingleton(services.Ids);
            await using var provider = registrations.BuildServiceProvider();
            var db = provider.GetRequiredService<ServerNode>();
            RegistrationServices.Bind(provider, db);
            if (!db.Ready)
            {
                throw new Exception("无连接门槛的 DBMgr 应能在尚无 Mongo 凭据时完成业务绑定。");
            }

            var request = new RpcRequest
            {
                RequestId = "first-access",
                Payload = Any.Pack(new AuthenticateAccount
                {
                    Credentials = new AccountCredentials { LoginName = "test", Password = "test" }
                })
            };
            var peer = new PeerIdentity(login.Name, 1);
            var first = await db.Methods.DispatchAsync(peer, request, stop);
            if (first.Error?.StatusCode != (int)StatusCode.Unavailable || first.Error.Detail != "DBMgr MongoDB credential is missing.")
            {
                throw new Exception("首次访问应报告可重试的缺少凭据错误。");
            }

            // 同一容器换为测试值后应继续到驱动配置校验，而不是缓存第一次失败。
            Environment.SetEnvironmentVariable(key, "synthetic-test-value");
            var store = provider.GetRequiredService<IAccountStore>();
            try
            {
                await store.ListOwnedAsync("1", stop);
                throw new Exception("无效端口不应打开角色目录。");
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable &&
                ex.Status.Detail == "DBMgr MongoDB configuration is invalid.")
            {
            }

            await provider.DisposeAsync();
            try
            {
                await store.FindAsync("TEST", stop);
                throw new Exception("释放后不可重新创建存储连接。");
            }
            catch (ObjectDisposedException)
            {
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
            File.Delete(path);
        }
    }
}
