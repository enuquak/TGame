using System.Text;
using Grpc.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using TGame.Business;

namespace TGame.Server.Logic;

internal interface IGuildCommands
{
    Task<GuildResult> GuildAsync(StoredGuildRequest request, CancellationToken stop);
}

internal sealed class GuildStore(IMongoCollection<BsonDocument> guilds, int hallGoal = 0) : IGuildCommands
{
    public Task<GuildResult> GuildAsync(StoredGuildRequest request, CancellationToken stop) =>
        ExecuteAsync(request.Actor, request.Command, stop);

    private const int MaxNameLength = 40;
    private readonly SemaphoreSlim initializing = new(1);
    private volatile bool indexed;

    private async Task EnsureIndexesAsync(CancellationToken stop)
    {
        if (indexed)
        {
            return;
        }
        await initializing.WaitAsync(stop);
        try
        {
            if (indexed)
            {
                return;
            }
            var uniqueActive = new CreateIndexOptions<BsonDocument>
            {
                Unique = true, PartialFilterExpression = new BsonDocument("active", true)
            };
            var keys = Builders<BsonDocument>.IndexKeys;
            await guilds.Indexes.CreateManyAsync([
                new CreateIndexModel<BsonDocument>(keys.Ascending("members"), uniqueActive),
                new CreateIndexModel<BsonDocument>(keys.Ascending("nameKey"), uniqueActive)
            ], stop);
            indexed = true;
        }
        finally
        {
            initializing.Release();
        }
    }

    internal async Task<string?> FindGuildIdAsync(string baseId, CancellationToken stop)
    {
        RequireRole(baseId);
        await EnsureIndexesAsync(stop);
        var filter = new BsonDocument { { "active", true }, { "members", baseId } };
        var row = await guilds.Find(filter).Project(new BsonDocument("_id", 1)).FirstOrDefaultAsync(stop);
        return row?["_id"].AsString;
    }

    internal async Task<GuildResult> ExecuteAsync(string actor, GuildCommand command, CancellationToken stop)
    {
        RequireRole(actor);
        ArgumentNullException.ThrowIfNull(command);
        await EnsureIndexesAsync(stop);
        var op = command.Operation;
        if (op is GuildOperation.Mine or GuildOperation.Find)
        {
            var filter = new BsonDocument("active", true);
            if (op == GuildOperation.Mine)
            {
                filter.Add("members", actor);
            }
            else
            {
                filter.Add("nameKey", Name(command.Name).ToUpperInvariant());
            }
            var row = await guilds.Find(filter).FirstOrDefaultAsync(stop);
            return View(row, actor);
        }

        if (!Guid.TryParseExact(command.RequestId, "N", out var nonce))
        {
            throw Error(StatusCode.InvalidArgument, "Expected a guild request ID.");
        }
        var key = $"{actor}_{nonce:N}";
        if (op == GuildOperation.Create)
        {
            return await CreateAsync(actor, Name(command.Name), key, stop);
        }
        if (string.IsNullOrEmpty(command.GuildId) || command.GuildId.Length > 80)
        {
            throw Error(StatusCode.InvalidArgument, "Expected guild ID.");
        }
        return await ChangeAsync(actor, command, key, stop);
    }

