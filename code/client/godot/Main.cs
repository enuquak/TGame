using System.Net.WebSockets;
using System.Text.Json;
using Godot;
using TGame.Client.Engine;

namespace TGame.Client.Desktop;

public partial class Main : Control
{
    private readonly CancellationTokenSource lifetime = new();
    private GameSession game = null!;
    private bool busy;
    private string demoAddress = "";
    private bool IsDemo => demoAddress.Length > 0 && address.Text.Trim() == demoAddress;
    private LineEdit address = null!;
    private LineEdit user = null!;
    private LineEdit password = null!;
    private LineEdit newName = null!;
    private VBoxContainer roles = null!;

    public override void _Ready()
    {
        address = GetNode<LineEdit>("%Address");
        user = GetNode<LineEdit>("%User");
        password = GetNode<LineEdit>("%Password");
        newName = GetNode<LineEdit>("%NewName");
        roles = GetNode<VBoxContainer>("%Roles");

        SetupWorld();
        var demo = GetNode<Label>("%Demo");
        demoAddress = OS.GetEnvironment("TGAME_DEMO_GATE");
        var local = OS.GetEnvironment("TGAME_LOCAL_GATE");
        bool IsTemporary() => IsDemo || local.Length > 0 && address.Text.Trim() == local;
        address.TextChanged += _ => demo.Visible = IsTemporary();
        address.Text = demoAddress.Length > 0 ? demoAddress : OS.GetEnvironment("TGAME_GATE");
        demo.Visible = IsTemporary();
        GetNode<Button>("%Login").Pressed += () => Login(false);
        GetNode<LinkButton>("%Register").Pressed += () => Login(true);
        password.TextSubmitted += _ => Login(false);
        newName.TextSubmitted += _ => CreateRole();
        GetNode<Button>("%CreateRole").Pressed += CreateRole;
        GetNode<LinkButton>("%Switch").Pressed += () => Run(SignOut);
        (address.Text.Length > 0 ? user : address).GrabFocus();
    }

    private void Login(bool register) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(user.Text) || password.Text.Length == 0)
        {
            Notice("请先填写账号和密码。");
            return;
        }

        game?.Dispose();
        game = new GameSession(address.Text.Trim(), lifetime.Token);
        var list = await game.LoginAsync(user.Text.Trim(), password.Text, register);
        password.Clear();
        ShowRoles(true);
        foreach (var role in list)
        {
            AddRole(role);
        }

        if (list.Length == 0)
        {
            Notice("欢迎来到河湾。先给角色起个名字吧。");
            newName.GrabFocus();
        }
    });

    private void CreateRole() => Run(async () =>
    {
        var name = newName.Text.Trim();
        if (name.Length == 0)
        {
            Notice("请输入角色名。");
            return;
        }
        AddRole(await game.CreateAsync(name));
        newName.Clear();
    });

    private void AddRole(Role role)
    {
        var button = new Button { Text = $"进入小镇     ·     {role.Name}" };
        button.Pressed += () => Run(async () =>
        {
            await game.SelectAsync(role);
            await EnterAsync();
        });
        roles.AddChild(button);
    }

    private void ShowRoles(bool show)
    {
        GetNode<Control>("%Account").Visible = !show;
        GetNode<Control>("%Characters").Visible = show;
    }

    private Task SignOut()
    {
        game?.Dispose();
        game = null!;
        ShowGame(false);
        drafts.Clear();
        ClearChildren(roles);
        password.Clear();
        newName.Clear();
        ShowRoles(false);
        Notice("");
        return Task.CompletedTask;
    }

    private static void ClearChildren(Node parent)
    {
        foreach (var node in parent.GetChildren())
        {
            parent.RemoveChild(node);
            node.QueueFree();
        }
    }

    private void Notice(string text)
    {
        var label = GetNode<Label>(play.Visible ? "%Feedback" : "%Notice");
        label.Text = text;
        label.Visible = text.Length > 0;
    }

    private async void Run(Func<Task> action)
    {
        if (busy)
        {
            return;
        }
        busy = true;
        Notice("");
        try
        {
            await sampling;
            if (!lifetime.IsCancellationRequested)
            {
                await action();
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested)
        {
        }
        catch (GateRejectedException error)
        {
            if (play.Visible && game.NeedsConfirmation)
            {
                Notice("结果待确认，请打开手册按原请求重试。");
                return;
            }
            Notice(error.Message switch
            {
                "AlreadyExists" => play.Visible ? "该记录已存在，请刷新。" : "账号或角色名已存在。",
                "Unauthenticated" => "账号或密码不正确。",
                "InvalidArgument" => "请检查输入内容。",
                "PermissionDenied" => "当前操作没有权限。",
                "NotFound" => "找不到目标，请核对角色编号或位置。",
                "Unavailable" => "服务暂不可用，请稍后再试。",
                "OutOfRange" => "请再靠近一点。",
                "ResourceExhausted" => "当前资源不足，请稍后再试。",
                "FailedPrecondition" => "暂时无法执行，请检查位置和材料。",
                "Aborted" => "状态有变化，请刷新后再试。",
                _ => $"请求未完成（{error.Message}）"
            });
        }
        catch (Exception error) when (error is WebSocketException or IOException or InvalidDataException or JsonException)
        {
            Notice(error is InvalidDataException ? error.Message : $"连接或回执异常，{error.Message}");
        }
        finally
        {
            busy = false;
            if (!lifetime.IsCancellationRequested && play.Visible)
            {
                RefreshMap();
            }
        }
    }

    public override void _ExitTree()
    {
        lifetime.Cancel();
        game?.Dispose();
        lifetime.Dispose();
    }
}
