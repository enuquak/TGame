using TGame.Server.Engine;
using TGame.Server.Logic;
using TGame.Server.Logic.Properties;

internal static class ScalarPropertyChecks
{
    private sealed class Probe(string id, BaseAttributesState properties) : PropertyEntity<BaseAttributesState>(id, properties);

    internal static async Task RunAsync()
    {
        await using var logic = new LogicThread(TestNodes.LoadConfiguration());
        logic.Start();
        var entity = new Probe("1", new BaseAttributesState(logic, BusinessPropertySchema.Create()));
        var properties = entity.Properties;
        try
        {
            properties.Score = 99;
            throw new Exception("An off-thread write was accepted.");
        }
        catch (InvalidOperationException)
        {
        }

        await logic.InvokeAsync(() =>
        {
            if (properties.HasScore || properties.Score != 0 || properties.HasPersistentChanges)
            {
                throw new Exception("A fresh scalar property has unexpected presence, default or dirtiness.");
            }

            properties.SessionNote = "临时值";
            if (properties.HasPersistentChanges)
            {
                throw new Exception("A transient scalar was marked for persistence.");
            }

            properties.Score = 0;
            var changed = properties.ChangeVersion;
            properties.Score = 0;
            if (!properties.HasScore || !properties.IsPersistentDirty(1) || properties.ChangeVersion != changed)
            {
                throw new Exception("An explicit default must be present and a repeated assignment must be inert.");
            }

            properties.Title = "测试";
            properties.ClearScore();
            if (properties.HasScore || properties.Score != 0 || properties.Title != "测试" || properties.ChangeVersion <= changed)
            {
                throw new Exception("Scalar replacement and clearing were not tracked.");
            }

            return Task.CompletedTask;
        });
    }
}
