using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerSoul : SceneMember, IPlayerPair, ISceneVisible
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
        Visit.Changed += CheckFishingLocation;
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
    public override SceneFloor Floor => Visit.Floor;

    public string BaseId { get; }
    internal string BaseHost { get; set; } = "";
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
        CancellationToken stop, string guestYardOwner = "", bool yardReceiptOnly = false, string partyCode = "")
    {
        SceneSinglePoint? admitted = null;
        var leavingYard = Scene?.Entry is SceneSinglePoint { Yard: not null };
        var arrival = leavingYard ? destination.FarmDoor.GetValueOrDefault() : default;
        bool guest = guestYardOwner.Length > 0;
        if (guest && (destination.Yard == null || !IdText.IsValid(guestYardOwner) || guestYardOwner == BaseId))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "拜访目标必须是好友的小院。");
        }
        bool joining = partyCode.Length > 0;
        if (joining && (guest || destination.Yard != null || destination.Challenges == null))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "邀请码只适用于私有挑战。");
        }
        var owner = guest ? guestYardOwner : BaseId;
        var targetKey = guest ? destination.Id + "/" + owner : destination.Id;
        if (joining)
        {
            targetKey += "/party/" + partyCode;
        }
        return Visit.TransitionAsync(version, requestId, targetKey, async token =>
        {
            if (yardReceiptOnly)
            {
                throw AccountDirectory.Error(StatusCode.PermissionDenied, "只有已确认的好友才能拜访小院。");
            }
            var source = Scene;
            if (source?.Entry is null || source.Kind == destination.Scene.Kind || source.FindMember(Id) != this)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Invalid source scene membership."));
            }

            if (destination.Properties.HasChallengeId)
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Private challenges require directory admission."));
            }
            if (!guest && destination.Yard != null &&
                (source.Entry is not SceneSinglePoint { FarmDoor: { } door } || !this.InReach(door, source.Space.InteractionRadius)))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "请走近河湾菜圃再进院。"));
            }
            if (joining)
            {
                admitted = destination.Challenges!.Join(partyCode);
            }
            else
            {
                admitted = destination.Challenges is { } pool ? await pool.ResolveAsync(owner, token) : destination;
            }
            var target = admitted.Scene;
            if (!joining && admitted != destination && admitted.Properties.ChallengeOwner != owner)
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Challenge owner mismatch."));
            }

            if (target.Kind == SceneKind.World && target.Id != returnWorldId)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The original World instance is required."));
            }

            if (Floor == SceneFloor.Lower)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "请从木梯回一层后再离开暗泉。"));
            }

            if (target.Entry != admitted || destination.Scene.Entry != destination)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "The destination entry is closed."));
            }

            return (target.Id, admitted.Id);
        }, () =>
        {
            var previous = Scene!;
            var target = admitted!.Scene;
            if (target.Entry != admitted || admitted.ChallengeExpired())
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Challenge closed before transfer."));
            }

            if (joining)
            {
                admitted.RequirePartySpace();
            }
            MoveTo(target);
            if (admitted.Properties.HasChallengeId)
            {
                admitted.Properties.ReconnectUntilUnixMs = 0;
            }
            if (previous.Entry is SceneSinglePoint prior && prior.Properties.HasChallengeId)
            {
                if (prior.Yard != null)
                {
                    prior.RetainChallenge();
                }
                else if (!previous.SnapshotMembers().OfType<PlayerSoul>().Any())
                {
                    prior.Properties.ChallengeOwner = string.Empty;
                }
            }
            returnWorldId = target.Kind == SceneKind.Dungeon ? previous.Id : null;
        }, stop, arrival);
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
