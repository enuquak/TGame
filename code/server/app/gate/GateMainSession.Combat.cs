using Grpc.Core;

namespace TGame.Server.Gate;

internal sealed partial class GateMainSession
{
    // 仅随入场版本清空。重挂场景连接和超时重试都继续使用首次分配的战斗序号。
    private readonly Dictionary<string, (string Target, long Sequence)> attacks = new(StringComparer.Ordinal);

    private async Task<object> AttackAsync(TargetAction action, GateSceneCall current, CancellationToken stop)
    {
        if (!attacks.TryGetValue(action.RequestId, out var reserved))
        {
            reserved = (action.TargetId, (long)attacks.Count + 1);
            attacks.Add(action.RequestId, reserved);
        }
        else if (reserved.Target != action.TargetId)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Attack request belongs to a different target."));
        }

        var result = await Actions.AttackAsync(current, reserved.Target, reserved.Sequence, stop);
        if (result.Sequence != reserved.Sequence || result.TargetId != reserved.Target)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, "Mismatched Scene attack receipt."));
        }

        return new
        {
            action.RequestId, action.Version, result.TargetId, result.Sequence, result.Accepted,
            result.Hit, result.Dead, result.Hp, result.MaxHp, result.Reason
        };
    }
}
