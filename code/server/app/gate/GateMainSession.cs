using System.Collections.Concurrent;
using Grpc.Core;

namespace TGame.Server.Gate;

internal sealed partial class GateMainSession(IGatePlayerBackend backend, GateLogin login,
    ConcurrentDictionary<string, GateMainSession> tickets, TimeProvider clock)
{
    private sealed record Register(string Name, string Password, string RequestId);
    private sealed record Login(string Name, string Password);
    private sealed record CreateRole(string Name, string RequestId);
    private sealed record SelectRole(string Id);

    private string? accountId;
    private readonly HashSet<string> roles = new(StringComparer.Ordinal);
    private string? selectedId;
    private GatePlayer? player;

    internal async Task<object> HandleAsync(GateWire.Request request, CancellationToken stop)
    {
        await mutex.WaitAsync(stop);
        try
        {
            return await DispatchMainAsync(request, stop);
        }
        finally
        {
            mutex.Release();
        }
    }

    private async Task<object> DispatchMainAsync(GateWire.Request request, CancellationToken stop)
    {
        switch (request.Op)
        {
            case GateOperation.Register when accountId == null:
                var register = request.Read<Register>();
                var registered = await backend.RegisterAsync(login, GateWire.Required(register.Name),
                    GateWire.Required(register.Password), GateWire.Required(register.RequestId), stop);
                return new { accountId = registered };
            case GateOperation.Login when accountId == null:
                var credentials = request.Read<Login>();
                var account = await backend.LoginAsync(login, GateWire.Required(credentials.Name),
                    GateWire.Required(credentials.Password), stop);
                accountId = account.AccountId;
                roles.UnionWith(account.Roles.Select(role => role.Id));
                return new { account.Roles };
            case GateOperation.CreateRole when accountId != null && selectedId == null:
                var create = request.Read<CreateRole>();
                var created = await backend.CreateRoleAsync(login, accountId, GateWire.Required(create.Name),
                    GateWire.Required(create.RequestId), stop);
                roles.Add(created.Id);
                return created;
            case GateOperation.SelectRole when accountId != null:
                var role = request.Read<SelectRole>();
                return await SelectAsync(GateWire.Required(role.Id), stop);
            case GateOperation.Friends when player != null:
                return await FriendsAsync(request, stop);
            case GateOperation.Chat when player != null:
                return await ChatAsync(request, stop);
            case GateOperation.Market when player != null:
                return await MarketAsync(request, stop);
            case GateOperation.Activities when player != null:
                return await ActivitiesAsync(request, stop);
            case GateOperation.Mailbox when player != null:
                return await MailAsync(request, stop);
            case GateOperation.Guild when player != null:
                return await GuildAsync(request, stop);
            case GateOperation.Quests when player != null:
                request.Read<ReadPanel>();
                return await Actions.ReadQuestsAsync(login.SessionId, player, stop);
            case GateOperation.Inventory when player != null:
                request.Read<ReadPanel>();
                return await Actions.ReadInventoryAsync(login.SessionId, player, stop);
            case GateOperation.EnterDungeon:
                return await ChangeAsync(request, SceneKind.Dungeon, stop);
            case GateOperation.EnterYard:
                return await ChangeAsync(request, SceneKind.Dungeon, stop, yard: true);
            case GateOperation.ExitDungeon:
                return await ChangeAsync(request, SceneKind.World, stop);
            default:
                throw GateWire.WrongState();
        }
    }

    private async Task<object> SelectAsync(string roleId, CancellationToken stop)
    {
        if (selectedId != null && selectedId != roleId)
        {
            throw GateWire.WrongState();
        }

        if (!roles.Contains(roleId))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Unknown role"));
        }

        selectedId = roleId;
        if (player == null)
        {
            try
            {
                var handoff = await backend.HandoffAfterUnloadStartedAsync(login, accountId!, roleId, stop);
                if (handoff.RoleId != roleId)
                {
                    throw new InvalidOperationException("移交回执的角色不一致。");
                }

                player = handoff;
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound or StatusCode.InvalidArgument)
            {
                // 后端确认未移交，允许选择另一个合法角色。不确定的结果只可重试同一角色。
                selectedId = null;
                throw;
            }
        }

        if (pendingChange != null)
        {
            throw GateWire.WrongState();
        }

        if (scene == null)
        {
            var world = await backend.EnterWorldAsync(login.SessionId, player, stop);
            if (world.Kind != SceneKind.World)
            {
                throw new InvalidOperationException("首次入场的目标必须是主场景。");
            }

            SetScene(world);
        }

        return Receipt();
    }
}
