using Google.Protobuf;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class SceneInteractions
{
    private async Task<FarmResult> UseCombatMealAsync(PeerIdentity peer, UseSceneFarm request,
        PlayerSoul actor, SceneSinglePoint point, CancellationToken stop)
    {
        void CheckVisit()
        {
            RequireVisit(peer, request.Control, request.SceneId, request.Version);
            if (point.Scene.Kind != SceneKind.Dungeon || !point.IsCombatMember(actor))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "只能在自己的挑战中使用口粮。"));
            }
        }

        async Task<FarmResult> CallPlayer(FarmCommand cmd)
        {
            var reply = await routes.CallAsync<FarmResult>(actor.BaseId,
                new ApplyFarmCommand { BaseId = actor.BaseId, Command = cmd }, stop);
            if (reply.BaseId != actor.BaseId)
            {
                throw new RpcException(new Status(StatusCode.DataLoss, "食用回执角色不符。"));
            }
            return reply;
        }

        CheckVisit();
        var command = request.Command;
        FarmResult result;
        if (command.Operation == FarmOperation.ReadMeals)
        {
            result = await CallPlayer(command);
        }
        else
        {
            if (configuration.Farm is not { } farm || !farm.Meals.TryGetValue(command.Crop, out var recipe))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "未知料理。"));
            }
            result = await point.EatMealAsync(command, recipe.Healing, CheckVisit, CallPlayer, stop);
        }
        CheckVisit();
        result.SceneId = request.SceneId;
        result.Version = request.Version;
        return result;
    }
}

public sealed partial class SceneSinglePoint
{
    internal async Task<FarmResult> EatMealAsync(FarmCommand cmd, int healing, Action checkVisit,
        Func<FarmCommand, Task<FarmResult>> callPlayer, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(cmd.RequestId) || cmd.RequestId.Length > 128)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "缺少有效的食用请求号。"));
        }

        // 与重试本波共享互斥和副本快照中的操作回执，生命与回执在同一逻辑帧提交。
        var key = $"meal/{cmd.RequestId}";
        var fingerprint = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(cmd.ToByteArray()));
        await retryGate.WaitAsync(stop);
        try
        {
            checkVisit();
            if (Properties.WaveRetries.TryGetValue(key, out var previous))
            {
                if (previous != fingerprint)
                {
                    throw new RpcException(new Status(StatusCode.AlreadyExists, "食用请求号已占用。"));
                }
                return await callPlayer(new FarmCommand { Operation = FarmOperation.ReadMeals });
            }
            SettleDueStrike(GameClock);
            if (PlayerHp <= 0 || PlayerHp == PlayerMaxHp)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "倒地或满血时无法食用。"));
            }

            // Base 的版本和指纹保证重复调用只扣一餐；绑定副本，避免跨副本重放。
            var debit = cmd.Clone();
            debit.RequestId = $"{Scene.Id}/{fingerprint}";
            var result = await callPlayer(debit);
            if (PlayerHp > 0)
            {
                Properties.ChallengeHp = PlayerHp + Math.Min(healing, PlayerMaxHp - PlayerHp);
            }
            Properties.WaveRetries.Add(key, fingerprint);
            return result;
        }
        finally
        {
            retryGate.Release();
        }
    }
}
