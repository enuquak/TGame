using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace TGame.Client;

public partial class SceneView
{
    private const int MaxTransientPollFailures = 20;
    private const string ScenePath = "/play/scene";
    private static readonly TimeSpan InputInterval = TimeSpan.FromMilliseconds(100);
    private readonly CancellationTokenSource lifetime = new();
    private Admission activeEntry = default!;
    private GateChannel? scene;
    private PlayerPanels? panels;
    private ChatPanel? chatPanel;
    private SceneSnapshot? snapshot;
    private IJSInProcessObjectReference? keyboard;
    private long sequence;
    private Task polling = Task.CompletedTask;
    private string? sceneError;
    private string? travelError;
    private string invitation = "";
    private (string Op, string Id, string? Owner, string? PartyCode)? pendingTravel;
    private YardGarden? yardGarden;
    private (int X, int Y) facing = (0, 1);
    private bool transferring;

    [Parameter, EditorRequired] public Admission Entry { get; set; } = default!;
    [Parameter, EditorRequired] public GateChannel Main { get; set; } = default!;
    [Parameter] public EventCallback OnLeave { get; set; }

    private bool CanTravel => keyboard is not null && !transferring && !retryingWave && pendingTravel is null;
    private bool InWorld => activeEntry.Kind == SceneSnapshot.World;
    private bool CanLeaveGuestYard => activeEntry.IsYardGuest && sceneError is not null && Main.Connected && !transferring && pendingTravel is null;
    private string SceneTitle => activeEntry switch
    {
        { IsYardGuest: true } => "好友的小院",
        { IsYard: true } => "农家小院",
        _ => snapshot?.Name ?? activeEntry.Name
    };
    private string SceneLabel => TerrainClass switch { "yard" => "河湾小院", "world" => "主场景", _ => "副本" };
    private string TerrainClass => activeEntry.IsYard ? "yard" : activeEntry.Kind.ToLowerInvariant();
    private string PortalLabel => TerrainClass switch { "yard" => "院门", "world" => "副本入口", _ => "返回出口" };
    private string TravelLabel => InWorld ? "入口 · 进入副本" : "出口 · 返回主场景";
    private double CameraX => Math.Round((snapshot?.Self.X ?? 0) / 6) * 6;
    private double CameraY => Math.Round((snapshot?.Self.Y ?? 0) / 4) * 4;
    private string TerrainStyle => FormattableString.Invariant($"--camera-x:{-CameraX};--camera-y:{CameraY}");
    private static string Coord(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private string ActorStyle(SceneEntity entity) => MapStyle(entity.X, entity.Y);

    private string MapStyle(double x, double y) => FormattableString.Invariant(
        $"--offset-x:{x - CameraX};--offset-y:{CameraY - y}");

    private static bool IsPortal(SceneEntity entity) => entity.Kind.ToLowerInvariant() is
        "portal" or "entrance" or "exit" or "dungeonentrance" or "dungeonexit";

    private static string Sprite(SceneEntity entity, bool self)
    {
        if (self)
        {
            return "ranger.png";
        }

        return entity.Kind.ToLowerInvariant() switch
        {
            "player" => "traveler.png",
            "npc" => "keeper.png",
            "monster" => "beast.png",
            "tree" => "pine.png",
            "grass" => "reeds.png",
            "fish" or FishingKind => "shoal.png",
            "landmark" => "arch.png",
            _ => "relic.png"
        };
    }

    protected override Task OnInitializedAsync()
    {
        activeEntry = Entry;
        RestorePendingReel();
        return ConnectAsync();
    }

    private async Task RetryAsync()
    {
        if (sceneError is null || transferring)
        {
            return;
        }

        sceneError = null;
        await polling;
        await ConnectAsync(renewTicket: true);
    }

    private Task EnterYardAsync(Admission source)
    {
        if (!CanUseNearby || source != activeEntry)
        {
            return Task.CompletedTask;
        }
        if (!NearFarm)
        {
            actionMessage = "请走近菜圃再进小院。";
            return Task.CompletedTask;
        }
        return TravelAsync(source, "enterYard");
    }

    private Task VisitYardAsync(Admission source, string owner)
    {
        if (source != activeEntry || !InWorld || !CanTravel || owner == source.BaseId)
        {
            return Task.CompletedTask;
        }
        return TravelAsync(source, "enterYard", owner);
    }

    private async Task TravelAsync(Admission source, string? operation = null, string? owner = null, string? partyCode = null)
    {
        if (transferring ||
            source != activeEntry ||
            (!CanTravel && !CanLeaveGuestYard && pendingTravel is null) ||
            lifetime.IsCancellationRequested)
        {
            return;
        }

        if (source.IsYard && !source.IsYardGuest && pendingTravel is null && source.GatePoint is { } gate && snapshot is { } yard &&
            DistanceSquared(yard.Self, gate.X, gate.Y) > (double)source.InteractionRadius * source.InteractionRadius)
        {
            actionMessage = "请走近院门再回主场景。";
            return;
        }
        transferring = true;
        travelError = null;
        pendingTravel ??= (operation ?? (InWorld ? "enterDungeon" : "exitDungeon"), Guid.NewGuid().ToString("N"), owner, partyCode);
        var (op, id, targetOwner, code) = pendingTravel.Value;
        StopInput();
        await polling;
        try
        {
            var body = new JsonObject { ["requestId"] = id, ["version"] = source.Version };
            if (targetOwner is not null)
            {
                body["owner"] = targetOwner;
            }
            if (code != null)
            {
                body["partyCode"] = code;
            }
            var reply = await Main.CallAsync(op, body, lifetime.Token);
            var next = Admission.Read(reply);
            var expectedKind = InWorld ? SceneSnapshot.Dungeon : SceneSnapshot.World;
            var wrongYard = op == "enterYard" && next.YardOwner != (targetOwner ?? source.BaseId);
            if (next.BaseId != source.BaseId ||
                next.SoulId != source.SoulId ||
                next.Version == source.Version ||
                next.Kind != expectedKind ||
                next.IsYard != (op == "enterYard") ||
                wrongYard)
            {
                throw new InvalidDataException("切场回执与目标不匹配。");
            }

            chapter = null;
            activeEntry = next;
            invitation = "";
            ClearActions();
            facing = (0, 1);
            pendingTravel = null;
            Console.WriteLine($"Gate 已确认切场 scene={next.SceneId} version={next.Version}");
        }
        catch (GateRejectedException ex) when (ex.Message is "InvalidArgument" or "FailedPrecondition" or "PermissionDenied")
        {
            // Gate 仅在这三种拒绝下解除待确认切场，其余状态仍须按原目标和请求号重试。
            travelError = ex.Message;
            if (code != null)
            {
                travelError = "无法加入，请确认邀请码有效、队长在场且队伍未满。";
            }
            else if (targetOwner is not null && ex.Message == "PermissionDenied")
            {
                travelError = "无法拜访这座小院，请刷新好友列表确认关系。";
            }
            pendingTravel = null;
            await ConnectAsync(renewTicket: true);
            return;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (IsSceneError(ex))
        {
            snapshot = null;
            travelError = $"切场结果待确认。{ex.Message}";
            return;
        }
        finally
        {
            transferring = false;
        }

        await ConnectAsync();
    }

    private async Task ConnectAsync(bool renewTicket = false)
    {
        sceneError = null;
        snapshot = null;
        StateHasChanged();
        try
        {
            var ticket = activeEntry.Ticket;
            if (renewTicket)
            {
                // Gate 在切场判定前收回旧票。重选当前角色只重领票据，不能把别的场次接到本页。
                var receipt = await Main.CallAsync("selectRole", new() { ["id"] = activeEntry.BaseId }, lifetime.Token);
                var next = Admission.Read(receipt);
                if (next.BaseId != activeEntry.BaseId ||
                    next.SoulId != activeEntry.SoulId ||
                    next.Version != activeEntry.Version ||
                    next.SceneId != activeEntry.SceneId ||
                    next.Kind != activeEntry.Kind ||
                    next.YardOwner != activeEntry.YardOwner)
                {
                    throw new InvalidDataException("重新取得的票据与当前角色或场景不符。");
                }
                ticket = next.Ticket;
            }

            scene?.Dispose();
            scene = new GateChannel(GateChannel.Endpoint(Navigation.Uri, ScenePath));
            var data = await scene.CallAsync("attach", new() { ["ticket"] = ticket }, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            snapshot = SceneSnapshot.Read(data, activeEntry) ?? throw new InvalidDataException("场景首帧与入场回执不匹配。");
            Console.WriteLine($"Gate 场景已连接 scene={snapshot.SceneId} version={snapshot.Version} self={snapshot.Self.Id} x={Coord(snapshot.Self.X)} y={Coord(snapshot.Self.Y)}");
            if (!activeEntry.IsYard)
            {
                await ReadStoryAsync(activeEntry);
            }
            lifetime.Token.ThrowIfCancellationRequested();
            inputOwner ??= DotNetObjectReference.Create(this);
            keyboard = ((IJSInProcessRuntime)JS).Invoke<IJSInProcessObjectReference>(
                "tgameKeyboard", inputOwner, activeEntry.Version);
            polling = PollAsync(activeEntry);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsSceneError(ex))
        {
            sceneError = ex.Message;
        }
    }

    private async Task PollAsync(Admission source)
    {
        int transientFailures = 0;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await Task.Delay(InputInterval, lifetime.Token);
                if (keyboard is null)
                {
                    return;
                }

                if (retryingWave)
                {
                    continue;
                }

                var direction = Down ? 0 : keyboard.Invoke<int>("read");
                JsonObject data;
                try
                {
                    data = await ReadFrameAsync(direction);
                }
                catch (GateRejectedException ex) when (
                    ex.Message is ("Unavailable" or "Aborted") &&
                    transientFailures < MaxTransientPollFailures &&
                    source == activeEntry && keyboard is not null && !transferring && pendingTravel is null &&
                    Main.Connected && scene?.Connected == true && !lifetime.IsCancellationRequested)
                {
                    // 切块时本帧可能被拒，下一拍重新读取按键，移动使用新序号。
                    transientFailures++;
                    continue;
                }
                if (keyboard is null || source != activeEntry)
                {
                    return;
                }

                var next = SceneSnapshot.Read(data, source, snapshot);
                if (next is not null)
                {
                    transientFailures = 0;
                    var cleared = !snapshot!.EncounterCompleted && next.EncounterCompleted;
                    ObserveFrame(snapshot, next);

                    snapshot = next;
                    if (!NearFarm)
                    {
                        farmOpen = false;
                    }
                    if (!NearDock)
                    {
                        dockOpen = false;
                    }
                    if (Selected is null)
                    {
                        selectedId = null;
                    }
                    await RefreshWorldOverlayAsync(source);
                    StateHasChanged();
                    // 通关回执可能稍晚于清波快照到达 Base，等章节走到返程再停止核对。
                    var waitingForClear = next.EncounterCompleted && chapter?.Target == "boss" && Environment.TickCount64 >= nextClearRefresh;
                    if ((cleared || waitingForClear) && panels is not null)
                    {
                        nextClearRefresh = Environment.TickCount64 + 1500;
                        await panels.RefreshQuestsAsync();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsSceneError(ex))
        {
            if (keyboard is not null && !lifetime.IsCancellationRequested)
            {
                StopInput();
                sceneError = ex.Message;
                StateHasChanged();
            }
        }
    }

    private Task<JsonObject> ReadFrameAsync(int direction)
    {
        if (direction == 0)
        {
            return scene!.CallAsync("snapshot", new() { ["afterFrame"] = snapshot!.Frame }, lifetime.Token);
        }

        var (dx, dy) = direction switch
        {
            1 => (0, 1),
            2 => (-1, 0),
            3 => (0, -1),
            4 => (1, 0),
            _ => throw new InvalidOperationException("未知的移动方向。")
        };
        facing = (dx, dy);
        return scene!.CallAsync("move", new()
        {
            ["dx"] = dx,
            ["dy"] = dy,
            ["sequence"] = ++sequence,
            ["afterFrame"] = snapshot!.Frame,
            ["version"] = activeEntry.Version
        }, lifetime.Token);
    }

    private void StopInput()
    {
        farmOpen = false;
        dockOpen = false;
        SetWorldOverlay(false);
        ClearPerformance();
        keyboard?.InvokeVoid("stop");
        keyboard?.Dispose();
        keyboard = null;
    }

    private static bool IsSceneError(Exception ex) => ex is IOException or InvalidDataException or
        WebSocketException or GateRejectedException or InvalidOperationException or JsonException or FormatException;

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        StopInput();
        await polling;
        scene?.Dispose();
        inputOwner?.Dispose();
        lifetime.Dispose();
    }
}
