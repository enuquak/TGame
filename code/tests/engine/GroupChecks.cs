using TGame;

internal static class GroupChecks
{
    public static void Run()
    {
        var counts = Enum.GetValues<ProcessType>().ToDictionary(type => type, _ => 1);
        counts[ProcessType.RouterSvr] = 2;
        var group = new ServerGroup(counts);
        counts[ProcessType.RouterSvr] = 1;
        if (group.GetStartupMinimum(ProcessType.RouterSvr) != 2 || group.GetStartupMinimum(ProcessType.BaseSvr) != 1)
        {
            throw new Exception("Startup minimums must preserve the loaded snapshot independently of caller changes.");
        }

        string[] expected = ["RouterSvr1", "RouterSvr2"];
        var routers = group.Processes.Where(process => process.Type == ProcessType.RouterSvr);
        var single = group.Processes.Single(process => process.Type == ProcessType.BaseSvr);
        if (!routers.Select(process => process.Name).SequenceEqual(expected) ||
            single.Name != "BaseSvr1" || single.ChannelId != 1)
        {
            throw new Exception("Every instance must include its number, including a single instance and instance 1.");
        }

        Console.WriteLine("PASS explicit instance numbering starts at 1 for every process type.");
    }
}
