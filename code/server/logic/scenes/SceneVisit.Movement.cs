using Grpc.Core;

namespace TGame.Server.Logic;

public sealed partial class SceneVisit
{
    private long? lastStep;
    internal long LastSequence { get; private set; }

    private void ResetInputs()
    {
        visible.Clear();
        frame = 0;
        LastSequence = 0;
        lastStep = null;
        lastAttack = null;
        attackSequence = 0;
        receipts.Clear();
        minePassages.Clear();
        Floor = SceneFloor.Upper;
    }

    internal void ResetWavePosition()
    {
        // 保留入场版本、输入序号和攻击回执，防止重试前的旧包重新生效。
        position = default;
        Floor = SceneFloor.Upper;
        lastStep = null;
        lastAttack = null;
        Changed?.Invoke();
    }

    internal void ConsumeDownMove(TGame.Business.MoveScenePlayer request)
    {
        if (request.Sequence <= 0 || !IsCardinal(request.Dx, request.Dy))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid movement."));
        }
        LastSequence = Math.Max(LastSequence, request.Sequence);
    }

    internal static bool IsCardinal(int dx, int dy) => (dx is -1 or 1 && dy == 0) || (dy is -1 or 1 && dx == 0);

    internal static GridCell NextCell(GridCell from, int dx, int dy, SceneSpaceOptions space)
    {
        int Clamp(int coordinate, int direction)
        {
            long next = coordinate + (long)direction * space.StepSize;
            return (int)Math.Clamp(next, -space.HalfExtent, space.HalfExtent);
        }
        return new GridCell(Clamp(from.X, dx), Clamp(from.Y, dy));
    }

    internal bool Cooling(TimeProvider clock, SceneSpaceOptions space) => lastStep is { } previous &&
        clock.GetElapsedTime(previous) < TimeSpan.FromMilliseconds(space.MoveIntervalMilliseconds);

    internal void ApplyMovement(TGame.Business.WorldMoved result, TimeProvider clock)
    {
        logic.VerifyAccess();
        if (Version != result.Request.Visit || result.Request.Sequence <= LastSequence)
        {
            return;
        }
        LastSequence = result.Request.Sequence;
        if (result.TookStep)
        {
            lastStep = clock.GetTimestamp();
        }
        position = (result.X, result.Y);
        Changed?.Invoke();
    }

    internal void Move(int dx, int dy, long sequence, SceneSpaceOptions space, TimeProvider clock,
        SceneSinglePoint? point = null)
    {
        logic.VerifyAccess();
        if (sequence <= 0 || !IsCardinal(dx, dy))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Expected a positive sequence and one cardinal unit direction."));
        }

        if (sequence <= LastSequence)
        {
            return;
        }

        if (point?.Hosting is { } host)
        {
            var to = NextCell(new GridCell(position.X, position.Y), dx, dy, space);
            if (host.Routed(position.X, position.Y) || host.Routed(to.X, to.Y))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "World movement requires its owning block."));
            }
        }

        // 即使本步被节流也消费序号，防止其重试在稍后变成新移动。
        LastSequence = sequence;
        long now = clock.GetTimestamp();
        var interval = TimeSpan.FromMilliseconds(space.MoveIntervalMilliseconds);
        if (lastStep is { } previous && clock.GetElapsedTime(previous, now) < interval)
        {
            return;
        }

        lastStep = now;
        var next = NextCell(new GridCell(position.X, position.Y), dx, dy, space);
        if (point != null && !point.CanWalkStraight(new GridCell(position.X, position.Y), next))
        {
            return;
        }

        position = (next.X, next.Y);
        Changed?.Invoke();
    }
}
