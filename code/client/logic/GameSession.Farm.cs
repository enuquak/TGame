using System.Text.Json;
using System.Text.Json.Nodes;
using TGame.Business;

namespace TGame.Client;

public sealed partial class GameSession
{
    public FarmLand? Farm { get; private set; }
    public LandView? Yard { get; private set; }

    private long farmReceivedAt;
    public long FarmNow => Farm!.ServerNow + (Environment.TickCount64 - farmReceivedAt);

    public async Task FarmAsync(FarmOperation action = FarmOperation.Read, int plot = 0, string crop = "", int quantity = 1)
    {
        var data = new JsonObject
        {
            ["version"] = Entry.Version,
            ["action"] = action switch
            {
                FarmOperation.JarStart => "put-jar",
                FarmOperation.JarCollect => "collect-jar",
                FarmOperation.JarShip => "ship-jar",
                _ => JsonNamingPolicy.KebabCaseLower.ConvertName(action.ToString())
            }
        };
        bool read = action is FarmOperation.Read or FarmOperation.ReadMeals;
        if (!read)
        {
            data["expectedRevision"] = Farm!.Revision;
            data["plot"] = plot;
            data["crop"] = crop;
            if (action is FarmOperation.Buy or FarmOperation.Ship or FarmOperation.JarShip)
            {
                data["quantity"] = quantity;
            }
        }

        var result = read
            ? await scene!.CallAsync(GateOperation.Farm, data, stop)
            : await WriteAsync(scene!, GateOperation.Farm, data);
        FarmLand? farm = Entry.IsYardGuest
            ? result.Deserialize(FarmJson.Default.GuestFarmView)
            : result.Deserialize(FarmJson.Default.FarmView);
        if (farm == null ||
            farm.BaseId != (Entry.YardOwner ?? Entry.BaseId) ||
            farm.SceneId != Entry.SceneId ||
            farm.Version != Entry.Version)
        {
            throw new InvalidDataException("菜圃与当前场景不符。");
        }
        Farm = farm;
        farmReceivedAt = Environment.TickCount64;
    }

    public async Task LandAsync(LandAction action = LandAction.Inspect, int x = 0, int y = 0,
        string crop = "", string member = "")
    {
        var data = new JsonObject
        {
            ["version"] = Entry.Version, ["action"] = action.ToString(), ["x"] = x, ["y"] = y,
            ["revision"] = Yard?.Revision ?? 0, ["crop"] = crop, ["member"] = member
        };
        JsonObject result;
        if (action == LandAction.Inspect)
        {
            data["requestId"] = RequestId();
            result = await scene!.CallAsync(GateOperation.Land, data, stop);
        }
        else
        {
            result = await WriteAsync(scene!, GateOperation.Land, data);
        }
        if (Wire.Text(result, "owner") != Entry.YardOwner)
        {
            throw Wire.Missing("owner");
        }
        Yard = result.Deserialize(GameJson.Default.LandView) ?? throw Wire.Missing("tiles");
    }
}
