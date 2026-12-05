using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TGame.Client;

public partial class App
{
    private const string MainPath = "/play/main";
    private readonly CancellationTokenSource lifetime = new();
    private GateChannel? main;
    private List<Role>? roles;
    private Admission? admission;
    private string account = "";
    private string password = "";
    private string roleName = "";
    private string? notice;
    private string? error;
    private bool registering;
    private bool busy;
    private (string Name, string Id)? registration;
    private (string Account, string Name, string Id)? creation;

    private void SwitchMode(bool register)
    {
        registering = register;
        error = null;
        notice = null;
    }

    private void SignOut()
    {
        main?.Dispose();
        main = null;
        admission = null;
        roles = null;
        password = "";
        roleName = "";
        error = null;
        notice = null;
    }

    private Task AuthenticateAsync() => RunAsync(async () =>
    {
        var name = account.Trim();
        var data = new JsonObject { ["name"] = name, ["password"] = password };
        if (registering)
        {
            if (registration?.Name != name)
            {
                registration = (name, Guid.NewGuid().ToString("N"));
            }

            data["requestId"] = registration.Value.Id;
            var reply = await MainCallAsync("register", data);
            var accountId = Wire.Id(reply, "accountId");
            SwitchMode(false);
            notice = $"已注册账号 {accountId}，可以登录。";
            registration = null;
            return;
        }

        var login = await MainCallAsync("login", data);
        var list = login["roles"]?.AsArray() ?? throw Wire.Missing("roles");
        roles = list.Select(Role.Read).ToList();
        password = "";
        Console.WriteLine("Gate 主连接已登录。");
    });

    private Task CreateAsync() => RunAsync(async () =>
    {
        var name = roleName.Trim();
        if (creation?.Account != account.Trim() || creation?.Name != name)
        {
            creation = (account.Trim(), name, Guid.NewGuid().ToString("N"));
        }

        var reply = await MainCallAsync("createRole", new() { ["name"] = name, ["requestId"] = creation.Value.Id });
        var role = Role.Read(reply);
        var currentRoles = roles ?? throw new InvalidOperationException("请重新登录。");
        if (!currentRoles.Any(item => JsonNode.DeepEquals(item.Id, role.Id)))
        {
            currentRoles.Add(role);
        }
        notice = $"已创建 {role.Name}（{role.Id}）。";
        creation = null;
        roleName = "";
    });

    private Task SelectAsync(Role role) => RunAsync(async () =>
    {
        var reply = await MainCallAsync("selectRole", new() { ["id"] = role.Id.DeepClone() });
        admission = Admission.Read(reply);
        Console.WriteLine($"Gate 已确认角色入场 scene={admission.SceneId} version={admission.Version}");
    });

    private Task<JsonObject> MainCallAsync(string op, JsonObject data)
    {
        main ??= new GateChannel(GateChannel.Endpoint(Navigation.Uri, MainPath));
        return main.CallAsync(op, data, lifetime.Token);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy)
        {
            return;
        }

        busy = true;
        error = null;
        notice = null;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or GateRejectedException or WebSocketException or
            InvalidOperationException or JsonException or InvalidDataException or FormatException)
        {
            error = ex.Message;
            if (main is { Connected: false })
            {
                main.Dispose();
                main = null;
                if (roles is not null)
                {
                    roles = null;
                    notice = "主连接已断开，请重新登录。";
                }
            }
        }
        finally
        {
            busy = false;
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        main?.Dispose();
        lifetime.Dispose();
    }
}
