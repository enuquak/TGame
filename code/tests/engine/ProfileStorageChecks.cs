using System.Globalization;
using TGame.Profile;
using TGame;
using TGame.Server.Engine;
using TGame.Server.Logic;
using Result = TGame.Profile.ProfileReply.Types.Result;

internal static class ProfileStorageChecks
{
    public static async Task RunAsync(string configPath, TestServices services, CancellationToken stop)
    {
        var idGenerator = services.IdGenerator;
        using var store = await ProfileStore.OpenAsync(ServerConfiguration.Load(configPath), idGenerator, services.Log, stop);
        // 检查数据使用独立的随机键，避免与运行中的进程共享雪花编号。
        var randomId = UInt128.Parse(Guid.NewGuid().ToString("N"), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var subject = randomId.ToString(CultureInfo.InvariantCulture);
        try
        {
            await CheckAsync(new ProfileRequest { Fetch = subject }, Result.Missing);
            await CheckAsync(new ProfileRequest
            {
                Publish = new EntitySummary { EntityId = subject, DisplayName = "storage check", Title = "initial" }
            }, Result.Stored);
            await CheckAsync(new ProfileRequest { Fetch = subject }, Result.Found, "initial");
            await CheckAsync(new ProfileRequest { Fetch = subject }, Result.Found, "initial");
            await CheckAsync(new ProfileRequest
            {
                Publish = new EntitySummary { EntityId = subject, DisplayName = "storage check", Title = "updated" }
            }, Result.Stored);
            await CheckAsync(new ProfileRequest { Fetch = subject }, Result.Found, "updated");
            await CheckAsync(new ProfileRequest { Withdraw = subject }, Result.Removed);
            await CheckAsync(new ProfileRequest { Fetch = subject }, Result.Missing);
            Console.WriteLine("PASS independent Profile storage, MongoDB/Redis reads, cache invalidation and removal.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var removed = await store.HandleAsync(
                new ProfileRequest { RequestId = idGenerator.GenId(), Withdraw = subject }, cleanup.Token);
            if (removed.Result != Result.Removed)
            {
                throw new Exception($"Could not clean up Profile test entity {subject}.");
            }
        }

        async Task CheckAsync(ProfileRequest request, Result expected, string? title = null)
        {
            request.RequestId = idGenerator.GenId();
            var reply = await store.HandleAsync(request, stop);
            if (reply.RequestId != request.RequestId ||
                reply.EntityId != subject ||
                reply.Result != expected ||
                (title is not null && (reply.Summary?.Title != title || reply.Summary.DisplayName != "storage check")))
            {
                throw new Exception($"Unexpected Profile storage result: {reply}");
            }
        }
    }
}
