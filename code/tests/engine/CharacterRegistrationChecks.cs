using System.Collections.Concurrent;
using Grpc.Core;
using MongoDB.Bson;
using TGame;
using TGame.Business;
using TGame.Server;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal sealed partial class MemoryAccountStore
{
    internal readonly ConcurrentDictionary<(string Account, string Request), CharacterLocation> Characters = new();
    internal bool FailConfirmation;
    internal bool LoseConfirmation;

    public Task<CharacterLocation> ReserveAsync(string accountId, string requestId, CharacterLocation candidate,
        CancellationToken stop)
    {
        var key = (accountId, requestId);
        if (candidate.Name.Length == 0)
        {
            if (!Characters.TryGetValue(key, out var legacy) || legacy.Name.Length > 0)
            {
                throw AccountDirectory.Error(StatusCode.InvalidArgument, "Character name is required.");
            }

            return Task.FromResult(ForDisplay(legacy));
        }

        return Task.FromResult(ForDisplay(Characters.GetOrAdd(key, candidate)));
    }

    private static CharacterLocation ForDisplay(CharacterLocation stored)
    {
        var copy = stored.Clone();
        if (copy.Name.Length == 0)
        {
            copy.Name = copy.PlayerId;
        }
        return copy;
    }

    public Task<CharacterLocation> ConfirmAsync(string accountId, string requestId, CharacterLocation opened,
        CancellationToken stop)
    {
        if (FailConfirmation)
        {
            FailConfirmation = false;
            throw new IOException("Confirmation unavailable.");
        }

        var key = (accountId, requestId);
        var pending = Characters[key];
        if (pending.BaseName != opened.BaseName ||
            pending.PlayerId != opened.PlayerId ||
            (pending.SoulId.Length > 0 && pending.SoulId != opened.SoulId))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Conflicting confirmation."));
        }

        var confirmed = pending.Clone();
        confirmed.SoulId = opened.SoulId;
        Characters[key] = confirmed;
        if (LoseConfirmation)
        {
            LoseConfirmation = false;
            throw new IOException("Confirmation reply lost.");
        }

        return Task.FromResult(ForDisplay(confirmed));
    }

    public Task<CharacterLocation?> FindOwnedAsync(string accountId, string playerId, CancellationToken stop) =>
        Task.FromResult(Owned(accountId).SingleOrDefault(character => character.PlayerId == playerId));

    public Task<List<CharacterSummary>> ListOwnedAsync(string accountId, CancellationToken stop) =>
        Task.FromResult(Owned(accountId).Select(character => new CharacterSummary
        {
            PlayerId = character.PlayerId, Name = character.Name
        }).ToList());

    private IEnumerable<CharacterLocation> Owned(string accountId) =>
        Characters.Where(pair => pair.Key.Account == accountId && pair.Value.SoulId.Length > 0)
            .Select(pair => ForDisplay(pair.Value));
}

internal static class CharacterRegistrationChecks
{
    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var config = TestNodes.LoadConfiguration();
        var storage = config.EntityStorage!;
        var gate = services.CreateNode(new ServerProcess(ProcessType.GateSvr, 1), config);
        var login = services.CreateNode(new ServerProcess(ProcessType.LoginSvr, 1), config);
        var db = services.CreateNode(new ServerProcess(ProcessType.DBMgrSvr, 1), config);
        var host = services.CreateNode(new ServerProcess(ProcessType.BaseSvr, 1), config);
        await using var logic = new LogicThread(config);
        logic.Start();
        var router = new PeerIdentity(new ServerProcess(ProcessType.RouterSvr, 1).Name, 1);
        var routers = new MemoryEntityRouters(new RouterMember(router, true));
        var accounts = new EntityManager(logic, services.Ids, routers);
        var entities = new EntityManager(logic, services.Ids, routers);
        var directory = new MemoryAccountStore();
        RegistrationServices.BindDirectory(db, new AccountDirectory(directory, services.Ids));
        new LoginAccounts(login, accounts, storage).Bind();

        var mongo = new MemoryArchiveCommands();
        var loseArchiveReply = true;
        using var archives = new MongoEntityArchiveStore(new PhysicalTimeSource(), storage.CollectionName, async (command, token) =>
        {
            var reply = await mongo.ExecuteAsync(command, token);
            if (loseArchiveReply && command.GetValue("findAndModify", "").AsString == storage.CollectionName)
            {
                loseArchiveReply = false;
                throw new IOException("Player write reply lost.");
            }
            return reply;
        });
        new EntityArchiveEndpoint(db, storage, new EntityStorageQueue(storage), archives).Bind();
        var persistence = new EntityPersistence(logic, services.Ids, new EntityArchiveClient(host, storage));
        new PlayerService(logic, entities, BusinessPropertySchema.Create(), persistence, services.Ids).BindRegistration(host);
        await using var gl = new MemoryPeerConnection(gate, 1, login, 2, services.Ids.GenId(), stop);
        await using var ld = new MemoryPeerConnection(login, 2, db, 3, services.Ids.GenId(), stop);
        await using var lb = new MemoryPeerConnection(login, 2, host, 4, services.Ids.GenId(), stop);
        await using var bd = new MemoryPeerConnection(host, 4, db, 3, services.Ids.GenId(), stop);
        await using var gb = new MemoryPeerConnection(gate, 1, host, 4, services.Ids.GenId(), stop);

