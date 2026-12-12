using System.Text.Json;
using System.Text.Json.Nodes;
using TGame.Business;

namespace TGame.Client;

public sealed partial class GameSession
{
    public async Task<MailboxResult> MailAsync(MailOperation action = MailOperation.List, string mailId = "")
    {
        var data = new JsonObject { ["action"] = action.ToString().ToLowerInvariant(), ["mailId"] = mailId };
        var result = await main.CallAsync(GateOperation.Mailbox, data, stop);
        return result.Deserialize(GameJson.Default.MailboxResult) ?? throw Wire.Missing("letters");
    }

    public Task SendMailAsync(string recipient, string subject, string body) =>
        WriteAsync(main, GateOperation.Mailbox, new()
        {
            ["action"] = "send", ["recipient"] = recipient, ["subject"] = subject, ["body"] = body
        });

    public async Task ClaimWelcomeAsync()
    {
        // 第一次打开邮箱时由服务端投递。
        await MailAsync();
        await MailAsync(MailOperation.Claim, $"welcome/{Entry.BaseId}");
    }

    public async Task<ActivityPage> ActivitiesAsync(string season = "", string cursor = "")
    {
        var data = new JsonObject { ["season"] = season, ["cursor"] = cursor };
        var result = await main.CallAsync(GateOperation.Activities, data, stop);
        var page = result.Deserialize(GameJson.Default.ActivityPage);
        if (page?.Owner != Entry.BaseId || season.Length > 0 && page.Season != season)
        {
            throw Wire.Missing("season");
        }
        return page;
    }
}
