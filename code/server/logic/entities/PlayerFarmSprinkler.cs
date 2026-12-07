using Grpc.Core;
using TGame.Business;
using TGame.Server.Logic.Properties;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private long? SprinklerStart(int number)
    {
        var installed = properties.Sprinkler;
        return installed is not null && installed.Plots.Contains(number) ? installed.StartsAt : null;
    }

    private void InstallSprinkler(FarmOptions farm, long nextDay)
    {
        var recipe = farm.Sprinkler ?? throw FarmError(StatusCode.FailedPrecondition, "本服没有洒水器配方。");
        if (properties.HasSprinkler || Balance(recipe.BarItem) < recipe.Cost)
        {
            throw FarmError(StatusCode.FailedPrecondition, "需要足量金属锭和空闲的安装位置。");
        }
        if (nextDay > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            throw FarmError(StatusCode.OutOfRange, "已经没有下一个游戏日。");
        }

        var machine = new SavedSprinklerState(logic, schema) { StartsAt = nextDay };
        foreach (int number in recipe.Plots)
        {
            machine.Plots.Add(number);
        }
        properties.Sprinkler = machine;
        properties.Inventory[recipe.BarItem] = Balance(recipe.BarItem) - recipe.Cost;
    }

    private void AddSprinklerView(FarmResult result, ServerConfiguration config, FarmOptions farm, long day)
    {
        var recipe = farm.Sprinkler;
        var installed = properties.Sprinkler;
        if (recipe is null && installed is null)
        {
            return;
        }
        var view = new SprinklerView();
        if (recipe is not null)
        {
            view.BarName = config.Items[recipe.BarItem];
            view.Cost = recipe.Cost;
            view.Bars = Balance(recipe.BarItem);
        }
        if (installed is not null)
        {
            view.Installed = true;
            view.StartsAt = installed.StartsAt;
            view.Active = day * farm.DayMilliseconds >= installed.StartsAt;
            view.Plots.Add(installed.Plots);
        }
        else
        {
            view.Plots.Add(recipe!.Plots);
        }
        result.Sprinkler = view;
    }
}
