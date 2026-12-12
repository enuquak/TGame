using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed class MinePassage(string id, SceneSpawn spawn) : SpawnedResident(id, spawn), ISceneVisible
{
    private bool Open => (Scene?.Entry as SceneSinglePoint)?.Properties.MineOpen == true;
    public string Kind => Spawn.Kind switch
    {
        SpawnKind.MineLadder => "mine-ladder",
        SpawnKind.Rockfall when Open => "mine-descent",
        _ => "rockfall"
    };
    public override string Name => Spawn.Kind == SpawnKind.Rockfall && Open ? "已开通的下层石阶" : Spawn.Name;
}

public sealed partial class SceneVisit
{
    private readonly Dictionary<string, InteractionResult> minePassages = new(StringComparer.Ordinal);
    internal SceneFloor Floor { get; private set; } = SceneFloor.Upper;

    internal InteractionResult? ReplayPassage(InteractWithTarget request)
    {
        if (!minePassages.TryGetValue(request.RequestId, out var receipt))
        {
            return null;
        }
        if (receipt.TargetId != request.TargetId || request.Fishing != FishingAction.None)
        {
            throw AccountDirectory.Error(StatusCode.AlreadyExists, "请求号已用于其他矿道操作。");
        }
        return receipt;
    }

    internal void CrossPassage(InteractionResult result, SceneFloor floor, GridCell landing)
    {
        // 与移动共用权威位置，逻辑线程在同一回合更换楼层、落点和双方视野。
        Floor = floor;
        position = (landing.X, landing.Y);
        result.MineFloor = (int)floor;
        minePassages.Add(result.RequestId, result);
        Changed?.Invoke();
    }
}

public sealed partial class SceneInteractions
{
    private async Task<InteractionResult> UseMinePassageAsync(PeerIdentity peer, InteractWithTarget request,
        PlayerSoul actor, SceneSinglePoint point, MinePassage door, InteractionResult result, CancellationToken stop)
    {
        var mine = point.Mine ?? throw AccountDirectory.Error(StatusCode.FailedPrecondition, "此副本没有下层矿道。");
        void RequireMineAccess()
        {
            point.SettleDueStrike(point.GameClock);
            if (!point.IsCombatMember(actor) ||
                point.IsDown(actor) ||
                actor.Floor != door.Floor)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "当前无法通过这处矿道。");
            }

            // 查询背包期间，其他交互可能已经占用了该请求号。
            if (point.FindHarvest(actor.BaseId, request.RequestId) != null ||
                point.Properties.TalkTargets.ContainsKey(SceneSinglePoint.HarvestKey(actor.BaseId, request.RequestId)))
            {
                throw AccountDirectory.Error(StatusCode.AlreadyExists, "请求号已用于其他交互。");
            }
        }

        RequireMineAccess();
        if (door.Floor == SceneFloor.Lower)
        {
            actor.Visit.CrossPassage(result, SceneFloor.Upper, mine.Rockfall);
            return result;
        }
        if (!point.Properties.MineOpen)
        {
            var inventory = await routes.CallAsync<InventorySnapshot>(actor.BaseId, new GetInventory { OwnerBaseId = actor.BaseId }, stop);
            if (RequireVisit(peer, request.Control, request.SceneId, request.Version).Point != point)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "矿道入口已更换。");
            }
            if (actor.Visit.ReplayPassage(request) is { } replay)
            {
                return replay;
            }
            RequireMineAccess();
            RequireReach(actor, new GridCell(door.X, door.Y), point.Scene.Space.InteractionRadius);
            if (point.Properties.MineOpen)
            {
                throw AccountDirectory.Error(StatusCode.Aborted, "另一次开路已完成，请重新确认位置。");
            }
            if (inventory.BaseId != actor.BaseId)
            {
                throw AccountDirectory.Error(StatusCode.DataLoss, "工具回执归属不符。");
            }
            if (!inventory.CopperPickaxe)
            {
                throw AccountDirectory.Error(StatusCode.FailedPrecondition, "先在菜圃用铜锭打造铜镐。");
            }
            point.Properties.MineOpen = true;
        }
        actor.Visit.CrossPassage(result, SceneFloor.Lower, mine.Ladder);
        return result;
    }
}
