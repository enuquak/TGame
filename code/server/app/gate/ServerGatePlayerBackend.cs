using System.Collections.Concurrent;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Gate;

public sealed partial class ServerGatePlayerBackend(ServerNode node, ServerConfiguration configuration, ISceneDirectory directory,
    ZooKeeperProxy registry)
    : IGatePlayerBackend
{
    // 两条 WebSocket 的操作由 GateMainSession 串行化。关闭失败的状态交给后台重试。
    private sealed class Session(GateLogin login)
    {
        internal GateLogin Login => login;
        internal string Key => login.SessionId.ToString("N");
        internal AccountSession? Account;
        internal string? AccountId;
        internal CharacterLocation? Selected;
        internal GatePlayer? Player;
        internal bool LoginOpened;
        internal PeerIdentity? SceneHost;
        internal volatile bool RetryClose;
        internal (string Version, long Revision)? ViewCursor;
    }

    private readonly ConcurrentDictionary<Guid, Session> sessions = new();

    public async Task<GateLogin> OpenLoginAsync(Guid sessionId, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var session = sessions.GetOrAdd(sessionId, id =>
        {
            var host = node.ConnectedPeers(ProcessType.LoginSvr).MinBy(p => p.Name, StringComparer.Ordinal)
                ?? throw Unavailable("No connected LoginSvr.");
            return new Session(new GateLogin(id, host));
        });

        // 即使开户回执丢失，主连接 finally 仍能按同一 Gate 会话关闭原 Login 实体。
        session.LoginOpened = true;
        var request = new OpenLoginConnection { GateSessionId = session.Key };
        Task<LoginConnectionOpened> OpenAsync() => CallAsync<LoginConnectionOpened>(session.Login.LoginHost, request, stop);
        LoginConnectionOpened opened;
        try
        {
            opened = await OpenAsync();
        }
        catch (RpcException ex) when (!stop.IsCancellationRequested && ex.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
        {
            opened = await OpenAsync();
        }

        if (!IdText.IsValid(opened.AccountEntityId))
        {
            throw new InvalidDataException("Login returned an invalid Account entity ID.");
        }

        return session.Login;
    }

    public async Task<string> RegisterAsync(GateLogin login, string name, string password, string requestId, CancellationToken stop)
    {
        var session = Get(login.SessionId);
        var reply = await CallAsync<AccountSummary>(session.Login.LoginHost, new RegisterAccount
        {
            Credentials = new AccountCredentials { LoginName = name, Password = password }, RequestId = requestId, GateSessionId = session.Key
        }, stop);
        return reply.AccountId;
    }

    public async Task<GateAccount> LoginAsync(GateLogin login, string name, string password, CancellationToken stop)
    {
        var session = Get(login.SessionId);
        var result = await CallAsync<AuthenticatedAccount>(session.Login.LoginHost, new AuthenticateAccount
        {
            Credentials = new AccountCredentials { LoginName = name, Password = password }, GateSessionId = session.Key
        }, stop);
        session.Account = result.Session;
        session.AccountId = result.Account.AccountId;
        var roles = result.Account.Characters.Select(role => new GateRole(role.PlayerId, role.Name)).ToArray();
        return new GateAccount(result.Account.AccountId, roles);
    }

    public async Task<GateRole> CreateRoleAsync(GateLogin login, string accountId, string name, string requestId, CancellationToken stop)
    {
        var session = Get(login.SessionId);
        var location = await CallAsync<CharacterLocation>(session.Login.LoginHost, new CreateCharacter
        {
            Session = Verified(session, accountId), Name = name, RequestId = requestId
        }, stop);
        return new GateRole(location.PlayerId, location.Name);
    }

    public async Task<GatePlayer> HandoffAfterUnloadStartedAsync(GateLogin login, string accountId, string roleId, CancellationToken stop)
    {
        var session = Get(login.SessionId);
        session.Selected ??= await CallAsync<CharacterLocation>(session.Login.LoginHost, new SelectCharacter
        {
            Session = Verified(session, accountId), PlayerId = roleId
        }, stop);
        var selected = session.Selected;
        if (selected.PlayerId != roleId || session.AccountId != accountId)
        {
            throw GateWire.WrongState();
        }

        session.Player ??= new GatePlayer(roleId, selected.PlayerId, selected.SoulId, Connected(ProcessType.BaseSvr, selected.BaseName));
        var player = session.Player;
        await CallAsync<Empty>(player.BaseHost, new ClaimGatePlayer
        {
            Control = Control(session, player), DisplayName = selected.Name
        }, stop);

        // 保留选角回执与 Base 代际；重复 Close 即使上次已卸载也可确认。
        await CloseLoginAsync(session, stop);
        return player;
    }

    public Task<GateDestination> EnterWorldAsync(Guid sessionId, GatePlayer player, CancellationToken stop)
    {
        var session = Get(sessionId);
        return EnterAsync(session, player, new PlayerSceneRequest { EnterMainWorld = new EnterMainWorld() },
            configuration.MainScene, stop);
    }

    public Task<GateDestination> ChangeSceneAsync(GateSceneCall current, SceneKind target, string requestId, CancellationToken stop, string partyCode = "")
    {
        var request = new PlayerSceneRequest();
        SceneDefinition? destination;
        if (target == SceneKind.Dungeon)
        {
            destination = configuration.DefaultDungeon;
            request.EnterDungeon = new EnterDungeon
            {
                Version = current.Destination.Version, RequestId = requestId, PartyCode = partyCode
            };
        }
        else
        {
            destination = configuration.MainScene;
            request.ExitDungeon = new ExitDungeon { Version = current.Destination.Version, RequestId = requestId };
        }

        return EnterAsync(Get(current.SessionId), current.Player, request, destination, stop);
    }

    private async Task<GateDestination> EnterAsync(Session session, GatePlayer player, PlayerSceneRequest request,
        SceneDefinition? definition, CancellationToken stop)
    {
        if (session.Player != player || session.LoginOpened)
        {
            throw GateWire.WrongState();
        }

        if (definition == null)
        {
            throw Unavailable("No configured destination.");
        }

        var host = Connected(ProcessType.SceneSvr, definition.Host);
        request.BaseId = player.BaseId;
        request.SessionId = session.Key;
        session.SceneHost = host;
        var admission = await CallAsync<SceneAdmission>(player.BaseHost, request, stop);
        SceneLocation? location;
        try
        {
            location = await directory.ResolveAsync(definition, stop);
        }
        catch (org.apache.zookeeper.KeeperException)
        {
            throw Unavailable("Scene directory unavailable.");
        }
        if (location == null ||
            admission.BaseId != player.BaseId ||
            admission.SoulId != player.SoulId ||
            !SceneAdmissionLocation.Matches(admission, location, definition) ||
            Connected(ProcessType.SceneSvr, definition.Host) != host)
        {
            throw Unavailable("Admission no longer matches the published scene.");
        }

        var yardOwner = request.EnterDungeon?.YardOwner ?? "";
        if (definition.Yard != null && admission.YardOwner != (yardOwner.Length > 0 ? yardOwner : player.BaseId))
        {
            throw Unavailable("小院主人与准入回执不符。");
        }
        return new GateDestination(admission.SceneId, admission.Version, definition.Kind, definition.Name, host)
        {
            YardOwner = definition.Yard == null ? null : admission.YardOwner,
            YardPlots = definition.Yard?.Plots,
            YardExtent = definition.Yard is { } yard ? new GridCell(yard.HalfWidth, yard.HalfHeight) : null,
            BlockedCells = definition.BlockedCells,
            FarmPoint = definition.Kind == SceneKind.World && configuration.Farm?.Scene == definition.Name ? configuration.Farm.Point : null,
            TravelPoint = definition.TravelPoint,
            InteractionRadius = configuration.SceneSpace.InteractionRadius
        };
    }

    public async Task<GateSnapshot> SnapshotAsync(GateSceneCall current, CancellationToken stop)
    {
        var request = new GetSceneView
        {
            AfterFrame = current.AfterFrame,
            SoulId = current.Player.SoulId, SceneId = current.Destination.SceneId, Version = current.Destination.Version
        };
        if (Get(current.SessionId).ViewCursor is { } cursor && cursor.Version == request.Version)
        {
            request.AfterRevision = cursor.Revision;
        }

        var reply = await CallAsync<SceneView>(current.Destination.SceneHost, request, stop);
        return Snapshot(current, reply);
    }

    public async Task<GateSnapshot> MoveAsync(GateSceneCall current, GateMove move, CancellationToken stop)
    {
        if (!(move.Dx is -1 or 1 && move.Dy == 0) && !(move.Dy is -1 or 1 && move.Dx == 0))
        {
            throw GateWire.Invalid();
        }

        var request = new MoveScenePlayer
        {
            AfterFrame = current.AfterFrame,
            SoulId = current.Player.SoulId, SceneId = current.Destination.SceneId, Version = current.Destination.Version,
            Dx = (int)move.Dx, Dy = (int)move.Dy, Sequence = move.Sequence
        };
        if (Get(current.SessionId).ViewCursor is { } cursor && cursor.Version == request.Version)
        {
            request.AfterRevision = cursor.Revision;
        }

        var reply = await CallAsync<SceneView>(current.Destination.SceneHost, request, stop);
        return Snapshot(current, reply);
    }

    private GateSnapshot Snapshot(GateSceneCall current, SceneView view)
    {
        var actors = view.Entities.Select(actor => new GateSceneEntity(actor.Id, actor.Kind.ToLowerInvariant(), actor.Name, actor.X, actor.Y)
        {
            SpawnKey = actor.SpawnKey,
            DeepFishing = actor.DeepFishing,
            WaveTarget = actor.WaveTarget,
            Hp = actor.HasHp ? actor.Hp : null,
            MaxHp = actor.HasMaxHp ? actor.MaxHp : null,
            Properties = actor.Properties.ToDictionary(pair => pair.Key, pair => JsonSerializer.Deserialize<JsonElement>(pair.Value.Span))
        }).ToArray();
        Get(current.SessionId).ViewCursor = (view.Version, view.Revision);
        return new GateSnapshot(view.SceneId, view.Version, current.Destination.Kind, current.Destination.Name,
            view.SelfId, actors)
        {
            Frame = view.Frame, BaseFrame = view.BaseFrame, Removed = view.Removed,
            BlockId = view.BlockId, BlockEpoch = view.BlockEpoch, BlockHost = view.BlockHost,
            LastSequence = view.LastSequence,
            Fishing = view.Fishing,
            MineFloor = view.HasMineFloor ? view.MineFloor : null,
            Raining = view.HasRaining ? view.Raining : null,
            DockBoard = view.DockBoard,
            Combat = GateCombat.From(view.Combat),
            Encounter = view.Encounter is { } info ? new GateEncounter(info.Wave, info.TotalWaves, info.Completed, info.ChallengeId) : null,
            Deaths = view.Changes.Where(edge => edge.Dead).Select(edge => edge.ActorId).ToArray()
        };
    }

    public async Task CloseSessionAsync(Guid sessionId, CancellationToken stop)
    {
        if (!sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }

        try
        {
            await CloseResourcesAsync(session, stop);
        }
        catch (Exception error) when (error is RpcException or IOException or TimeoutException or org.apache.zookeeper.KeeperException)
        {
            session.RetryClose = true;
        }
    }

    internal async Task RetryClosuresAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stop))
        {
            foreach (var session in sessions.Values)
            {
                if (session.RetryClose)
                {
                    await CloseSessionAsync(session.Login.SessionId, stop);
                }
            }
        }
    }

    private async Task CloseResourcesAsync(Session session, CancellationToken stop)
    {
        // 两侧独立回收。一端临时下线不应阻止另一端释放实体。
        try
        {
            await CloseLoginAsync(session, stop);
        }
        finally
        {
            if (session.Player is { } player)
            {
                var release = new ReleaseGatePlayer
                {
                    Control = Control(session, player), MayHaveEntered = session.SceneHost != null
                };
                if (await HasOriginalAsync(ProcessType.BaseSvr, player.BaseHost, stop))
                {
                    await CallAsync<Empty>(player.BaseHost, release, stop);
                }
                else if (session.SceneHost is { } scene && await HasOriginalAsync(ProcessType.SceneSvr, scene, stop))
                {
                    await CallAsync<Empty>(scene, release, stop);
                }

                session.Player = null;
            }
        }

        sessions.TryRemove(session.Login.SessionId, out _);
    }

    private async Task CloseLoginAsync(Session session, CancellationToken stop)
    {
        if (!session.LoginOpened)
        {
            return;
        }

        var original = session.Login.LoginHost;
        if (await HasOriginalAsync(ProcessType.LoginSvr, original, stop))
        {
            await CallAsync<Empty>(original, new AccountSession { GateSessionId = session.Key }, stop);
        }

        // 已确认 Login 换代时，原代的内存 Account 已随进程退出。
        session.LoginOpened = false;
        session.Account = null;
    }

    private Session Get(Guid id) => sessions.TryGetValue(id, out var session) ? session : throw GateWire.WrongState();

    private static AccountSession Verified(Session session, string accountId) =>
        session.Account != null && session.AccountId == accountId ? session.Account : throw GateWire.WrongState();

    private static PlayerControl Control(Session session, GatePlayer player) =>
        new() { SessionId = session.Key, PlayerId = player.BaseId, SoulId = player.SoulId };

    private PeerIdentity Connected(ProcessType type, string name) =>
        node.ConnectedPeers(type).FirstOrDefault(peer => peer.Name == name) ?? throw Unavailable("Expected peer unavailable.");

    private async Task<bool> HasOriginalAsync(ProcessType type, PeerIdentity original, CancellationToken stop)
    {
        var current = node.ConnectedPeers(type).FirstOrDefault(peer => peer.Name == original.Name);
        if (current != null)
        {
            return current == original;
        }

        if (await registry.GetProcessGenerationAsync(original.Name, stop) == original.Generation)
        {
            throw Unavailable("Waiting for the original peer to reconnect.");
        }

        return false;
    }

    private static RpcException Unavailable(string detail) => new(new Status(StatusCode.Unavailable, detail));

    private async Task<T> CallAsync<T>(PeerIdentity peer, IMessage request, CancellationToken stop)
        where T : IMessage<T>, new()
    {
        try
        {
            return await node.CallMemberAsync<T>(peer, request, stop);
        }
        catch (Exception error) when (error is IOException or TimeoutException)
        {
            throw Unavailable("Peer reply unavailable.");
        }
    }
}
