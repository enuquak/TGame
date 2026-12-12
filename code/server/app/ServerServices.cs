using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Gate;
using TGame;

namespace TGame.Server;

internal static class ServerServices
{
    internal static void BindProcess(IServiceProvider services, ServerNode node, ServerConfiguration configuration)
    {
        if (configuration.EntityStorage is not null)
        {
            RegistrationServices.Bind(services, node);
        }

        if (node.Type is ProcessType.SceneSvr or ProcessType.RouterSvr)
        {
            services.GetRequiredService<WorldBlockTransport>().Bind();
            services.GetRequiredService<WorldCoordinatorRpc>().Bind();
        }
        services.GetRequiredService<EntityRouting>().Bind();
        services.GetRequiredService<ProcessBroadcast>().Bind();
        if (configuration.Dock is { } dock)
        {
            if (node.Type == ProcessType.RouterSvr)
            {
                services.GetRequiredService<DockPayments>().BindRouter();
            }
            if (node.Type == ProcessType.BaseSvr && configuration.EntityStorage != null)
            {
                services.GetRequiredService<PlayerService>().BindDockPayments(node, dock);
            }
        }
        var entityMethods = services.GetRequiredService<EntityMethods>();
        if (node.Type == ProcessType.BaseSvr)
        {
            services.GetRequiredService<PlayerSceneEntry>().Bind(entityMethods);
            if (configuration.EntityStorage != null)
            {
                services.GetRequiredService<PlayerService>().BindGate(node,
                    services.GetRequiredService<EntityDispatcher>(), services.GetRequiredService<IEntityCalls>(),
                    configuration, services.GetRequiredService<ISceneDirectory>(), entityMethods);
            }
        }
        if (node.Type == ProcessType.SceneSvr)
        {
            var admission = services.GetRequiredService<SceneAdmissionService>();
            admission.Bind(entityMethods);
            admission.BindGate(node);
            services.GetRequiredService<SceneViewService>().Bind(node.Methods);
            services.GetRequiredService<SceneInteractions>().Bind(node.Methods);
        }

        if (node.Type == ProcessType.BaseSvr && configuration.EntityStorage is not null)
        {
            services.GetRequiredService<BaseEntityService>().Bind(node);
            if (configuration.FarmYard != null)
            {
                var storage = configuration.EntityStorage;
                entityMethods.BindRequest<Player, ChangeLand, LandView>((player, request, stop) =>
                {
                    if (request.Actor != player.Id)
                    {
                        throw AccountDirectory.Error(Grpc.Core.StatusCode.PermissionDenied, "操作人不匹配。");
                    }
                    return node.CallPeerAsync<LandView>(storage.Select(request.Owner), request, stop);
                });
            }
            if (configuration.Farm?.Fair != null)
            {
                var clock = services.GetRequiredService<TimeProvider>();
                var storage = configuration.EntityStorage;
                entityMethods.BindRequest<Player, PlayerFairCommand, FairResult>((player, request, stop) =>
                    player.UseFairAsync(request, configuration, clock,
                        cmd => node.CallPeerAsync<FairBoard>(storage.Select(player.Id), cmd, stop), stop));
            }
        }

        if (node.Type == ProcessType.DBMgrSvr && configuration.EntityStorage is not null)
        {
            services.GetRequiredService<EntityArchiveEndpoint>().Bind();
            if (configuration.FarmYard != null)
            {
                var store = services.GetRequiredService<MongoEntityArchiveStore>();
                var clock = services.GetRequiredService<TimeProvider>();
                var accounts = services.GetRequiredService<MongoAccountStore>();
                node.Methods.Bind<ChangeLand, LandView>(async (peer, request, stop) =>
                {
                    LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
                    // 操作时复核好友关系。即使已解除好友，院主仍可收回其共耕名额。
                    if (request.Actor != request.Owner)
                    {
                        await accounts.FindFriendYardAsync(request.Actor, request.Owner, stop);
                    }
                    else if (request.Command?.Action == LandAction.AddMember)
                    {
                        await accounts.FindFriendYardAsync(request.Command.Member, request.Owner, stop);
                    }
                    return await store.LandAsync(request, configuration, clock, stop);
                });
            }
            if (configuration.Farm?.Fair != null)
            {
                var store = services.GetRequiredService<MongoEntityArchiveStore>();
                var clock = services.GetRequiredService<TimeProvider>();
                node.Methods.Bind<FairBoardCommand, FairBoard>((peer, command, stop) =>
                {
                    LoginAccounts.RequirePeer(peer, ProcessType.BaseSvr);
                    return store.FairBoardAsync(command, configuration, clock, stop);
                });
            }
        }

        if (node.Type == ProcessType.RouterSvr)
        {
            services.GetRequiredService<RouterOwnership>().Bind(node.Methods);
        }
    }

