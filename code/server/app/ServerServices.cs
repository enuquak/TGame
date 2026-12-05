using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame;

namespace TGame.Server;

internal static class ServerServices
{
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
        services.AddSingleton<ISceneDirectory>(provider => provider.GetRequiredService<ZooKeeperProxy>());
        services.AddSingleton<IdGenerator>();
        services.AddSingleton(provider => provider.GetRequiredService<ZooKeeperProxy>().Process);
        services.AddSingleton<ServerNode>();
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
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<SceneViewService>();
        services.AddSingleton(_ => BusinessPropertySchema.Create());
        services.AddSingleton(_ =>
        {
            var methods = new EntityMethods();
            BaseEntityProtocol.Bind(methods);
            SceneProtocol.Bind(methods);
            PlayerPairProtocol.Bind(methods);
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
