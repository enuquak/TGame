using Godot;
using System.Net.WebSockets;
using System.Text.Json;
using TGame.Client.Engine;
using Environment = System.Environment;

namespace TGame.Client.Desktop;

public partial class Main
{
    private Control play = null!;
    private Control sheet = null!;
    private RiverMap map = null!;
    private VBoxContainer content = null!;
    private Task sampling = Task.CompletedTask;
    private long nextSample;
    private long nextYardRead;
    private long nextBlockRead;
    private long nextQuestRead;
    private long nextRefresh;
    private Func<Task>? refreshSheet;
    private Vector2I tap;
    private bool stopped;
    private const int YardReadMilliseconds = 2000;

    private void SetupWorld()
    {
        play = GetNode<Control>("Play");
        map = GetNode<RiverMap>("Play/Map");
        map.GuiInput += PointAt;
        sheet = GetNode<Control>("%Sheet");
        content = GetNode<VBoxContainer>("%Content");
        GetNode<Button>("%Exit").Pressed += () => Run(SignOut);
        GetNode<Button>("%Close").Pressed += () =>
        {
            if (!busy)
            {
                CloseSheet();
            }
        };
        GetNode<Button>("%Use").Pressed += Use;
        GetNode<Button>("%Book").Pressed += Handbook;
        GetNode<Button>("%Bag").Pressed += Bag;
        GetNode<Button>("%Leave").Pressed += Leave;
        GetNode<Button>("%Team").Pressed += Team;
        GetNode<Button>("%Farm").Pressed += Farm;
    }

    private void ShowGame(bool open)
    {
        GetNode<Control>("Cover").Visible = !open;
        GetNode<Control>("Lobby").Visible = !open;
        play.Visible = open;
        GetNode<Button>("%Bag").Disabled = false;
        GetNode<Button>("%Farm").Disabled = false;
        map.Outline = null;
        CloseSheet();
        tap = default;
        stopped = false;
        Notice("");
    }

    private async Task EnterAsync()
    {
        ShowGame(true);
        map.Present(game);
        if (game.Entry.IsYard)
        {
            await ReadYardAsync();
            return;
        }
        await game.QuestsAsync();
        await ReadStoryAsync();
    }

    private async Task ReadYardAsync()
    {
        nextYardRead = Environment.TickCount64 + YardReadMilliseconds;
        await game.FarmAsync();
        await game.LandAsync();
    }

    private void Travel(bool yard = false, string code = "", string owner = "") => Run(async () =>
    {
        await game.TravelAsync(yard, code, owner);
        await EnterAsync();
    });

    private void Leave()
    {
        if (game.InWorld)
        {
            return;
        }
        if (game.View.InLowerMine)
        {
            Notice("先沿木梯回到一层，再离开矿洞。");
            return;
        }
        if (game.Entry.IsYard && !game.Entry.IsYardGuest && !game.Near(game.Entry.GatePoint))
        {
            Notice("靠近院门后再返回河湾。");
            return;
        }
        Travel();
    }

    private static Vector2I Direction(Key key) => key switch
    {
        Key.A or Key.Left => Vector2I.Left,
        Key.D or Key.Right => Vector2I.Right,
        Key.S or Key.Down => new(0, -1),
        Key.W or Key.Up => new(0, 1),
        _ => default
    };

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (!play.Visible || @event is not InputEventKey { Pressed: true, Echo: false } key)
        {
            return;
        }
        if (key.Keycode == Key.Escape && !busy)
        {
            CloseSheet();
            return;
        }
        if (stopped && key.Keycode == Key.E)
        {
            Use();
            return;
        }
        if (sheet.Visible || stopped || busy)
        {
            return;
        }

