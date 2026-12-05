using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using TGame.Business;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

internal sealed class StoredAccount
{
    public required string Id { get; init; }
    public required string RequestId { get; init; }
    public required byte[] Salt { get; init; }
    public required byte[] Hash { get; init; }
    public required int Iterations { get; init; }
}

internal partial interface IAccountStore
{
    Task<StoredAccount?> FindAsync(string name, CancellationToken stop);
    Task<StoredAccount> InsertOrReadAsync(string name, StoredAccount candidate, CancellationToken stop);
}

internal sealed partial class AccountDirectory(IAccountStore store, IdGenerator ids)
{
    private const int Iterations = 600_000;

    internal async Task<AccountSummary> RegisterAsync(RegisterAccount request, CancellationToken stop)
    {
        ValidateRequestId(request.RequestId);
        var name = LoginName(request.Credentials);
        var password = request.Credentials.Password;
        var saved = await store.FindAsync(name, stop);
        if (saved is null)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var candidate = new StoredAccount
            {
                Id = ids.GenId(), RequestId = request.RequestId, Salt = salt,
                Iterations = Iterations, Hash = Derive(password, salt, Iterations)
            };
            saved = await store.InsertOrReadAsync(name, candidate, stop);
            if (saved.Id == candidate.Id)
            {
                return new AccountSummary { AccountId = saved.Id };
            }
        }

        if (saved.RequestId != request.RequestId || !Matches(password, saved))
        {
            throw Error(StatusCode.AlreadyExists, "Login name is already registered.");
        }

        return new AccountSummary { AccountId = saved.Id };
    }

    internal async Task<AccountSummary> AuthenticateAsync(AuthenticateAccount request, CancellationToken stop)
    {
        var name = LoginName(request.Credentials);
        var saved = await store.FindAsync(name, stop);
        if (saved is null || !Matches(request.Credentials.Password, saved))
        {
            throw Error(StatusCode.Unauthenticated, "Invalid account credentials.");
        }

        var summary = new AccountSummary { AccountId = saved.Id };
        var characters = await store.ListOwnedAsync(saved.Id, stop);
        summary.Characters.AddRange(characters);
        summary.PlayerIds.AddRange(characters.Select(character => character.PlayerId));
        return summary;
    }

    private static string LoginName(AccountCredentials? credentials)
    {
        if (credentials is null ||
            credentials.LoginName.Length > 128 ||
            credentials.Password.Length is < 1 or > 1024)
        {
            throw Error(StatusCode.InvalidArgument, "Invalid account credentials.");
        }

        var name = credentials.LoginName.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
        if (name.Length is < 1 or > 128 || name.Any(char.IsControl))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid login name.");
        }

        return name;
    }

    internal static void ValidateRequestId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid registration request ID.");
        }
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);

    private static bool Matches(string password, StoredAccount account) =>
        CryptographicOperations.FixedTimeEquals(Derive(password, account.Salt, account.Iterations), account.Hash);

    internal static RpcException Error(StatusCode status, string detail) => new(new Status(status, detail));
}
