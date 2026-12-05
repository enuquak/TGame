using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal partial interface IAccountStore
{
    Task<CharacterLocation> ReserveAsync(string accountId, string requestId, CharacterLocation candidate, CancellationToken stop);
    Task<CharacterLocation> ConfirmAsync(string accountId, string requestId, CharacterLocation opened, CancellationToken stop);
    Task<CharacterLocation?> FindOwnedAsync(string accountId, string playerId, CancellationToken stop);
    Task<List<CharacterSummary>> ListOwnedAsync(string accountId, CancellationToken stop);
}

internal sealed partial class AccountDirectory
{
    internal async Task<CharacterLocation> ReserveAsync(ReserveCharacter request, CancellationToken stop)
    {
        ValidateAccount(request.AccountId);
        ValidateRequestId(request.RequestId);
        if (!ServerProcess.TryParse(request.BaseName, out var host) || host.Type != ProcessType.BaseSvr)
        {
            throw Error(StatusCode.InvalidArgument, "Invalid character host.");
        }

        var name = request.Name;
        if (name.Length > 128 || name.Any(char.IsControl) || (name.Length > 0 && string.IsNullOrWhiteSpace(name)))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid character name.");
        }

        // 旧请求未携带名称，只允许查回已有的旧预留。
        var candidate = new CharacterLocation { PlayerId = ids.GenId(), BaseName = host.Name, Name = name };
        var saved = await store.ReserveAsync(request.AccountId, request.RequestId, candidate, stop);
        if (name.Length > 0 && saved.Name != name)
        {
            throw Error(StatusCode.AlreadyExists, "Creation request is bound to a different character name.");
        }

        return saved;
    }

    internal Task<CharacterLocation> ConfirmAsync(ConfirmCharacter request, CancellationToken stop)
    {
        ValidateAccount(request.AccountId);
        ValidateRequestId(request.RequestId);
        var character = request.Character;
        if (character is null ||
            !IdText.IsValid(character.PlayerId) ||
            !IdText.IsValid(character.SoulId) ||
            character.PlayerId == character.SoulId)
        {
            throw Error(StatusCode.InvalidArgument, "Invalid character identity.");
        }

        return store.ConfirmAsync(request.AccountId, request.RequestId, character, stop);
    }

    internal async Task<CharacterLocation> FindOwnedAsync(FindOwnedCharacter request, CancellationToken stop)
    {
        ValidateAccount(request.AccountId);
        if (!IdText.IsValid(request.PlayerId))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid Player ID.");
        }

        return await store.FindOwnedAsync(request.AccountId, request.PlayerId, stop)
            ?? throw Error(StatusCode.PermissionDenied, "Character does not belong to the authenticated account.");
    }

    private static void ValidateAccount(string id)
    {
        if (!IdText.IsValid(id))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid account ID.");
        }
    }
}
