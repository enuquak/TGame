using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Grpc.Core;

namespace TGame.Server.Gate;

internal sealed partial class GateMainSession
{
    internal sealed record Attach(string Ticket);
    private sealed record AdmissionReceipt(string Ticket, string BaseId, string SoulId, string SceneId, string Version,
        SceneKind Kind, string Name, GridCell? TravelPoint, int InteractionRadius,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        GridCell? FarmPoint,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? YardOwner,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<GridCell>? YardPlots,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GridCell? YardExtent,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlySet<GridCell>? BlockedCells);

    private sealed record Snapshot(long AfterFrame = 0);
    private sealed record StoryCommand(string Version, string StoryId, int Cursor, bool Skip);
    private sealed record RetryWave(string Version, string RequestId, string RetryToken);
    private sealed record Move(double Dx, double Dy, long Sequence, string Version, long AfterFrame = 0);
    private sealed record Change(string Version, string RequestId, string PartyCode = "");
    private sealed record YardChange(string Version, string RequestId, string Owner = "");
    private sealed record Transition(Change Request, SceneKind Target, bool Yard, string Owner);

    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxMoveInterval = TimeSpan.FromMilliseconds(250);
    private readonly CancellationTokenSource closing = new();
    private readonly SemaphoreSlim mutex = new(1, 1);
    private GateSceneCall? scene;
    private CancellationTokenSource? attached;
    private Transition? pendingChange;
    private Transition? lastChange;
    private string? ticket;
    private long issuedAt;
    private long lastSequence;
    private long lastMoveAt;

    private async Task<object> ChangeAsync(GateWire.Request request, SceneKind target, CancellationToken stop, bool yard = false)
    {
        var owner = string.Empty;
        Change change;
        if (yard)
        {
            var input = request.Read<YardChange>();
            owner = input.Owner;
            if (owner == null || (owner.Length != 0 && !IdText.IsValid(owner)))
            {
                throw GateWire.Invalid();
            }
            change = new Change(input.Version, input.RequestId);
        }
        else
        {
            change = request.Read<Change>();
            if (change.PartyCode.Length > 0 && target != SceneKind.Dungeon)
            {
                throw GateWire.Invalid();
            }
        }
        GateWire.Required(change.RequestId);
        var transition = new Transition(change, target, yard, owner);
        if (pendingChange == null && transition == lastChange)
        {
            return Receipt();
        }

        if (scene == null ||
            change.Version != scene.Destination.Version ||
            target == scene.Destination.Kind ||
            (pendingChange != null && pendingChange != transition))
        {
            throw GateWire.WrongState();
        }

        pendingChange = transition;
        RevokeSceneAccess();
        GateDestination next;
        try
        {
            if (yard)
            {
                var yards = backend as IGateFarmYard ?? throw GateWire.WrongState();
                next = await yards.EnterYardAsync(scene, owner, change.RequestId, stop);
            }
            else
            {
                next = await backend.ChangeSceneAsync(scene, target, change.RequestId, stop, change.PartyCode);
            }
        }
        catch (RpcException error) when (error.StatusCode is StatusCode.InvalidArgument or StatusCode.PermissionDenied or StatusCode.FailedPrecondition)
        {
            // 明确拒绝且未提交时，主连接可重新取得原场景票据。
            pendingChange = null;
            throw;
        }

        if (next.Version == change.Version || next.Kind != target)
        {
            throw new InvalidOperationException("切场回执的版本或类型不一致。");
        }

        SetScene(next);
        lastChange = transition;
        pendingChange = null;
        return Receipt();
    }

    private void SetScene(GateDestination destination)
    {
        if (string.IsNullOrEmpty(destination.Version) || destination.Version.Any(c => !char.IsAsciiDigit(c)))
        {
            throw new InvalidOperationException("场景版本必须是十进制字符串。");
        }

        scene = new GateSceneCall(login.SessionId, player!, destination);
        lastMoveAt = clock.GetTimestamp();
        lastSequence = 0;
        attacks.Clear();
    }

    private object Receipt()
    {
        if (ticket == null || clock.GetElapsedTime(issuedAt) >= TicketLifetime)
        {
            RemoveTicket();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (!tickets.TryAdd(token, this))
            {
                throw new InvalidOperationException("场景票据冲突。");
            }

            ticket = token;
            issuedAt = clock.GetTimestamp();
        }

        var destination = scene!.Destination;
        return new AdmissionReceipt(ticket, scene.Player.BaseId, scene.Player.SoulId, destination.SceneId, destination.Version,
            destination.Kind, destination.Name, destination.TravelPoint, destination.InteractionRadius, destination.FarmPoint,
            destination.YardOwner, destination.YardPlots, destination.YardExtent, destination.BlockedCells);
    }

    internal async Task<GateSnapshot> AttachAsync(string presented, CancellationTokenSource connection)
    {
        await mutex.WaitAsync(connection.Token);
        try
        {
            if (closing.IsCancellationRequested ||
                presented != ticket ||
                clock.GetElapsedTime(issuedAt) >= TicketLifetime ||
                scene == null)
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid ticket"));
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(connection.Token, closing.Token);
            var snapshot = await backend.SnapshotAsync(scene, stop.Token);
            VerifySnapshot(snapshot);
            if (attached != connection)
            {
                attached?.Cancel();
                attached = connection;
            }

            return snapshot;
        }
        finally
        {
            mutex.Release();
        }
    }

