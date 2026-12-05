using Grpc.Core;
using TGame.Business;

namespace TGame.Server.Logic;

internal sealed record FriendRelationship(string Applicant, string Recipient, string ApplicationId, FriendStatus Status, string ApplyToken = "")
{
    internal static string PairKey(string owner, string other)
    {
        if (!IdText.IsValid(owner) || !IdText.IsValid(other) || owner == other)
        {
            throw AccountDirectory.Error(StatusCode.InvalidArgument, "Two distinct character IDs are required.");
        }
        return string.CompareOrdinal(owner, other) < 0 ? owner + "/" + other : other + "/" + owner;
    }

    internal FriendEntry View(string owner)
    {
        if (owner != Applicant && owner != Recipient)
        {
            throw AccountDirectory.Error(StatusCode.PermissionDenied, "Not a participant.");
        }
        return new FriendEntry
        {
            OtherId = owner == Applicant ? Recipient : Applicant,
            ApplicationId = ApplicationId, Status = Status, Incoming = owner == Recipient, ApplyToken = ApplyToken
        };
    }

    internal static async Task<FriendEntry> ExecuteAsync(string owner, FriendCommand command,
        Func<Task<FriendRelationship?>> read, Func<FriendRelationship?, FriendRelationship, Task<bool>> save, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var current = await read();
            if (command.Operation == FriendOperation.Inspect)
            {
                return current?.View(owner) ?? new FriendEntry { OtherId = command.OtherId };
            }

            var next = Decide(owner, command, current);
            if (next == current || await save(current, next))
            {
                return next.View(owner);
            }
            // 另一端刚完成了操作，按新的申请 ID 和状态重新判定。
        }
    }

    private static FriendRelationship Decide(string owner, FriendCommand cmd, FriendRelationship? row)
    {
        if (row != null && row.View(owner).OtherId != cmd.OtherId)
        {
            throw AccountDirectory.Error(StatusCode.PermissionDenied, "Relationship belongs to another pair.");
        }
        if (cmd.Operation == FriendOperation.Apply)
        {
            if (row?.Status is FriendStatus.Pending or FriendStatus.Accepted)
            {
                return row;
            }
            if (cmd.ApplyToken != (row?.ApplyToken ?? ""))
            {
                throw Stale();
            }
            return new FriendRelationship(owner, cmd.OtherId, Guid.NewGuid().ToString("N"), FriendStatus.Pending);
        }

        if (row == null || row.ApplicationId != cmd.ApplicationId)
        {
            throw Stale();
        }
        if (cmd.Operation is FriendOperation.Accept or FriendOperation.Reject && owner != row.Recipient)
        {
            throw AccountDirectory.Error(StatusCode.PermissionDenied, "Only the recipient may answer.");
        }

        var status = cmd.Operation switch
        {
            FriendOperation.Accept when row.Status is FriendStatus.Pending or FriendStatus.Accepted => FriendStatus.Accepted,
            FriendOperation.Reject when row.Status is FriendStatus.Pending or FriendStatus.Rejected => FriendStatus.Rejected,
            FriendOperation.Remove when row.Status is FriendStatus.Accepted or FriendStatus.Removed => FriendStatus.Removed,
            _ => throw Stale()
        };
        if (row.Status == status)
        {
            return row;
        }
        var token = status is FriendStatus.Rejected or FriendStatus.Removed ? Guid.NewGuid().ToString("N") : "";
        return row with { Status = status, ApplyToken = token };
    }

    private static RpcException Stale() => AccountDirectory.Error(StatusCode.FailedPrecondition, "Friend application is no longer current.");
}
