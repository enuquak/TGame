using TGame.Business;
using TGame.Client;

internal static class ClientSessionChecks
{
    internal static Task RunAsync(TestServices services, CancellationToken stop) =>
        DistributedGateChecks.RunAsync(services, stop, scenario: address => CheckAsync(address, stop));

    private static async Task CheckAsync(Uri address, CancellationToken stop)
    {
        async Task EnterAsync(GameSession session, string name)
        {
            await session.LoginAsync(name, Guid.NewGuid().ToString("N"), register: true);
            var role = await session.CreateAsync(name);
            await session.SelectAsync(role);
        }

        using var host = new GameSession(address.AbsoluteUri, stop);
        using var other = new GameSession(address.AbsoluteUri, stop);
        await EnterAsync(host, "RiverHost");
        await EnterAsync(other, "RiverGuest");
        var first = host.View;
        await host.StepAsync(0, 0);
        if (host.View.Frame <= first.Frame || !host.View.Entities.Any(e => e.Id == other.View.Self.Id))
        {
            throw new Exception("增量帧没有同步附近角色。");
        }

        var guide = host.View.Entities.First(actor => actor.Kind == ActorKind.Npc);
        await host.InteractAsync(guide);
        await host.InventoryAsync();

        var farm = host.Entry.FarmPoint!;
        var config = TestNodes.LoadConfiguration();
        var world = config.Scenes[host.Entry.Name];
        if (!world.BlockedCells.SetEquals(host.Entry.BlockedCells.Select(cell => new TGame.GridCell(cell.X, cell.Y))))
        {
            throw new Exception("场景障碍没有随入场回执同步。");
        }
        var interval = config.SceneSpace.MoveIntervalMilliseconds;
        for (int i = 0; i < Math.Abs(farm.X) + Math.Abs(farm.Y); i++)
        {
            await Task.Delay(interval + 15, stop);
            var dx = Math.Sign(farm.X - host.View.Self.X);
            var dy = dx == 0 ? Math.Sign(farm.Y - host.View.Self.Y) : 0;
            await host.StepAsync(dx, dy);
        }

        await host.FarmAsync();
        await host.FarmAsync(FarmOperation.Claim);
        var seed = ((FarmView)host.Farm!).Crops.First(c => c.Seeds > 0);
        await host.FarmAsync(FarmOperation.Plant, 1, seed.Id);
        await host.TravelAsync(yard: true);
        await host.FarmAsync();
        await host.LandAsync();
        await host.LandAsync(LandAction.Till, 1, 0);
        var crop = host.Yard!.Crops.First(c => c.Seeds > 0);
        await host.LandAsync(LandAction.Plant, 1, 0, crop.Crop);
        var layout = config.FarmYard!.Yard!;
        if (host.Entry.YardExtent != new Admission.MapPoint(layout.HalfWidth, layout.HalfHeight) ||
            host.Farm!.Plots[0].Crop != seed.Id ||
            host.Yard!.Tiles.Single().Crop != crop.Crop ||
            host.View.Entities.Any(e => e.Id == other.View.Self.Id))
        {
            throw new Exception("小院的个人田、公仓地块或可见角色与入场不符。");
        }

        await host.TravelAsync();
        await host.StepAsync(0, 0);
        if (!host.InWorld || host.Yard != null || host.Farm != null || host.View.Version == first.Version)
        {
            throw new Exception("离院后仍保留旧场景。");
        }

        await host.TravelAsync();
        var invitation = host.View.Combat!.PartyCode!;
        await other.TravelAsync(partyCode: invitation);
        await host.StepAsync(0, 0);
        if (host.View.Combat!.PartySize != 2 || host.View.SceneId != other.View.SceneId)
        {
            throw new Exception("组队邀请未进入同一副本。");
        }
    }
}
