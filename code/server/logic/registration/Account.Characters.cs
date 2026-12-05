using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed partial class Account
{
    public Task<CharacterLocation> CreateCharacterAsync(string requestId, string name, CancellationToken stop) =>
        RunVerifiedAsync(token => CreateAsync(requestId, name, token), stop);

    private async Task<CharacterLocation> CreateAsync(string requestId, string name, CancellationToken stop)
    {
        AccountDirectory.ValidateRequestId(requestId);
        var host = node.ConnectedPeers(ProcessType.BaseSvr).MinBy(peer => peer.Name, StringComparer.Ordinal);
        if (host is null)
        {
            throw AccountDirectory.Error(StatusCode.Unavailable, "No connected BaseSvr.");
        }

        var reservation = await node.CallPeerAsync<CharacterLocation>(directory, new ReserveCharacter
        {
            AccountId = AccountId, RequestId = requestId, BaseName = host.Name, Name = name
        }, stop);
        var opened = await OpenAsync(reservation, reservation.SoulId.Length == 0, stop);
        if (reservation.SoulId.Length != 0)
        {
            return opened;
        }

        return await node.CallPeerAsync<CharacterLocation>(directory, new ConfirmCharacter
        {
            AccountId = AccountId, RequestId = requestId, Character = opened
        }, stop);
    }

    public Task<CharacterLocation> SelectCharacterAsync(string playerId, CancellationToken stop) =>
        RunVerifiedAsync(token => SelectAsync(playerId, token), stop);

    private async Task<CharacterLocation> SelectAsync(string playerId, CancellationToken stop)
    {
        var owned = await node.CallPeerAsync<CharacterLocation>(directory, new FindOwnedCharacter
        {
            AccountId = AccountId, PlayerId = playerId
        }, stop);
        return await OpenAsync(owned, false, stop);
    }

    private async Task<CharacterLocation> OpenAsync(CharacterLocation expected, bool create, CancellationToken stop)
    {
        var opened = await node.CallPeerAsync<CharacterLocation>(expected.BaseName, new OpenAssignedPlayer
        {
            PlayerId = expected.PlayerId, CreateIfMissing = create
        }, stop);
        if (opened.PlayerId != expected.PlayerId ||
            opened.BaseName != expected.BaseName ||
            !IdText.IsValid(opened.SoulId) ||
            (expected.SoulId.Length > 0 && opened.SoulId != expected.SoulId))
        {
            throw AccountDirectory.Error(StatusCode.FailedPrecondition, "Stored Player identity does not match.");
        }

        // 名称属于账号目录，Base 只确认 Player 和 Soul 的存档身份。
        opened.Name = expected.Name;
        return opened;
    }
}
