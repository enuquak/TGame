using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

namespace TGame.Server;

internal static class RegistrationServices
{
    internal static void Add(IServiceCollection services)
    {
        services.AddSingleton<LoginAccounts>();
        services.AddSingleton<MongoAccountStore>();
        services.AddSingleton<IGuildCommands>(provider => provider.GetRequiredService<MongoAccountStore>());
        services.AddSingleton<IAccountStore>(provider => provider.GetRequiredService<MongoAccountStore>());
        services.AddSingleton<AccountDirectory>();
        services.AddSingleton<MarketService>();
    }

    internal static void Bind(IServiceProvider services, ServerNode node)
    {
        if (node.Type == ProcessType.LoginSvr)
        {
            services.GetRequiredService<LoginAccounts>().Bind();
        }

        if (node.Type == ProcessType.BaseSvr)
        {
            var players = services.GetRequiredService<PlayerService>();
            var clock = services.GetRequiredService<TimeProvider>();
            var config = services.GetRequiredService<ServerConfiguration>();
            players.BindRegistration(node);
            if (config.FarmYard != null)
            {
                players.BindYardHelp(node, services.GetRequiredService<EntityMethods>(), config, clock);
            }
            players.BindMarketAssets(node, config, clock);
        }

        if (node.Type == ProcessType.DBMgrSvr)
        {
            BindDirectory(node, services.GetRequiredService<AccountDirectory>());
            services.GetRequiredService<MarketService>().Bind();
            BindStorage(node, services.GetRequiredService<MongoAccountStore>());
            var guilds = services.GetRequiredService<IGuildCommands>();
            node.Methods.Bind<StoredGuildRequest, GuildResult>((peer, request, stop) =>
            {
                LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
                return guilds.GuildAsync(request, stop);
            });
        }
    }

    internal static void BindStorage(ServerNode node, MongoAccountStore storage)
    {
        node.Methods.Bind<FindFriendYard, CharacterLocation>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
            return storage.FindFriendYardAsync(request.Visitor, request.Owner, stop);
        });
        node.Methods.Bind<FriendYardCommand, FarmResult>(async (peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
            var owner = await storage.FindFriendYardAsync(request.Visitor, request.Owner, stop);
            return await node.CallPeerAsync<FarmResult>(owner.BaseName, new ApplyYardHelp { Visit = request }, stop);
        });
        node.Methods.Bind<StoredActivity, ActivityPage>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
            return storage.RanksAsync(request, stop);
        });
        node.Methods.Bind<StoreChat, ChatPage>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
            return storage.ChatAsync(request, stop);
        });
        node.Methods.Bind<StoredFriends, FriendResult>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
            return storage.FriendsAsync(request, stop);
        });
        node.Methods.Bind<StoredMailboxRequest, MailboxResult>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
            return storage.MailAsync(request, stop);
        });
    }

    internal static void BindDirectory(ServerNode node, AccountDirectory directory)
    {
        node.Methods.Bind<RegisterAccount, AccountSummary>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.LoginSvr);
            return directory.RegisterAsync(request, stop);
        });
        node.Methods.Bind<AuthenticateAccount, AccountSummary>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.LoginSvr);
            return directory.AuthenticateAsync(request, stop);
        });
        node.Methods.Bind<ReserveCharacter, CharacterLocation>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.LoginSvr);
            return directory.ReserveAsync(request, stop);
        });
        node.Methods.Bind<ConfirmCharacter, CharacterLocation>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.LoginSvr);
            return directory.ConfirmAsync(request, stop);
        });
        node.Methods.Bind<FindOwnedCharacter, CharacterLocation>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.LoginSvr);
            return directory.FindOwnedAsync(request, stop);
        });
    }
}
