using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class SceneAdmissionService(LogicThread logic, EntityManager entities, PlayerSouls souls)
{
    private sealed class Admission(SceneSinglePoint point, AdmitPlayer request)
    {
        internal SceneSinglePoint Point { get; } = point;
        internal AdmitPlayer Request { get; } = request;
        internal string BaseId => Request.BaseId;
        internal bool Closing { get; set; }
        internal readonly List<CancellationToken> Callers = [];
        internal readonly CancellationTokenSource Stop = new();
        internal Task<PlayerSoul> Work { get; set; } = null!;
    }

    private readonly Dictionary<string, Admission> pending = new(StringComparer.Ordinal);

    public void Bind(EntityMethods methods)
    {
        methods.BindRequest<SceneSinglePoint, AdmitPlayer, SceneAdmission>(AdmitAsync);
        methods.BindRequest<SceneSinglePoint, TransferPlayer, SceneAdmission>(TransferAsync);
        methods.BindRequest<SceneSinglePoint, ReleaseScenePlayer, SceneAdmission>((_, request, stop) => ReleaseAsync(request, stop));
        methods.BindRequest<PlayerSoul, GetSoulLocation, SoulLocation>((soul, _, stop) =>
        {
            stop.ThrowIfCancellationRequested();
            var scene = soul.Scene;
            if (scene?.Entry is not { } entry || scene.FindMember(soul.Id) != soul)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Soul has no active scene."));
            }

            return Task.FromResult(new SoulLocation
            {
                SceneId = scene.Id,
                EntryId = entry.Id,
                Version = soul.Visit.Version,
                X = soul.Visit.X,
                Y = soul.Visit.Y
            });
        });
    }

    private async Task<SceneAdmission> TransferAsync(SceneSinglePoint point, TransferPlayer request, CancellationToken stop)
    {
        var kind = request.Destination switch
        {
            TransferPlayer.Types.Destination.World => SceneKind.World,
            TransferPlayer.Types.Destination.Dungeon => SceneKind.Dungeon,
            _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "A destination kind is required."))
        };

        if (point.Scene.Id != request.SceneId || point.Scene.Kind != kind)
        {
            throw Conflict("The destination entry does not match the requested scene.");
        }

        if (entities.Find(request.SoulId) is not PlayerSoul soul || soul.BaseId != request.BaseId)
        {
            throw Conflict("No matching active PlayerSoul on the destination host.");
        }

        soul.ApplyCombatStats(request.Combat);
        var visit = await soul.TransferAsync(point, request.Version, request.RequestId, stop,
            request.YardOwner, request.YardReceiptOnly, request.PartyCode);
        var yardOwner = request.YardOwner.Length > 0 ? request.YardOwner : soul.BaseId;
        return new SceneAdmission
        {
            DirectorySceneId = point.Scene.Id,
            YardOwner = point.Yard == null ? string.Empty : yardOwner,
            DirectoryEntryId = point.Id,
            BaseId = soul.BaseId,
            SoulId = soul.Id,
            SceneId = visit.SceneId,
            EntryId = visit.EntryId,
            Version = visit.Version
        };
    }

    private async Task<SceneAdmission> AdmitAsync(SceneSinglePoint point, AdmitPlayer request, CancellationToken stop)
    {
        logic.VerifyAccess();
        stop.ThrowIfCancellationRequested();
        if (!IdText.IsValid(request.BaseId) || !IdText.IsValid(request.SoulId) || !IdText.IsValid(request.SceneId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Valid Player, soul and scene IDs are required."));
        }

        RequireWorldEntry(point, request.SceneId);
        if (point.Scene.FindMember(request.SoulId) is PlayerSoul member)
        {
            if (member.Controller != request.Controller ||
                member.BaseId != request.BaseId ||
                member.Scene != point.Scene ||
                entities.Find(member.Id) != member)
            {
                throw Conflict("The scene member does not match the active PlayerSoul.");
            }

            member.ApplyCombatStats(request.Combat);
            return Result(point, member);
        }

        if (!pending.TryGetValue(request.SoulId, out var admission))
        {
            admission = new Admission(point, request);
            admission.Callers.Add(stop);
            pending.Add(request.SoulId, admission);
            admission.Work = BindAndEnterAsync(admission, request.SoulId);
        }
        else
        {
            if (admission.Closing)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Previous admission is rolling back."));
            }

            if (admission.Point != point || !admission.Request.Equals(request))
            {
                throw Conflict("The soul has another admission in progress.");
            }

            admission.Callers.Add(stop);
        }

        try
        {
            var soul = await admission.Work.WaitAsync(stop);
            RequireWorldEntry(point, request.SceneId);
            if (point.Scene.FindMember(soul.Id) != soul || entities.Find(soul.Id) != soul)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "The admitted member is no longer active."));
            }

            return Result(point, soul);
        }
        finally
        {
            admission.Callers.Remove(stop);
            if (admission.Callers.Count == 0)
            {
                admission.Closing = true;
                try
                {
                    // 最后一个等待方负责取消并等候回滚；其他等待方取消只结束自己的调用。
                    if (!admission.Work.IsCompleted)
                    {
                        await admission.Stop.CancelAsync();
                    }

                    await admission.Work;
                }
                finally
                {
                    if (pending.GetValueOrDefault(request.SoulId) == admission)
                    {
                        pending.Remove(request.SoulId);
                    }

                    admission.Stop.Dispose();
                }
            }
        }
    }

    private async Task<PlayerSoul> BindAndEnterAsync(Admission admission, string soulId)
    {
        var point = admission.Point;
        var existing = entities.Find(soulId);
        var soul = await souls.BindAsync(admission.BaseId, soulId, admission.Stop.Token, admission.Request.Controller);
        try
        {
            if (!admission.Callers.Any(token => !token.IsCancellationRequested))
            {
                throw new OperationCanceledException("All admission callers cancelled.");
            }

            RequireWorldEntry(point, point.Scene.Id);
            if (entities.Find(soulId) != soul || soul.BaseId != admission.BaseId || soul.Id != soulId)
            {
                throw Conflict("Binding did not return the active PlayerSoul.");
            }

            if (soul.Scene is not null && soul.Scene != point.Scene)
            {
                throw Conflict("The soul already belongs to another scene.");
            }

            soul.ApplyCombatStats(admission.Request.Combat);
            soul.EnterScene(point.Scene, admission.Request.Controller, admission.Request.DisplayName);
            return soul;
        }
        catch
        {
            if (existing is null && soul.Scene is null && entities.Find(soulId) == soul)
            {
                await entities.DestroyAsync(soulId);
            }

            throw;
        }
    }

    // Base 代际已失效时，Gate 仍可经已有 Scene 链路收回自己的旧 Soul。
    internal void BindGate(ServerNode node)
    {
        node.Methods.Bind<ReleaseGatePlayer, Google.Protobuf.WellKnownTypes.Empty>((peer, request, stop) =>
        {
            var key = request.Control;
            PlayerControlIdentity.Validate(peer, key);
            return PeerRpcMethods.InvokeOnLogicAsync(logic, async () =>
            {
                var scoped = new ReleaseScenePlayer
                {
                    BaseId = key.PlayerId, SoulId = key.SoulId, Controller = PlayerControlIdentity.ControllerId(peer, key)
                };
                await ConfirmReleaseAsync(scoped, release => ReleaseAsync(release, stop));
                return new Google.Protobuf.WellKnownTypes.Empty();
            }, stop);
        });
    }

    internal static async Task ConfirmReleaseAsync(ReleaseScenePlayer release, Func<ReleaseScenePlayer, Task<SceneAdmission>> send)
    {
        var found = await send(release);
        if (found.Version.Length == 0)
        {
            return;
        }

        release.Version = found.Version;
        var result = await send(release);
        if (result.Version.Length != 0)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Visit changed during release."));
        }
    }

    private async Task<SceneAdmission> ReleaseAsync(ReleaseScenePlayer request, CancellationToken stop)
    {
        if (request.Controller.Length == 0 || !IdText.IsValid(request.BaseId) || !IdText.IsValid(request.SoulId))
        {
            throw Conflict("A scoped Player identity is required.");
        }

        if (pending.TryGetValue(request.SoulId, out var admission) && admission.Request.Controller == request.Controller)
        {
            // 等本次准入落定，防止已受理的异步绑定在关闭回执之后发布 Soul。
            await admission.Work.WaitAsync(stop);
        }

        if (entities.Find(request.SoulId) is not PlayerSoul soul ||
            soul.Controller != request.Controller ||
            soul.BaseId != request.BaseId)
        {
            return new SceneAdmission();
        }

        if (soul.Scene?.Entry is not SceneSinglePoint entry)
        {
            throw Conflict("The controlled Soul has no active entry.");
        }

        if (request.Version != soul.Visit.Version)
        {
            return Result(entry, soul);
        }

        stop.ThrowIfCancellationRequested();
        entry.RetainChallenge(soul);
        await entities.DestroyAsync(soul.Id);
        return new SceneAdmission();
    }

    private void RequireWorldEntry(SceneSinglePoint point, string sceneId)
    {
        var scene = point.Scene;
        if (scene.Kind != SceneKind.World || scene.Id != sceneId)
        {
            throw Conflict("Admission requires the requested World scene.");
        }

        if (scene.Entry != point || entities.Find(point.Id) != point)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The World entry is closed."));
        }
    }

    private static SceneAdmission Result(SceneSinglePoint point, PlayerSoul soul) => new()
    {
        BaseId = soul.BaseId,
        SoulId = soul.Id,
        SceneId = point.Scene.Id,
        EntryId = point.Id,
        Version = soul.Visit.Version
    };

    private static RpcException Conflict(string detail) => new(new Status(StatusCode.FailedPrecondition, detail));
}