        async Task<AuthenticatedAccount> SignInAsync(string name)
        {
            var credentials = new AccountCredentials { LoginName = name, Password = "example-secret" };
            await gate.CallPeerAsync<AccountSummary>(login.Name, new RegisterAccount
            {
                Credentials = credentials, RequestId = "signup"
            }, stop);
            return await gate.CallPeerAsync<AuthenticatedAccount>(login.Name, new AuthenticateAccount { Credentials = credentials }, stop);
        }

        var user = await SignInAsync("owner");
        var stranger = await SignInAsync("stranger");
        var create = new CreateCharacter { Session = user.Session, RequestId = "first" };
        Task<CharacterLocation> CreateAsync() => gate.CallPeerAsync<CharacterLocation>(login.Name, create, stop);
        Task<CharacterLocation> SelectAsync(AccountSession session, string id) =>
            gate.CallPeerAsync<CharacterLocation>(login.Name, new SelectCharacter { Session = session, PlayerId = id }, stop);

        await MongoArchiveChecks.ExpectErrorAsync(CreateAsync, StatusCode.InvalidArgument);
        create.Name = "烟雨";
        await MongoArchiveChecks.ExpectErrorAsync(CreateAsync, StatusCode.Unavailable);
        var reservation = directory.Characters.Single().Value;
        var id = reservation.PlayerId;
        create.Name = "山月";
        await MongoArchiveChecks.ExpectErrorAsync(CreateAsync, StatusCode.AlreadyExists);
        create.Name = "烟雨";
        await MongoArchiveChecks.ExpectErrorAsync(() => SelectAsync(user.Session, id), StatusCode.PermissionDenied);
        directory.FailConfirmation = true;
        await MongoArchiveChecks.ExpectErrorAsync(() => CreateAsync(), StatusCode.Unavailable);
        directory.LoseConfirmation = true;
        await MongoArchiveChecks.ExpectErrorAsync(() => CreateAsync(), StatusCode.Unavailable);
        var replay = await CreateAsync();
        if (replay.PlayerId != id ||
            !IdText.IsValid(replay.SoulId) ||
            replay.BaseName != host.Name ||
            replay.Name != create.Name)
        {
            throw new Exception("重试应恢复已保存角色并确认原预留。");
        }

        await MongoArchiveChecks.ExpectErrorAsync(() => SelectAsync(stranger.Session, id), StatusCode.PermissionDenied);
        await MongoArchiveChecks.ExpectErrorAsync(() => SelectAsync(new AccountSession(), id), StatusCode.Unauthenticated);
        await MongoArchiveChecks.ExpectErrorAsync(() => gate.CallPeerAsync<CharacterLocation>(host.Name,
            new OpenAssignedPlayer { PlayerId = id }, stop), StatusCode.PermissionDenied);

        await entities.DestroyAsync(id, stop);
        var again = await SignInAsync("owner");
        var selected = await SelectAsync(again.Session, id);
        var expected = new CharacterSummary { PlayerId = id, Name = create.Name };
        if (!again.Account.PlayerIds.SequenceEqual([id]) ||
            !again.Account.Characters.SequenceEqual([expected]) ||
            !selected.Equals(replay))
        {
            throw new Exception("再次登录及读档必须返回同一归属、PlayerId、SoulId 和 Base。");
        }

        create.Name = "山月";
        await MongoArchiveChecks.ExpectErrorAsync(CreateAsync, StatusCode.AlreadyExists);
        create.RequestId = "second";
        var concurrent = await Task.WhenAll(CreateAsync(), CreateAsync());
        if (!concurrent[0].Equals(concurrent[1]) ||
            concurrent[0].PlayerId == id ||
            concurrent[0].SoulId == replay.SoulId ||
            directory.Characters.Count != 2)
        {
            throw new Exception("同一创建请求的并发重放必须共用一个独立角色。");
        }

        // 模拟 R02 文档与旧客户端的无名重放，验证同一登录摘要中的两种角色。
        directory.Characters[(user.Account.AccountId, "first")].Name = "";
        create.RequestId = "first";
        create.Name = "";
        var legacy = await CreateAsync();
        var mixed = await SignInAsync("owner");
        var legacySelected = await SelectAsync(mixed.Session, id);
        var projected = new BsonDocument { { "playerId", id } };
        var oldDocument = new BsonDocument(projected) { { "baseName", host.Name }, { "soulId", replay.SoulId } };
        if (legacy.Name != id ||
            legacySelected.Name != id ||
            !mixed.Account.PlayerIds.SequenceEqual(mixed.Account.Characters.Select(role => role.PlayerId)) ||
            mixed.Account.Characters.Single(role => role.PlayerId == id).Name != id ||
            mixed.Account.Characters.Single(role => role.PlayerId == concurrent[0].PlayerId).Name != "山月" ||
            MongoAccountStore.Summary(projected).Name != id ||
            MongoAccountStore.Location(oldDocument).Name != id)
        {
            throw new Exception("缺少名称的旧记录应按 PlayerId 展示，保留新角色名和原有 ID 列表。");
        }
    }
}
