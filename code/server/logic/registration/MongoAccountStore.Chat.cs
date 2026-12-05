using TGame.Business;

namespace TGame.Server.Logic;

internal sealed partial class MongoAccountStore
{
    internal Task<ChatPage> ChatAsync(StoreChat request, CancellationToken stop) =>
        ConfirmAsync(storage => storage.Chat.ExecuteAsync(request, storage.Guilds, stop));
}