        switch (key.Keycode)
        {
            case Key.E:
                Use();
                break;
            case Key.F:
                Farm();
                break;
            case Key.C:
                Team();
                break;
            case Key.J:
                Handbook();
                break;
            case Key.B:
                Bag();
                break;
            case Key.R:
                Leave();
                break;
            default:
                tap = Direction(key.Keycode);
                break;
        }
    }

    private Vector2I ReadInput()
    {
        var step = tap;
        tap = default;
        if (sheet.Visible || game.View.Combat?.Down == true)
        {
            return default;
        }
        if (step != default)
        {
            return step;
        }
        if (!GetWindow().HasFocus())
        {
            return default;
        }
        foreach (var key in MovementKeys)
        {
            if (Input.IsKeyPressed(key))
            {
                return Direction(key);
            }
        }
        return default;
    }

    private static readonly Key[] MovementKeys = [Key.W, Key.A, Key.S, Key.D, Key.Left, Key.Right, Key.Up, Key.Down];

    public override void _Process(double delta)
    {
        if (!play.Visible ||
            stopped ||
            busy ||
            !sampling.IsCompleted ||
            Environment.TickCount64 < nextSample)
        {
            return;
        }
        sampling = SampleAsync();
    }

    private async Task SampleAsync()
    {
        var direction = ReadInput();
        if (direction != default)
        {
            map.Facing = direction;
            if (Input.IsKeyPressed(Key.Shift))
            {
                direction = default;
            }
            Notice("");
        }
        try
        {
            var completed = game.View.EncounterCompleted;
            await game.StepAsync(direction.X, direction.Y);
            // 队友也能击败守卫，通关事件可能晚于战斗快照写入任务。
            bool waiting = game.Chapter?.Target == "boss" && Environment.TickCount64 >= nextQuestRead;
            if (game.View.EncounterCompleted && (!completed || waiting))
            {
                nextQuestRead = Environment.TickCount64 + 1500;
                await game.QuestsAsync();
            }
            if (game.Entry.IsYard && Environment.TickCount64 >= nextYardRead && !sheet.Visible)
            {
                await ReadYardAsync();
            }
            if (map.Outline != null && Environment.TickCount64 >= nextBlockRead)
            {
                nextBlockRead = Environment.TickCount64 + 500;
                try
                {
                    map.Outline = await game.WorldBlocksAsync();
                }
                catch (Exception error) when (error is GateRejectedException or InvalidDataException)
                {
                    map.Outline = null;
                    Notice("分块信息暂不可用。");
                }
            }
            if (!busy && refreshSheet != null && Environment.TickCount64 >= nextRefresh)
            {
                try
                {
                    await refreshSheet();
                }
                catch (GateRejectedException)
                {
                    refreshSheet = null;
                    Notice("自动刷新暂停，请重新打开面板。");
                }
            }
            if (!lifetime.IsCancellationRequested)
            {
                RefreshMap();
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested)
        {
        }
        catch (GateRejectedException error) when (error.Message is "Aborted" or "Unavailable")
        {
            Notice("场景暂时不可用，正在重试…");
        }
        catch (Exception error) when (error is WebSocketException or IOException or InvalidDataException or JsonException or GateRejectedException)
        {
            StopSampling();
        }
        finally
        {
            nextSample = Environment.TickCount64 + GameSession.SampleMilliseconds;
        }
    }

    private void StopSampling()
    {
        stopped = true;
        CloseSheet();
        var button = GetNode<Button>("%Use");
        button.Text = game.Traveling ? "E    重试本次切场" : "E    重新连接场景";
        button.Visible = game.CanRecover;
        GetNode<Button>("%Bag").Disabled = true;
        GetNode<Button>("%Farm").Disabled = true;
        GetNode<Button>("%Leave").Visible = game.CanRecover && game.Entry.IsYardGuest && !game.Traveling;
        if (game.CanRecover)
        {
            Notice(game.Entry.IsYardGuest ? "小院连接已中断，也可以点击离开。" : "场景连接已中断。");
        }
        else
        {
            Notice("登录连接已断开，请退出后重新登录。");
        }
    }

    private void RefreshMap()
    {
        if (!game.Playing || stopped)
        {
            StopSampling();
            return;
        }

        map.Present(game);
        var self = game.View.Self;
        string title = game.Entry.IsYard ? "河湾小院" : "暗泉矿洞";
        if (game.InWorld)
        {
            title = "河湾小镇";
        }
        var info = $"{title}    ·    {self.Name}    ({self.X}, {self.Y})";
        if (game.View.Combat is { } combat)
        {
            info += $"\n生命 {combat.Hp}/{combat.MaxHp}    {game.View.Encounter}";
            if (combat.Warning is { } warning)
            {
                info += $"\n重击倒计时    {warning.SecondsLeft:F1} 秒";
            }
        }
        else if (game.Entry.IsYard)
        {
            info += $"\n{game.Farm?.Calendar}    面前 ({map.Target.X}, {map.Target.Y})";
        }
        else if (game.Entry.FarmPoint is { } farm)
        {
            var weather = game.View.Raining == true ? "雨" : "晴";
            info += $"\n{weather}    ·    农舍 ({farm.X}, {farm.Y})";
        }

        if (!game.Entry.IsYard && game.Chapter is { } chapter)
        {
            info += $"\n目标    {chapter.Objective}";
        }

        GetNode<Label>("%Info").Text = info;
        GetNode<Button>("%Use").Show();
        GetNode<Button>("%Use").Text = $"E    {ContextAction().Label}";
        GetNode<Button>("%Leave").Visible = !game.InWorld && !game.View.InLowerMine;
        GetNode<Button>("%Farm").Visible = game.InWorld || game.Entry.IsYard;
    }

    private void PointAt(InputEvent input)
    {
        if (input is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } click ||
            stopped ||
            busy ||
            sheet.Visible ||
            game.Entry.IsYard ||
            game.View.Combat?.Down == true)
        {
            return;
        }

        var point = click.Position;
        if (map.Pick(point) is { } actor)
        {
            var reach = game.Entry.InteractionRadius;
            if (game.DistanceSquared(actor.X, actor.Y) > reach * reach)
            {
                Notice($"{actor.Name}    ({actor.X}, {actor.Y})    请再靠近一些。");
                return;
            }
            Interact(actor);
            return;
        }
        if (game.Entry.FarmPoint is { } farm && map.Hits(point, farm.X, farm.Y))
        {
            Farm();
            return;
        }
        if (game.View.DockBoard is { } board && map.Hits(point, board.X, board.Y))
        {
            Dock();
            return;
        }
        if (!game.View.InLowerMine && game.Entry.GatePoint is { } gate && map.Hits(point, gate.X, gate.Y))
        {
            if (game.Near(gate))
            {
                Travel();
            }
            else
            {
                Notice("请靠近洞口。");
            }
        }
    }

    private void Use()
    {
        if (stopped && game.CanRecover)
        {
            Run(async () =>
            {
                stopped = false;
                await game.RecoverAsync();
                await EnterAsync();
            });
            return;
        }
        if (!stopped && !busy && !sheet.Visible)
        {
            ContextAction().Execute();
        }
    }

    private (string Label, Action Execute) ContextAction()
    {
        if (game.View.Combat?.Down == true)
        {
            return ("重新挑战本波", () => Run(game.RetryWaveAsync));
        }
        if (game.Entry.IsYard)
        {
            return ("打理面前的地块", Inspect);
        }
        if (game.InWorld && game.Near(game.Entry.FarmPoint))
        {
            return ("进入小院", () => Travel(yard: true));
        }

        var self = game.View.Self;
        var aimed = map.Target;
        var gate = game.Entry.GatePoint;
        var radius = game.Entry.InteractionRadius;
        var target = game.View.Entities
            .Where(e => e.Id != self.Id && e.Kind != ActorKind.Player && game.DistanceSquared(e.X, e.Y) <= radius * radius)
            .MinBy(e => e.X == aimed.X && e.Y == aimed.Y ? -1 : game.DistanceSquared(e.X, e.Y));
        if (game.View.DockBoard is { } board)
        {
            var distance = game.DistanceSquared(board.X, board.Y);
            if (distance <= radius * radius && (target == null || distance <= game.DistanceSquared(target.X, target.Y)))
            {
                return ("码头收集板", () => Dock());
            }
        }
        if (game.InWorld && gate != null && game.Near(gate) &&
            (target == null || game.DistanceSquared(gate.X, gate.Y) < game.DistanceSquared(target.X, target.Y)))
        {
            return ("进入矿洞", () => Travel());
        }
        if (target == null)
        {
            return ("靠近目标互动", () => Notice("走近农舍、矿洞或资源点后按 E。"));
        }

        var text = target.Kind switch
        {
            ActorKind.Monster => $"攻击 {target.Name}",
            ActorKind.Descent => "下到第二层",
            ActorKind.Ladder => "沿木梯回一层",
            ActorKind.Rockfall => "用铜镐破岩下井",
            ActorKind.Fishing => "抛竿",
            _ => target.Name
        };
        if (game.PendingAction(target.Id))
        {
            text = "确认上次互动";
        }
        else if (target.Kind == ActorKind.Fishing && game.View.Fishing is { } line && line.TargetId == target.Id)
        {
            text = line.Caption;
        }
        return (text, () => Interact(target));
    }

    private void Watch(int milliseconds, Func<Task> refresh)
    {
        nextRefresh = Environment.TickCount64 + milliseconds;
        refreshSheet = () =>
        {
            nextRefresh = Environment.TickCount64 + milliseconds;
            return refresh();
        };
    }

    private void OpenSheet(string title)
    {
        refreshSheet = null;
        map.Spotlight = false;
        ClearChildren(content);
        sheet.Visible = true;
        content.GetParent<ScrollContainer>().ScrollVertical = 0;
        var heading = new Label { Text = title };
        heading.AddThemeFontSizeOverride("font_size", 24);
        content.AddChild(heading);
    }

    private void CloseSheet()
    {
        refreshSheet = null;
        map.Spotlight = false;
        sheet.Hide();
        ClearChildren(content);
    }

    private void Line(string text) =>
        content.AddChild(new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart });

    private void Choice(string title, Action action)
    {
        var button = new Button { Text = title, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        button.Pressed += () =>
        {
            if (!busy)
            {
                action();
            }
        };
        content.AddChild(button);
    }

    private void Bag() => Run(async () =>
    {
        var bag = await game.InventoryAsync();
        OpenSheet("随身背包");
        Choice("刷新背包", Bag);
        if (game.View.Combat != null)
        {
            Choice("查看口粮与进食", Meals);
        }
        if (bag.Inventory.CopperPickaxe)
        {
            Line("已装备铜镐");
        }
        if (bag.Inventory.Items.Count == 0)
        {
            Line("背包还是空的");
        }
        foreach (var item in bag.Inventory.Items)
        {
            Line($"{bag.ItemName(item.ItemId)}    ×  {item.Quantity}");
        }
    });
}