    internal static void AddProcessServices(IServiceCollection services, ServerConfiguration configuration, GameLog log)
    {
        services.AddSingleton(configuration);
        services.AddSingleton(configuration.Group);
        services.AddSingleton(configuration.SceneSpace);
        services.AddSingleton(configuration.ZooKeeperOptions);
        services.AddSingleton(configuration.Identifiers);

        // 日志先于配置和容器创建，仍由 App 在所有资源退出后释放。
        services.AddSingleton(log);
        services.AddSingleton<ZooKeeperProxy>();
        services.AddSingleton<IServerTimeSource>(provider => provider.GetRequiredService<ZooKeeperProxy>());
        services.AddSingleton<ISceneDirectory>(provider => provider.GetRequiredService<ZooKeeperProxy>());
        services.AddSingleton<IWorldCheckpointStore>(provider => provider.GetRequiredService<ZooKeeperProxy>());
        services.AddSingleton<IdGenerator>();
        services.AddSingleton(provider => provider.GetRequiredService<ZooKeeperProxy>().Process);
        services.AddSingleton<ServerNode>();
        services.AddSingleton<ServerGatePlayerBackend>();
        services.AddSingleton<IGatePlayerBackend>(provider => provider.GetRequiredService<ServerGatePlayerBackend>());
        services.AddMetrics();
        services.AddSingleton<GateWebSockets>();
        services.AddSingleton<IEntityRouters>(provider => provider.GetRequiredService<ServerNode>());
        services.AddSingleton<RouterOwnership>();
        services.AddSingleton<LogicThread>();
        services.AddSingleton<EntityManager>();
        services.AddSingleton<SceneInstances>();
        services.AddSingleton<SceneSinglePoints>();
        services.AddSingleton<ConfiguredScenes>();
        services.AddSingleton<PlayerSouls>();
        services.AddSingleton<PlayerSceneEntry>();
        services.AddSingleton<SceneAdmissionService>();
        services.AddSingleton<ServerClock>();
        services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<ServerClock>());
        services.AddSingleton<SceneViewService>();
        services.AddSingleton<SceneInteractions>();
        services.AddSingleton<DockPayments>();
        services.AddSingleton<WorldBlockWorkers>();
        services.AddSingleton<WorldBlockTransport>();
        services.AddSingleton<WorldCoordinatorRpc>();
        services.AddSingleton<WorldCoordinatorWorker>();
        services.AddSingleton(_ => BusinessPropertySchema.Create());
        services.AddSingleton(provider =>
        {
            var methods = new EntityMethods();
            BaseEntityProtocol.Bind(methods);
            SceneProtocol.Bind(methods);
            PlayerPairProtocol.Bind(methods);
            var clock = provider.GetRequiredService<TimeProvider>();
            InventoryProtocol.Bind(methods, configuration, clock);
            QuestProtocol.Bind(methods, configuration);
            GuideGiftProtocol.Bind(methods, configuration, clock);
            FarmProtocol.Bind(methods, configuration, clock);
            return methods;
        });
        services.AddSingleton<EntityDispatcher>();
        services.AddSingleton<EntityRouting>();
        services.AddSingleton<IEntityCalls>(provider => provider.GetRequiredService<EntityRouting>());
        services.AddSingleton(provider =>
        {
            var process = provider.GetRequiredService<ServerProcess>();
            Func<string, ProcessSinglePointBase>? factory = process.Type switch
            {
                ProcessType.BaseSvr => id => new BaseSvrSinglePoint(id, log),
                ProcessType.DBMgrSvr => id => new DBMgrSvrSinglePoint(id, log),
                _ => null
            };
            return new ProcessSinglePoints(provider.GetRequiredService<LogicThread>(),
                provider.GetRequiredService<EntityManager>(), provider.GetRequiredService<IEntityRouters>(), factory);
        });
        services.AddSingleton<ProcessBroadcast>();
        if (configuration.EntityStorage is { } storage)
        {
            RegistrationServices.Add(services);
            services.AddSingleton(storage);
            services.AddSingleton<EntityStorageQueue>();
            services.AddSingleton<EntityArchiveClient>();
            services.AddSingleton<IEntityArchiveStore>(provider => provider.GetRequiredService<EntityArchiveClient>());
            services.AddSingleton<EntityPersistence>();
            services.AddSingleton<BaseEntityService>();
            services.AddSingleton<PlayerService>();
            if (configuration.EntitySave is { } schedule)
            {
                services.AddSingleton(schedule);
                services.AddSingleton<EntitySaveScheduler>();
            }
            services.AddSingleton<MongoEntityArchiveStore>();
            services.AddSingleton(provider => new EntityArchiveEndpoint(provider.GetRequiredService<ServerNode>(),
                storage, provider.GetRequiredService<EntityStorageQueue>(), provider.GetRequiredService<MongoEntityArchiveStore>()));
        }
    }
}