    internal async Task<object> SceneRequestAsync(GateWire.Request request, CancellationTokenSource connection)
    {
        await mutex.WaitAsync(connection.Token);
        try
        {
            if (scene == null || attached != connection || closing.IsCancellationRequested)
            {
                throw GateWire.WrongState();
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(connection.Token, closing.Token);
            GateSnapshot snapshot;
            switch (request.Op)
            {
                case GateOperation.Snapshot:
                    var read = request.Read<Snapshot>();
                    snapshot = await backend.SnapshotAsync(scene with { AfterFrame = read.AfterFrame }, stop.Token);
                    break;
                case GateOperation.HarvestFair:
                    return await HarvestFairAsync(request, scene, stop.Token);
                case GateOperation.Guide:
                    return await GuideAsync(request, scene, stop.Token);
                case GateOperation.Farm:
                    return await FarmAsync(request, scene, stop.Token);
                case GateOperation.Land:
                    return await LandAsync(request, scene, stop.Token);
                case GateOperation.Dock:
                    return await DockAsync(request, scene, stop.Token);
                case GateOperation.WorldBlocks:
                    request.Read<Snapshot>();
                    if (scene.Destination.Kind != SceneKind.World)
                    {
                        throw GateWire.WrongState();
                    }
                    return await Actions.ReadWorldBlocksAsync(scene, stop.Token);
                case GateOperation.Story:
                    request.Read<Snapshot>();
                    return await Actions.ReadStoryAsync(scene, null, stop.Token);
                case GateOperation.StoryChoice:
                    var choice = request.Read<StoryCommand>();
                    if (choice.Version != scene.Destination.Version)
                    {
                        throw GateWire.WrongState();
                    }

                    return await Actions.ReadStoryAsync(scene, new TGame.Business.StoryChoice
                    {
                        StoryId = GateWire.Required(choice.StoryId), Cursor = choice.Cursor, Skip = choice.Skip
                    }, stop.Token);
                case GateOperation.Attack:
                    return await AttackAsync(ReadTarget(request, scene), scene, stop.Token);
                case GateOperation.Interact:
                    var target = ReadTarget(request, scene);
                    return await Actions.InteractAsync(scene, target.TargetId, target.RequestId, stop.Token, target.Fishing);
                case GateOperation.RetryWave:
                    var retry = request.Read<RetryWave>();
                    if (retry.Version != scene.Destination.Version)
                    {
                        throw GateWire.WrongState();
                    }
                    snapshot = await Actions.RetryWaveAsync(scene, GateWire.Required(retry.RequestId),
                        GateWire.Required(retry.RetryToken), stop.Token);
                    break;
                case GateOperation.Move:
                    var move = request.Read<Move>();
                    if (move.Version != scene.Destination.Version || move.Sequence <= lastSequence)
                    {
                        throw GateWire.WrongState();
                    }

                    const double unitTolerance = 0.000001;
                    var squaredLength = move.Dx * move.Dx + move.Dy * move.Dy;
                    if (!double.IsFinite(squaredLength) || Math.Abs(squaredLength - 1) > unitTolerance)
                    {
                        throw GateWire.Invalid();
                    }

                    var now = clock.GetTimestamp();
                    var elapsed = clock.GetElapsedTime(lastMoveAt, now);
                    if (elapsed > MaxMoveInterval)
                    {
                        elapsed = MaxMoveInterval;
                    }

                    // 即使 RPC 回执丢失也已消费本次序号与时间预算；重连不重置。
                    lastSequence = move.Sequence;
                    lastMoveAt = now;
                    var command = new GateMove(move.Dx, move.Dy, move.Sequence, elapsed);
                    snapshot = await backend.MoveAsync(scene with { AfterFrame = move.AfterFrame }, command, stop.Token);
                    break;
                default:
                    throw GateWire.WrongState();
            }

            VerifySnapshot(snapshot);
            return snapshot;
        }
        finally
        {
            mutex.Release();
        }
    }

    private void VerifySnapshot(GateSnapshot snapshot)
    {
        if (snapshot.SceneId != scene!.Destination.SceneId ||
            snapshot.Version != scene.Destination.Version ||
            snapshot.Kind != scene.Destination.Kind ||
            snapshot.SelfId != scene.Player.SoulId)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Stale snapshot"));
        }
    }

    internal async Task DetachAsync(CancellationTokenSource connection)
    {
        await mutex.WaitAsync();
        try
        {
            if (attached == connection)
            {
                attached = null;
            }
        }
        finally
        {
            mutex.Release();
        }
    }

    internal async Task CloseAsync()
    {
        closing.Cancel();
        await mutex.WaitAsync();
        try
        {
            RevokeSceneAccess();
        }
        finally
        {
            mutex.Release();
            closing.Dispose();
        }
    }

    private void RevokeSceneAccess()
    {
        RemoveTicket();
        attached?.Cancel();
        attached = null;
    }

    private void RemoveTicket()
    {
        if (ticket != null)
        {
            tickets.TryRemove(ticket, out _);
            ticket = null;
        }
    }
}
