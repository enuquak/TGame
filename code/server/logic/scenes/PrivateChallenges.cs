using System.Security.Cryptography;
using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

// 一个公开的副本入口持有其子实例的运行任务。准入事实始终读取子实例当前 SinglePoint。
internal sealed class PrivateChallenges(SceneDefinition definition, Func<SceneKind, CancellationToken, Task<SceneInstance>> open,
    SceneSinglePoints points, Func<SceneSinglePoint, SceneDefinition, CancellationToken, Task> initialize,
    EntityManager entities, TimeProvider retentionClock, GameLog log, CancellationToken stop)
{
    private const string SimulationFailed = "CHALLENGE_SIMULATION_FAILED";
    private sealed record Instance(SceneInstance Scene, CancellationTokenSource Lifetime, Task Simulation);
    private readonly Dictionary<string, Task<Instance>> owners = new(StringComparer.Ordinal);
    private bool closing;

    // 加入只能命中已有实例，错误邀请码不能创建场景或续期。
    internal SceneSinglePoint Join(string code)
    {
        var separator = code.IndexOf('.');
        if (separator < 1 ||
            !owners.TryGetValue(code[..separator], out var opening) ||
            !opening.IsCompletedSuccessfully ||
            opening.Result.Simulation.IsCompleted ||
            opening.Result.Scene.Entry is not SceneSinglePoint point ||
            point.Properties.PartyCode != code ||
            point.Properties.EncounterCompleted ||
            point.ChallengeExpired())
        {
            throw AccountDirectory.Error(StatusCode.PermissionDenied, "组队邀请无效或已结束。");
        }
        return point;
    }

    internal async Task<SceneSinglePoint> ResolveAsync(string owner, CancellationToken caller)
    {
        while (true)
        {
            caller.ThrowIfCancellationRequested();
            stop.ThrowIfCancellationRequested();
            if (closing)
            {
                throw new InvalidOperationException("挑战入口已关闭。");
            }

            if (!owners.TryGetValue(owner, out var opening))
            {
                opening = CreateAsync(owner, caller);
                owners.Add(owner, opening);
            }

            Instance instance;
            try
            {
                instance = await opening.WaitAsync(caller);
            }
            catch when (opening.IsFaulted || opening.IsCanceled)
            {
                if (owners.GetValueOrDefault(owner) == opening)
                {
                    owners.Remove(owner);
                }
                throw;
            }

            if (owners.GetValueOrDefault(owner) != opening)
            {
                continue;
            }
            var point = (SceneSinglePoint)instance.Scene.Entry!;
            if (!instance.Simulation.IsCompleted && !point.ChallengeExpired())
            {
                return point;
            }

            owners.Remove(owner);
            await CloseAsync(instance);
        }
    }

    private async Task<Instance> CreateAsync(string owner, CancellationToken caller)
    {
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop, caller);
        var scene = await open(definition.Kind, opening.Token);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            var point = (SceneSinglePoint)scene.Entry!;
            point.RetentionClock = retentionClock;
            point.Properties.ChallengeId = scene.Id;
            point.Properties.DefinitionName = definition.Name;
            point.Properties.ChallengeOwner = owner;
            if (definition.Yard == null && scene.Space.PartyLimit > 1)
            {
                point.Properties.PartyCode = owner + "." + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            }
            await initialize(point, definition, opening.Token);
            point.RetainChallenge();
            return new Instance(scene, lifetime, point.RunSimulationAsync(definition, entities, lifetime.Token));
        }
        catch
        {
            lifetime.Dispose();
            await points.CloseAsync(scene);
            throw;
        }
    }

    internal async Task RunAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), retentionClock);
            while (await timer.WaitForNextTickAsync(stop))
            {
                foreach (var (owner, opening) in owners.ToArray())
                {
                    if (owners.GetValueOrDefault(owner) != opening || !opening.IsCompleted)
                    {
                        continue;
                    }
                    if (!opening.IsCompletedSuccessfully)
                    {
                        owners.Remove(owner);
                        _ = opening.Exception;
                        continue;
                    }

                    var instance = await opening;
                    var point = (SceneSinglePoint)instance.Scene.Entry!;
                    if (instance.Simulation.IsCompleted || point.ChallengeExpired())
                    {
                        owners.Remove(owner);
                        await CloseAsync(instance);
                    }
                }
            }
        }
        finally
        {
            closing = true;
            await Task.WhenAll(owners.Values.ToArray().Select(async opening =>
            {
                if (!opening.IsFaulted && !opening.IsCanceled)
                {
                    await CloseAsync(await opening);
                }
            }));
            owners.Clear();
        }
    }

    private async Task CloseAsync(Instance instance)
    {
        try
        {
            instance.Lifetime.Cancel();
            await instance.Simulation;
        }
        catch (OperationCanceledException) when (instance.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception failure) when (instance.Simulation.IsFaulted)
        {
            log.Error(SimulationFailed, nameof(ProcessType.SceneSvr), id: instance.Scene.Id, detail: failure.ToString());
        }
        finally
        {
            await points.CloseAsync(instance.Scene);
            instance.Lifetime.Dispose();
        }
    }
}

public sealed partial class SceneSinglePoint
{
    internal TimeProvider RetentionClock { private get; set; } = TimeProvider.System;
    internal PrivateChallenges? Challenges { get; set; }

    internal void RequirePartySpace()
    {
        var members = Scene.SnapshotMembers().OfType<PlayerSoul>().ToArray();
        if (!members.Any(member => member.BaseId == Properties.ChallengeOwner))
        {
            throw AccountDirectory.Error(StatusCode.PermissionDenied, "队长已离开。");
        }
        if (members.Length >= Scene.Space.PartyLimit)
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "队伍已满。");
        }
    }

    internal void RetainChallenge(PlayerSoul? leaving = null)
    {
        if (Properties.HasChallengeId)
        {
            if ((Yard != null || Properties.HasPartyCode) && Scene.SnapshotMembers().OfType<PlayerSoul>().Any(member => member != leaving))
            {
                return;
            }
            Properties.ReconnectUntilUnixMs = RetentionClock.GetUtcNow().AddSeconds(Scene.Space.ChallengeRetentionSeconds).ToUnixTimeMilliseconds();
        }
    }

    internal bool ChallengeExpired()
    {
        if (!Properties.HasChallengeId)
        {
            return false;
        }
        if (Properties.ChallengeOwner.Length == 0)
        {
            return true;
        }
        return Properties.ReconnectUntilUnixMs > 0 && Properties.ReconnectUntilUnixMs <= RetentionClock.GetUtcNow().ToUnixTimeMilliseconds();
    }
}
