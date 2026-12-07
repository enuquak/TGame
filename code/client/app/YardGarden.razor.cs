using Microsoft.AspNetCore.Components;

namespace TGame.Client;

public partial class YardGarden
{
    [Parameter] public SceneEntity? Self { get; set; }
    [Parameter] public (int X, int Y) Facing { get; set; }

    private string? hint;
    private bool Locked => busy || pending is not null;
    private static string Flag(bool? value) => value == true ? "true" : "false";
    private static string SoilState(FarmPlot? plot) => plot switch
    {
        null => "loading", { Crop: "" } => "empty", { Ready: true } => "ready", _ => "growing"
    };

    private static string CellStyle(Admission.MapPoint cell) =>
        FormattableString.Invariant($"--x:{cell.X};--y:{cell.Y}");

    private string FenceStyle
    {
        get
        {
            var cells = Entry.YardPlots.Append(Entry.GatePoint!);
            return FormattableString.Invariant($"--west:{cells.Min(p => p.X) - 2L};--east:{cells.Max(p => p.X) + 2L};--north:{cells.Max(p => p.Y) + 1L}");
        }
    }

    private static string Describe(int number, FarmPlot? plot, FarmCrop? crop)
    {
        var plant = crop?.ProduceName ?? "空地";
        var growth = plot?.Ready == true ? "成熟" : "";
        return $"{number} 号田 · {growth}{plant} · {(plot?.Watered == true ? "湿润" : "干燥")}";
    }

    private double Distance(int number)
    {
        var cell = Entry.YardPlots[number - 1];
        double dx = cell.X - Self!.X;
        double dy = cell.Y - Self.Y;
        return dx * dx + dy * dy;
    }

    // 先找角色面朝的田，再考虑脚下；相邻的多块田不会因登记顺序而抢走 E。
    private int? FacingPlot
    {
        get
        {
            if (Self is null)
            {
                return null;
            }
            int? target = null;
            int? underfoot = null;
            double nearest = (double)Entry.InteractionRadius * Entry.InteractionRadius;
            for (int i = 0; i < Entry.YardPlots.Count; i++)
            {
                var cell = Entry.YardPlots[i];
                double dx = cell.X - Self.X;
                double dy = cell.Y - Self.Y;
                double distance = dx * dx + dy * dy;
                if (distance == 0)
                {
                    underfoot = i + 1;
                }
                else if (distance <= nearest && dx * Facing.Y == dy * Facing.X && dx * Facing.X + dy * Facing.Y > 0)
                {
                    nearest = distance;
                    target = i + 1;
                }
            }
            return target ?? underfoot;
        }
    }

    private string? ActionFor(int number) => view?.Plots.FirstOrDefault(p => p.Number == number) switch
    {
        { Ready: true } => "harvest",
        { Crop: "" } => "plant",
        { Watered: false } => "water",
        _ => null
    };

    private static string Verb(string? action) => action switch
    {
        "plant" => "播种", "water" => "浇水", "harvest" => "收成", _ => "查看"
    };

    private bool FacingGate => Entry.GatePoint is { } gate && Self is { } self &&
        ((self.X + Facing.X == gate.X && self.Y + Facing.Y == gate.Y) ||
         (self.X == gate.X && self.Y == gate.Y && Facing == (0, -1)));

    internal string NearbyLabel => FacingPlot is { } n ? $"{Verb(ActionFor(n))} · {n} 号田" :
        FacingGate ? "出院门" : "面向田地或院门";

    internal async Task<bool> InteractAsync()
    {
        if (FacingPlot is not { } n)
        {
            if (FacingGate)
            {
                return false;
            }
            hint = "请走近田地，面向它再按 E。";
            StateHasChanged();
            return true;
        }
        await TendAsync(n);
        StateHasChanged();
        return true;
    }

    private async Task TendAsync(int number)
    {
        if (!Open || Self is null || Locked)
        {
            return;
        }
        if (Distance(number) > (double)Entry.InteractionRadius * Entry.InteractionRadius)
        {
            hint = $"请走近 {number} 号田再操作。";
            return;
        }
        plotNumber = number;
        var action = ActionFor(number);
        if (action is null || (action == "plant" && view?.Crops.Any(c => c.Id == cropId && c.Seeds > 0) != true))
        {
            hint = action == "plant" ? "种袋里没有这种种子。" : "田地已经湿润，等下一次生长。";
            return;
        }
        hint = null;
        await SendAsync(action);
    }
}