    private async Task<GuildResult> CreateAsync(string actor, string name, string key, CancellationToken stop)
    {
        // 创建请求本身确定公会 ID。解散后保留回执，重试不会重建公会。
        var doc = new BsonDocument
        {
            { "_id", key }, { "active", true }, { "name", name }, { "nameKey", name.ToUpperInvariant() },
            { "leader", actor }, { "members", new BsonArray { actor } }, { "version", 1L },
            { "receipts", new BsonDocument(key, nameof(GuildOperation.Create)) }
        };
        try
        {
            await guilds.InsertOneAsync(doc, cancellationToken: stop);
        }
        catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var prior = await guilds.Find(new BsonDocument("_id", key)).FirstOrDefaultAsync(stop);
            if (prior == null || prior["name"] != name)
            {
                throw Error(StatusCode.AlreadyExists, "Name, membership or create request already used.");
            }
        }
        return new GuildResult { GuildId = key };
    }

    private async Task<GuildResult> ChangeAsync(string actor, GuildCommand cmd, string key, CancellationToken stop)
    {
        var id = cmd.GuildId;
        var fingerprint = cmd.Operation == GuildOperation.PostNotice
            ? $"{cmd.Operation}/{cmd.Notice}"
            : $"{cmd.Operation}/{cmd.Target}";
        while (true)
        {
            var row = await guilds.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(stop);
            if (row == null)
            {
                throw Error(StatusCode.NotFound, "Guild missing.");
            }
            var receipts = row["receipts"].AsBsonDocument;
            if (receipts.TryGetValue(key, out var prior))
            {
                if (prior != fingerprint)
                {
                    throw Error(StatusCode.AlreadyExists, "Request ID reused.");
                }
                return new GuildResult { GuildId = id };
            }
            if (!row["active"].AsBoolean)
            {
                throw Error(StatusCode.NotFound, "Guild dissolved.");
            }

            var version = row["version"].AsInt64;
            Apply(row, actor, cmd);
            row["version"] = checked(version + 1);
            receipts.Add(key, fingerprint);
            var filter = new BsonDocument { { "_id", id }, { "version", version } };
            try
            {
                var result = await guilds.ReplaceOneAsync(filter, row, cancellationToken: stop);
                if (result.MatchedCount == 1)
                {
                    return new GuildResult { GuildId = id };
                }
            }
            catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                throw Error(StatusCode.AlreadyExists, "Character already belongs to another guild.");
            }
        }
    }

    private void Apply(BsonDocument row, string actor, GuildCommand cmd)
    {
        var members = row["members"].AsBsonArray;
        if (cmd.Operation == GuildOperation.Join)
        {
            if (members.Contains(actor))
            {
                throw Error(StatusCode.AlreadyExists, "Already a member.");
            }
            members.Add(actor);
            return;
        }
        if (!members.Contains(actor))
        {
            throw Error(StatusCode.PermissionDenied, "Current guild membership required.");
        }
        bool leader = row["leader"] == actor;
        if (cmd.Operation is GuildOperation.BuildHall or GuildOperation.PostNotice)
        {
            ChangeHall(row, actor, cmd, leader);
            return;
        }
        if (cmd.Operation == GuildOperation.Leave)
        {
            if (leader && members.Count > 1)
            {
                throw Error(StatusCode.FailedPrecondition, "Transfer leadership before leaving.");
            }
            members.Remove(actor);
            if (members.Count == 0)
            {
                row["active"] = false;
                row["leader"] = "";
            }
            return;
        }
        if (cmd.Operation is not (GuildOperation.Remove or GuildOperation.Transfer))
        {
            throw Error(StatusCode.InvalidArgument, "Unknown guild operation.");
        }
        if (!leader)
        {
            throw Error(StatusCode.PermissionDenied, "Current leader required.");
        }
        RequireRole(cmd.Target);
        if (actor == cmd.Target || !members.Contains(cmd.Target))
        {
            throw Error(StatusCode.FailedPrecondition, "Choose another current member.");
        }
        if (cmd.Operation == GuildOperation.Transfer)
        {
            row["leader"] = cmd.Target;
            return;
        }
        members.Remove(cmd.Target);
    }

    private void ChangeHall(BsonDocument row, string actor, GuildCommand cmd, bool leader)
    {
        var builders = row.GetValue("builders", new BsonArray()).AsBsonArray;
        if (hallGoal == 0)
        {
            throw Error(StatusCode.FailedPrecondition, "本服未开放村庄会馆。");
        }
        if (cmd.Operation == GuildOperation.BuildHall)
        {
            if (builders.Count >= hallGoal || builders.Contains(actor))
            {
                throw Error(StatusCode.FailedPrecondition, "每人只能参与一次，完工后停止施工。");
            }
            // 与公会成员、版本及请求回执同文档保存，离会不撤销历史贡献。
            builders.Add(actor);
            row["builders"] = builders;
            return;
        }
        if (!leader)
        {
            throw Error(StatusCode.PermissionDenied, "只有会长可以更新公告。");
        }
        if (builders.Count < hallGoal)
        {
            throw Error(StatusCode.FailedPrecondition, "请先建成会馆。");
        }
        var notice = cmd.Notice.Trim();
        if (notice.Length > 160 || notice.Any(char.IsControl))
        {
            throw Error(StatusCode.InvalidArgument, "公告限 160 字，不能包含控制字符。");
        }
        row["notice"] = notice;
    }

    private GuildResult View(BsonDocument? row, string actor)
    {
        if (row == null)
        {
            return new GuildResult();
        }
        var result = new GuildResult { GuildId = row["_id"].AsString, Name = row["name"].AsString };
        var members = row["members"].AsBsonArray;
        if (members.Contains(actor))
        {
            result.Leader = row["leader"].AsString;
            result.Members.Add(members.Select(value => value.AsString));
            if (hallGoal > 0)
            {
                var builders = row.GetValue("builders", new BsonArray()).AsBsonArray;
                result.Hall = new GuildHall
                {
                    Goal = hallGoal, Builders = builders.Count, Contributed = builders.Contains(actor),
                    Notice = row.GetValue("notice", "").AsString
                };
            }
        }
        return result;
    }

    private static string Name(string raw)
    {
        var name = raw.Trim().Normalize(NormalizationForm.FormKC);
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid guild name.");
        }
        return name;
    }

    private static void RequireRole(string id)
    {
        if (!IdText.IsValid(id))
        {
            throw Error(StatusCode.InvalidArgument, "Invalid character ID.");
        }
    }

    private static RpcException Error(StatusCode code, string message) => AccountDirectory.Error(code, message);
}
