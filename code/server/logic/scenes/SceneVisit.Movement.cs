using Grpc.Core;

namespace TGame.Server.Logic;

public sealed partial class SceneVisit
{
    private long? lastStep;
    internal long LastSequence { get; private set; }

    private void ResetInputs()
    {
        LastSequence = 0;
        lastStep = null;
        lastAttack = null;
        attackSequence = 0;
        receipts.Clear();
    }

    internal void Move(int dx, int dy, long sequence, SceneSpaceOptions space, TimeProvider clock,
        SceneSinglePoint? point = null)
    {
        logic.VerifyAccess();
        bool horizontal = dx is -1 or 1 && dy == 0;
        bool vertical = dy is -1 or 1 && dx == 0;
        if (sequence <= 0 || !(horizontal || vertical))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Expected a positive sequence and one cardinal unit direction."));
        }

        if (sequence <= LastSequence)
        {
            return;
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
        int Clamp(int coordinate, int direction)
        {
            long next = coordinate + (long)direction * space.StepSize;
            return (int)Math.Clamp(next, -space.HalfExtent, space.HalfExtent);
        }

        var next = new GridCell(Clamp(position.X, dx), Clamp(position.Y, dy));
        if (point != null && !point.CanWalkStraight(new GridCell(position.X, position.Y), next))
        {
            return;
        }

        position = (next.X, next.Y);
        Changed?.Invoke();
    }
}
