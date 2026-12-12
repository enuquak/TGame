using System.Text.Json.Nodes;
using TGame.Client.Engine;

namespace TGame.Client;

// 桌面端在同一个会话里依次处理采样和操作，切场时不再向旧连接提交输入。
public sealed partial class GameSession : IDisposable
{
    public const int SampleMilliseconds = 100;
    private readonly Uri sceneAddress;
    private readonly GateChannel main;
    private readonly CancellationToken stop;
    private GateChannel? scene;
    private long sequence;

    public Admission Entry { get; private set; } = null!;
    public SceneSnapshot View { get; private set; } = null!;
    public bool Playing => scene?.Connected == true && View != null;
    public bool InWorld => Entry.Kind == SceneSnapshot.World;

    public GameSession(string address, CancellationToken stop)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            !uri.IsLoopback && uri.Scheme != "https" ||
            uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0)
        {
            throw new InvalidDataException("请输入本机 Gate 的 HTTP 地址或服务器的 HTTPS 地址。");
        }

        this.stop = stop;
        main = new GateChannel(GateChannel.Endpoint(address, GateOperation.MainPath));
        sceneAddress = GateChannel.Endpoint(address, GateOperation.ScenePath);
    }

    private static string RequestId() => Guid.NewGuid().ToString("N");

    public async Task<Role[]> LoginAsync(string name, string password, bool register)
    {
        if (register)
        {
            await main.CallAsync(GateOperation.Register, new()
            {
                ["name"] = name, ["password"] = password, ["requestId"] = RequestId()
            }, stop);
        }

        var reply = await main.CallAsync(GateOperation.Login, new() { ["name"] = name, ["password"] = password }, stop);
        var roles = reply["roles"]?.AsArray() ?? throw Wire.Missing("roles");
        return roles.Select(Role.Read).ToArray();
    }

    public async Task<Role> CreateAsync(string name)
    {
        var reply = await main.CallAsync(GateOperation.CreateRole, new() { ["name"] = name, ["requestId"] = RequestId() }, stop);
        return Role.Read(reply);
    }

    public async Task SelectAsync(Role role)
    {
        var receipt = await main.CallAsync(GateOperation.SelectRole, new() { ["id"] = role.Id.DeepClone() }, stop);
        var entry = Admission.Read(receipt);
        if (entry.BaseId != role.Id.ToString())
        {
            throw Wire.Missing("baseId");
        }
        await AttachAsync(entry);
    }

    public async Task TravelAsync(bool yard = false, string partyCode = "", string owner = "")
    {
        if (unconfirmed?.Channel == scene)
        {
            throw new InvalidDataException("切场前请在手册中确认上一笔场景操作。");
        }
        var op = InWorld ? GateOperation.EnterDungeon : GateOperation.ExitDungeon;
        var data = new JsonObject { ["version"] = Entry.Version, ["requestId"] = RequestId() };
        if (yard)
        {
            op = GateOperation.EnterYard;
            data["owner"] = owner;
        }
        else if (partyCode.Length > 0)
        {
            data["partyCode"] = partyCode;
        }

        // Gate 在切场判定前收回旧票。明确拒绝时，先重领原场景的票再恢复采样。
        scene!.Dispose();
        JsonObject receipt;
        try
        {
            receipt = await main.CallAsync(op, data, stop);
        }
        catch (GateRejectedException error) when (error.Message is "FailedPrecondition" or "PermissionDenied" or "InvalidArgument")
        {
            var original = await main.CallAsync(GateOperation.SelectRole, new() { ["id"] = Entry.BaseId }, stop);
            var renewed = Admission.Read(original);
            if (renewed.SceneId != Entry.SceneId || renewed.Version != Entry.Version || renewed.BaseId != Entry.BaseId)
            {
                throw Wire.Missing("version");
            }
            await AttachAsync(renewed);
            throw;
        }

        var next = Admission.Read(receipt);
        if (next.BaseId != Entry.BaseId ||
            next.SoulId != Entry.SoulId ||
            next.Kind == Entry.Kind ||
            next.Version == Entry.Version ||
            next.IsYard != yard ||
            yard && next.YardOwner != (owner.Length == 0 ? Entry.BaseId : owner))
        {
            throw new InvalidDataException("切场回执与目标不匹配。");
        }
        pending.Clear();
        Farm = null;
        Yard = null;
        sequence = 0;
        await AttachAsync(next);
    }

    private async Task AttachAsync(Admission entry)
    {
        scene = new GateChannel(sceneAddress);
        var frame = await scene.CallAsync(GateOperation.Attach, new() { ["ticket"] = entry.Ticket }, stop);
        View = SceneSnapshot.Read(frame, entry) ?? throw Wire.Missing("sceneId");
        Entry = entry;
    }

    public async Task StepAsync(int dx, int dy)
    {
        var request = new JsonObject { ["afterFrame"] = View.Frame };
        var op = GateOperation.Snapshot;
        if (dx != 0 || dy != 0)
        {
            op = GateOperation.Move;
            request["dx"] = dx;
            request["dy"] = dy;
            request["sequence"] = ++sequence;
            request["version"] = Entry.Version;
        }

        var frame = await scene!.CallAsync(op, request, stop);
        var next = SceneSnapshot.Read(frame, Entry, View);
        if (next == null)
        {
            var full = await scene.CallAsync(GateOperation.Snapshot, new(), stop);
            next = SceneSnapshot.Read(full, Entry) ?? throw Wire.Missing("baseFrame");
        }
        View = next;
    }

    public void Dispose()
    {
        scene?.Dispose();
        main.Dispose();
    }
}
