using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class PlayerSoul : SceneMember, IPlayerPair, ISceneVisible
{
    public PlayerSoul(string id, string baseId, LogicThread logic, IdGenerator ids) : base(id)
    {
        if (!IdText.IsValid(baseId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A valid Player ID is required."));
        }

        if (id == baseId)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Player and soul IDs must differ."));
        }

        BaseId = baseId;
        Name = id;
        Visit = new SceneVisit(logic, ids);
        Visit.Changed += RefreshVisibility;
    }

    private string? returnWorldId;
    private int combatLevel;
    internal int BaseAttack { get; private set; }

    internal void ApplyCombatStats(PlayerCombatStats stats)
    {
        if (stats is not { Level: > 0, BaseAttack: > 0 })
        {
            throw new InvalidDataException("Missing or invalid Base player combat stats.");
        }

        // 延迟到达的旧进场请求或结算回执不能覆盖已升级的数值。
        if (stats.Level >= combatLevel)
        {
            combatLevel = stats.Level;
            BaseAttack = stats.BaseAttack;
        }
    }

    public string Kind => "Player";
    internal string Controller { get; private set; } = "";
    public string Name { get; private set; }
    protected override bool IsVisibleInScene => Scene is { } scene && scene.Id == Visit.SceneId;
    public int X => Visit.X;
    public int Y => Visit.Y;

    public string BaseId { get; }
    public string SoulId => Id;
    public SceneVisit Visit { get; }

    internal void EnterScene(SceneInstance scene, string controller = "", string displayName = "")
    {
        if (Scene == scene)
        {
            return;
        }

        var point = scene.Entry ?? throw new RpcException(new Status(StatusCode.Unavailable, "Scene entry is closed."));
        Controller = controller;
        Name = displayName.Length == 0 ? Id : displayName;
        MoveTo(scene);
        try
        {
            Visit.Start(scene.Id, point.Id);
        }
        catch
        {
            MoveTo(null);
            throw;
        }
    }

    internal Task<SceneVisitResult> TransferAsync(SceneSinglePoint destination, string version, string requestId,
        CancellationToken stop)
    {
        var target = destination.Scene;
        return Visit.TransitionAsync(version, requestId, destination.Id, _ =>
        {
            var source = Scene;
            if (source?.Entry is null || source.Kind == target.Kind || source.FindMember(Id) != this)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Invalid source scene membership."));
            }

            if (target.Kind == SceneKind.World && target.Id != returnWorldId)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The original World instance is required."));
            }

            if (target.Entry != destination)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "The destination entry is closed."));
            }

            return Task.FromResult((target.Id, destination.Id));
        }, () =>
        {
            var previous = Scene!;
            MoveTo(target);
            returnWorldId = target.Kind == SceneKind.Dungeon ? previous.Id : null;
        }, stop);
    }

    public bool TryLeaveScene(string sceneId, string version)
    {
        if (Scene?.Id != sceneId || !Visit.End(sceneId, version))
        {
            return false;
        }

        MoveTo(null);
        return true;
    }

    protected override Task OnDestroyAsync(CancellationToken stop)
    {
        Visit.Close();
        return Task.CompletedTask;
    }
}
