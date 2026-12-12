using TGame.Business;

namespace TGame.Server.Gate;

internal interface IGateGuilds
{
    Task<GuildResult> GuildAsync(Guid session, GatePlayer player, GuildCommand command, CancellationToken stop);
}

public sealed partial class ServerGatePlayerBackend : IGateGuilds
{
    public Task<GuildResult> GuildAsync(Guid session, GatePlayer player, GuildCommand command, CancellationToken stop) =>
        CallAsync<GuildResult>(player.BaseHost, new GateGuild
        {
            Control = Control(Get(session), player), Command = command
        }, stop);
}

internal sealed partial class GateMainSession
{
    private sealed record GuildInput(string Action, string? GuildId = null, string? Name = null,
        string? Target = null, string? RequestId = null, string Notice = "");

    private Task<GuildResult> GuildAsync(GateWire.Request request, CancellationToken stop)
    {
        if (player == null || backend is not IGateGuilds guilds)
        {
            throw GateWire.WrongState();
        }
        var input = request.Read<GuildInput>();
        var operation = input.Action switch
        {
            "mine" => GuildOperation.Mine,
            "find" => GuildOperation.Find,
            "create" => GuildOperation.Create,
            "join" => GuildOperation.Join,
            "leave" => GuildOperation.Leave,
            "transfer" => GuildOperation.Transfer,
            "remove" => GuildOperation.Remove,
            "buildHall" => GuildOperation.BuildHall,
            "postNotice" => GuildOperation.PostNotice,
            _ => throw GateWire.Invalid()
        };
        return guilds.GuildAsync(login.SessionId, player, new GuildCommand
        {
            Operation = operation, GuildId = input.GuildId ?? "", Name = input.Name ?? "",
            Target = input.Target ?? "", RequestId = input.RequestId ?? "", Notice = input.Notice
        }, stop);
    }
}
