using TGame.Server.Engine;
using TGame.Server.Logic;

internal static class HarvestChecks
{
    internal static async Task RunAsync(SceneSinglePoint point, EntityManager entities, LogicThread logic, IdGenerator ids)
    {
        var scene = point.Scene;
        var first = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids));
        var other = await entities.CreateAsync(id => new PlayerSoul(id, ids.GenId(), logic, ids));
        first.EnterScene(scene);
        other.EnterScene(scene);
        foreach (var target in scene.VisibleTo(first.Id).OfType<SceneResource>())
        {
            var round = target.Stock.Round;
            var request = target.Id;
            var calls = new[] { first, other }.Select(actor => logic.InvokeAsync(() =>
                Task.FromResult(point.ReserveHarvest(actor, target, request, round)))).ToArray();
            var results = await Task.WhenAll(calls);
            var winner = results.Single(result => result.Accepted);
            var loser = results.Single(result => !result.Accepted);
            var owner = winner.BaseId == first.BaseId ? first : other;
            var rival = loser.BaseId == first.BaseId ? first : other;
            if (winner.SettlementId.Length == 0 ||
                winner.Delivered ||
                winner.ItemId != target.Spawn.ItemId ||
                winner.Quantity != 1 ||
                target.Stock.Remaining != 0)
            {
                throw new Exception("最后一份资源未产生唯一待入包结算。");
            }

            var saved = point.Properties.CaptureFull();
            point.Properties.RestoreFull(saved);
            if (point.ReserveHarvest(owner, target, request) != winner ||
                point.ReserveHarvest(rival, target, request) != loser ||
                point.FindHarvest(owner.BaseId, request) != winner)
            {
                throw new Exception("迁移或请求重试改变了原结果。");
            }

            var confirmed = point.ConfirmHarvest(owner.BaseId, request, winner.SettlementId, 7);
            if (!confirmed.Delivered || point.ReserveHarvest(owner, target, request) != confirmed ||
                point.ConfirmHarvest(owner.BaseId, request, winner.SettlementId, 7) != confirmed)
            {
                throw new Exception("入包回执没有随原号幂等保存。");
            }
        }
        await entities.DestroyAsync(first.Id);
        await entities.DestroyAsync(other.Id);
    }
}
