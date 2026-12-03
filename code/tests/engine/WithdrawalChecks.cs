using TGame;
using TGame.Server.Engine;

internal static class WithdrawalChecks
{
    private sealed class Probe(string id) : EntityBase(id);

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var peer = new PeerIdentity(ServerProcess.FormatName(nameof(ProcessType.RouterSvr), 1), 7);
        var connected = new RouterMember(peer, true);
        var routers = new MemoryEntityRouters(connected);
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        var manager = new EntityManager(logic, services.Ids, routers);
        var entity = await manager.CreateAsync(id => new Probe(id), stop);
        routers.SetMembers(connected with { Connected = false });

        var destroying = manager.DestroyAsync(entity.Id, stop);
        try
        {
            var visible = await logic.InvokeAsync(() => Task.FromResult(manager.Find(entity.Id)), stop);
            if (visible is not null || destroying.IsCompleted)
            {
                throw new Exception("Destruction must close the local entity while waiting for the disconnected router.");
            }
        }
        finally
        {
            routers.SetMembers(connected);
        }

        await destroying.WaitAsync(stop);
        if (routers.Contains(peer, entity.Id))
        {
            throw new Exception("Destruction completed before the reconnected router withdrew ownership.");
        }
    }
}
