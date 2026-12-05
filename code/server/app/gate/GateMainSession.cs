using Grpc.Core;

namespace TGame.Server.Gate;

internal sealed class GateMainSession(IGatePlayerBackend backend, GateLogin login)
{
    private sealed record Register(string Name, string Password, string RequestId);
    private sealed record Login(string Name, string Password);
    private sealed record CreateRole(string Name, string RequestId);
    private sealed record SelectRole(string Id);

    private string? accountId;
    private string? selectedId;
    private GatePlayer? player;
    private GateDestination? destination;

    internal async Task<object> HandleAsync(GateWire.Request request, CancellationToken stop)
    {
        switch (request.Op)
        {
            case "register" when accountId == null:
                var register = request.Read<Register>();
                var registered = await backend.RegisterAsync(login, GateWire.Required(register.Name),
                    GateWire.Required(register.Password), GateWire.Required(register.RequestId), stop);
                return new { accountId = registered };
            case "login" when accountId == null:
                var credentials = request.Read<Login>();
                var account = await backend.LoginAsync(login, GateWire.Required(credentials.Name),
                    GateWire.Required(credentials.Password), stop);
                accountId = account.AccountId;
                return new { account.Roles };
            case "createRole" when accountId != null && selectedId == null:
                var create = request.Read<CreateRole>();
                return await backend.CreateRoleAsync(login, accountId, GateWire.Required(create.Name),
                    GateWire.Required(create.RequestId), stop);
            case "selectRole" when accountId != null:
                var role = request.Read<SelectRole>();
                return await SelectAsync(GateWire.Required(role.Id), stop);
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

        selectedId = roleId;
        if (player == null)
        {
            try
            {
                player = await backend.HandoffAfterUnloadStartedAsync(login, accountId!, roleId, stop);
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound or StatusCode.InvalidArgument)
            {
                // 后端确认未移交，允许选择另一个合法角色。不确定的结果只可重试同一角色。
                selectedId = null;
                throw;
            }
        }

        destination ??= await backend.EnterWorldAsync(login.SessionId, player, stop);
        return new { player.BaseId, player.SoulId, destination.SceneId, destination.Version, destination.Kind, destination.Name };
    }
}
