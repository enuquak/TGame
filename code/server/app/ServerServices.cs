using TGame.Server.Engine;
using TGame.Server.Logic;

namespace TGame.Server;

internal static class ServerServices
{
    internal static void AddProcessServices(IServiceCollection services, ServerConfiguration configuration, GameLog log)
    {
        services.AddSingleton(configuration);
        services.AddSingleton(configuration.Group);
        services.AddSingleton(configuration.ZooKeeperOptions);
        services.AddSingleton(configuration.Identifiers);

        // 日志先于配置和容器创建，仍由 App 在所有资源退出后释放。
        services.AddSingleton(log);
        services.AddSingleton<ZooKeeperProxy>();
        services.AddSingleton<IdGenerator>();
        services.AddSingleton(provider => provider.GetRequiredService<ZooKeeperProxy>().Process);
        services.AddSingleton<ServerNode>();
        services.AddSingleton<IEntityRouters>(provider => provider.GetRequiredService<ServerNode>());
        services.AddSingleton<RouterOwnership>();
        services.AddSingleton<LogicThread>();
        services.AddSingleton<EntityManager>();
        services.AddSingleton(_ =>
        {
            var methods = new EntityMethods();
            BaseEntityProtocol.Bind(methods);
            return methods;
        });
        services.AddSingleton<EntityDispatcher>();
        services.AddSingleton<EntityRouting>();
        services.AddSingleton<IEntityCalls>(provider => provider.GetRequiredService<EntityRouting>());
    }
}
