using System.Collections.Concurrent;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic;

internal static class FriendChecks
{
    internal static async Task RunAsync(CancellationToken stop)
    {
        const string a = "100", b = "20", c = "3";
        var rows = new ConcurrentDictionary<string, FriendRelationship>();
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int readers = 0;
        async Task<FriendEntry> Send(string actor, string target, FriendOperation op, string id = "", string token = "")
        {
            var key = FriendRelationship.PairKey(actor, target);
            var cmd = new FriendCommand { Operation = op, OtherId = target, ApplicationId = id, ApplyToken = token };
            async Task<FriendRelationship?> Read()
            {
                var snapshot = rows.GetValueOrDefault(key);
                int reader = Interlocked.Increment(ref readers);
                if (reader == 2)
                {
                    barrier.SetResult();
                }
                await barrier.Task.WaitAsync(stop);
                return snapshot;
            }
            Task<bool> Save(FriendRelationship? old, FriendRelationship next) => Task.FromResult(old == null
                ? rows.TryAdd(key, next)
                : rows.TryUpdate(key, next, old));
            return await FriendRelationship.ExecuteAsync(actor, cmd, Read, Save, stop);
        }

        var pair = await Task.WhenAll(Send(a, b, FriendOperation.Apply), Send(b, a, FriendOperation.Apply));
        var pending = rows.Values.Single();
        var id = pending.ApplicationId;
        var sender = pending.Applicant;
        var recipient = pending.Recipient;
        if (pair.Any(entry => entry.ApplicationId != id || entry.Status != FriendStatus.Pending) || pair[0].Incoming == pair[1].Incoming)
        {
            throw new Exception("Concurrent requests did not converge.");
        }

        async Task Denied(Func<Task<FriendEntry>> action)
        {
            try
            {
                await action();
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.FailedPrecondition or StatusCode.PermissionDenied or StatusCode.InvalidArgument)
            {
                return;
            }
            throw new Exception("Unauthorized or stale friendship command succeeded.");
        }

        await Denied(() => Send(a, a, FriendOperation.Apply));
        await Denied(() => Send(c, sender, FriendOperation.Accept, id));
        await Denied(() => Send(c, recipient, FriendOperation.Reject, id));
        await Denied(() => Send(sender, recipient, FriendOperation.Accept, id));
        await Denied(() => Send(sender, recipient, FriendOperation.Reject, id));
        if (!(await Send(recipient, sender, FriendOperation.Inspect)).Incoming ||
            (await Send(sender, recipient, FriendOperation.Apply)).ApplicationId != id)
        {
            throw new Exception("Offline recipient lost pending request or replay duplicated it.");
        }

        var rejected = await Send(recipient, sender, FriendOperation.Reject, id);
        if (!rejected.Equals(await Send(recipient, sender, FriendOperation.Reject, id)))
        {
            throw new Exception("Reject replay changed the closed generation.");
        }
        await Denied(() => Send(sender, recipient, FriendOperation.Apply));
        var second = await Send(a, b, FriendOperation.Apply, token: rejected.ApplyToken);
        await Denied(() => Send(b, a, FriendOperation.Accept, id));
        await Denied(() => Send(b, a, FriendOperation.Reject, id));
        var accepted = await Send(b, a, FriendOperation.Accept, second.ApplicationId);
        if (!accepted.Equals(await Send(b, a, FriendOperation.Accept, second.ApplicationId)) ||
            (await Send(a, b, FriendOperation.Inspect)).Status != FriendStatus.Accepted)
        {
            throw new Exception("Accepted relationship was not mutual.");
        }
        await Denied(() => Send(c, a, FriendOperation.Remove, second.ApplicationId));
        var removed = await Send(a, b, FriendOperation.Remove, second.ApplicationId);
        if (!(await Send(b, a, FriendOperation.Remove, second.ApplicationId)).ApplyToken.Equals(removed.ApplyToken))
        {
            throw new Exception("Repeated remove changed the generation.");
        }
        await Denied(() => Send(a, b, FriendOperation.Apply, token: rejected.ApplyToken));
        var third = await Send(b, a, FriendOperation.Apply, token: removed.ApplyToken);
        await Send(a, b, FriendOperation.Accept, third.ApplicationId);
        await Denied(() => Send(a, b, FriendOperation.Remove, second.ApplicationId));
        if (rows.Values.Single().Status != FriendStatus.Accepted || (await Send(b, a, FriendOperation.Inspect)).ApplicationId != third.ApplicationId)
        {
            throw new Exception("Old action altered recreated friendship.");
        }
    }
}
