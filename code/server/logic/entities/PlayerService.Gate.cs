using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class PlayerService
{
    private sealed record Owner(PeerIdentity Gate, PlayerControl Control, string DisplayName)
    {
        public string Controller => FormattableString.Invariant($"{Gate.Name}/{Gate.Generation}/{Control.SessionId}");
        public bool EnteredOrPending;
        public bool Closing;
        public string Version = "";
    }

    // 档案探测、认领、准入及最终回收对同一 Player 串行。锁数量与历史角色数无关。
    private const int LockCount = 64;
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, LockCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly Dictionary<string, Owner> owners = new(StringComparer.Ordinal);

    private async Task<T> WithPlayerAsync<T>(string id, Func<Task<T>> operation, CancellationToken stop)
    {
        if (!IdText.IsValid(id))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid Player identity.");
        }

        var gate = gates[(uint)StringComparer.Ordinal.GetHashCode(id) % LockCount];
        await gate.WaitAsync(stop);
        try
        {
            return await logic.InvokeAsync(operation, stop);
        }
        finally
        {
            gate.Release();
        }
    }

    internal void BindGate(ServerNode node, EntityDispatcher local, IEntityCalls routes,
        ServerConfiguration configuration, ISceneDirectory directory)
    {
        node.Methods.Bind<ClaimGatePlayer, Empty>((peer, request, stop) =>
        {
            Validate(peer, request.Control);
            return WithPlayerAsync(request.Control.PlayerId, async () =>
            {
                var key = request.Control;
                if (owners.TryGetValue(key.PlayerId, out var owner))
                {
                    if (owner.Gate != peer || !owner.Control.Equals(key) || owner.Closing)
                    {
                        throw AccountDirectory.Error(StatusCode.AlreadyExists, "Player is controlled by another session.");
                    }

                    return new Empty();
                }

                var player = await OpenAssignedAsync(key.PlayerId, false, stop);
                if (player.SoulId != key.SoulId)
                {
                    await entities.DestroyAsync(player.Id);
                    throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Player and Soul do not match.");
                }

                owners.Add(key.PlayerId, new Owner(peer, key, request.DisplayName));
                return new Empty();
            }, stop);
        }, queueOnReceive: true);

        node.Methods.Bind<PlayerSceneRequest, SceneAdmission>((peer, request, stop) =>
        {
            LoginAccounts.RequirePeer(peer, ProcessType.GateSvr);
            return WithPlayerAsync(request.BaseId, async () =>
            {
                if (!owners.TryGetValue(request.BaseId, out var owner) ||
                    owner.Closing ||
                    owner.Gate != peer ||
                    owner.Control.SessionId != request.SessionId)
                {
                    throw AccountDirectory.Error(StatusCode.PermissionDenied, "Not the controlling Gate session.");
                }

                IMessage operation = request.OperationCase switch
                {
                    PlayerSceneRequest.OperationOneofCase.EnterMainWorld => new EnterMainWorld
                    {
                        Controller = owner.Controller, DisplayName = owner.DisplayName
                    },
                    PlayerSceneRequest.OperationOneofCase.EnterDungeon => request.EnterDungeon,
                    PlayerSceneRequest.OperationOneofCase.ExitDungeon => request.ExitDungeon,
                    _ => throw AccountDirectory.Error(StatusCode.InvalidArgument, "Scene operation required.")
                };

                owner.EnteredOrPending = true;
                var admission = await local.CallAsync<SceneAdmission>(request.BaseId, operation, stop);
                owner.Version = admission.Version;
                return admission;
            }, stop);
        }, queueOnReceive: true);

        node.Methods.Bind<ReleaseGatePlayer, Empty>((peer, request, stop) =>
        {
            Validate(peer, request.Control);
            return ReleaseAsync(peer, request, routes, configuration, directory, stop);
        }, queueOnReceive: true);
    }

    private static void Validate(PeerIdentity peer, PlayerControl? key)
    {
        LoginAccounts.RequirePeer(peer, ProcessType.GateSvr);
        if (key == null ||
            !Guid.TryParseExact(key.SessionId, "N", out _) ||
            !IdText.IsValid(key.PlayerId) ||
            !IdText.IsValid(key.SoulId))
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Invalid scoped control identity.");
        }
    }

    private Task<Empty> ReleaseAsync(PeerIdentity peer, ReleaseGatePlayer request, IEntityCalls routes,
        ServerConfiguration configuration, ISceneDirectory directory, CancellationToken stop)
    {
        var key = request.Control;
        return WithPlayerAsync(key.PlayerId, async () =>
        {
            var owner = owners.GetValueOrDefault(key.PlayerId);
            var current = owner != null && owner.Gate == peer && owner.Control.Equals(key);
            if (current)
            {
                owner!.Closing = true;
            }

            // Base 重启或入场响应丢失时，仍按旧会话身份到 Scene 核实并回收。
            if (request.MayHaveEntered || (current && owner!.EnteredOrPending))
            {
                var world = configuration.MainScene ?? throw AccountDirectory.Error(StatusCode.Unavailable, "No world configured.");
                var entry = await directory.ResolveAsync(world, stop) ??
                    throw AccountDirectory.Error(StatusCode.Unavailable, "World entry unavailable.");
                var scope = current ? owner! : new Owner(peer, key, "");
                var release = new ReleaseScenePlayer
                {
                    Controller = scope.Controller, BaseId = key.PlayerId, SoulId = key.SoulId, Version = scope.Version
                };
                var found = await routes.CallAsync<SceneAdmission>(entry.EntryId, release, stop);
                if (found.Version.Length > 0)
                {
                    release.Version = found.Version;
                    var result = await routes.CallAsync<SceneAdmission>(entry.EntryId, release, stop);
                    if (result.Version.Length > 0)
                    {
                        throw AccountDirectory.Error(StatusCode.Unavailable, "Visit changed during release.");
                    }
                }
            }

            if (current)
            {
                await entities.DestroyAsync(key.PlayerId, stop);
                owners.Remove(key.PlayerId);
            }

            return new Empty();
        }, stop);
    }

    internal async Task ReapDisconnectedAsync(ServerNode node, IEntityCalls routes, ServerConfiguration configuration,
        ISceneDirectory directory, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stop))
        {
            var connected = node.ConnectedPeers(ProcessType.GateSvr).ToHashSet();
            var abandoned = await logic.InvokeAsync(() => Task.FromResult(owners.Values.Where(owner =>
                owner.Closing || !connected.Contains(owner.Gate)).ToArray()), stop);
            foreach (var owner in abandoned)
            {
                try
                {
                    await ReleaseAsync(owner.Gate, new ReleaseGatePlayer { Control = owner.Control }, routes, configuration, directory, stop);
                }
                catch (RpcException)
                {
                    // 标记仍保留，下轮重试直到最终存档与 Soul 离场均已确认。
                }
            }
        }
    }
}
