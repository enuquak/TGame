using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed class SceneAdmissionService(LogicThread logic, EntityManager entities, PlayerSouls souls)
{
    private sealed class Admission(SceneSinglePoint point, string baseId)
    {
        internal SceneSinglePoint Point { get; } = point;
        internal string BaseId { get; } = baseId;
        internal bool Closing { get; set; }
        internal readonly List<CancellationToken> Callers = [];
        internal readonly CancellationTokenSource Stop = new();
        internal Task<PlayerSoul> Work { get; set; } = null!;
    }

    private readonly Dictionary<string, Admission> pending = new(StringComparer.Ordinal);

    public void Bind(EntityMethods methods)
    {
        methods.BindRequest<SceneSinglePoint, AdmitPlayer, SceneAdmission>(AdmitAsync);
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
            if (member.BaseId != request.BaseId ||
                member.Scene != point.Scene ||
                entities.Find(member.Id) != member)
            {
                throw Conflict("The scene member does not match the active PlayerSoul.");
            }

            return Result(point, member);
        }

        if (!pending.TryGetValue(request.SoulId, out var admission))
        {
            admission = new Admission(point, request.BaseId);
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

            if (admission.Point != point || admission.BaseId != request.BaseId)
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
        var soul = await souls.BindAsync(admission.BaseId, soulId, admission.Stop.Token);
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

            soul.EnterScene(point.Scene);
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
