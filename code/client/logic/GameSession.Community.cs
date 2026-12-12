using System.Text.Json;
using System.Text.Json.Nodes;
using TGame.Business;

namespace TGame.Client;

public sealed partial class GameSession
{
    public Task<FriendResult> FriendsAsync(string cursor = "") =>
        FriendsAsync(FriendOperation.List, new() { ["cursor"] = cursor });

    public async Task<FriendEntry> ApplyAsync(string otherId)
    {
        var inspected = await FriendsAsync(FriendOperation.Inspect, new() { ["otherId"] = otherId });
        var entry = inspected.Entries.Single();
        if (entry.Status is FriendStatus.Accepted or FriendStatus.Pending)
        {
            return entry;
        }
        var reply = await FriendsAsync(FriendOperation.Apply, new()
        {
            ["otherId"] = otherId, ["applyToken"] = entry.ApplyToken
        });
        return reply.Entries.Single();
    }

    public Task<FriendResult> RespondAsync(FriendEntry entry, FriendOperation operation) =>
        FriendsAsync(operation, new() { ["otherId"] = entry.OtherId, ["applicationId"] = entry.ApplicationId });

    private async Task<FriendResult> FriendsAsync(FriendOperation operation, JsonObject data)
    {
        data["action"] = operation.ToString().ToLowerInvariant();
        var result = await main.CallAsync(GateOperation.Friends, data, stop);
        return result.Deserialize(GameJson.Default.FriendResult) ?? throw Wire.Missing("entries");
    }

    public async Task<GuildResult> GuildAsync(GuildOperation operation = GuildOperation.Mine,
        string guildId = "", string name = "", string target = "", string notice = "")
    {
        var data = new JsonObject
        {
            ["action"] = JsonNamingPolicy.CamelCase.ConvertName(operation.ToString()),
            ["guildId"] = guildId, ["name"] = name, ["target"] = target, ["notice"] = notice
        };
        var result = operation is GuildOperation.Mine or GuildOperation.Find
            ? await main.CallAsync(GateOperation.Guild, data, stop)
            : await WriteAsync(main, GateOperation.Guild, data);
        return result.Deserialize(GameJson.Default.GuildResult) ?? throw Wire.Missing("guildId");
    }

    public async Task<ChatPage> ReadChatAsync(ChatChannel channel, string recipient = "", ChatPage? previous = null)
    {
        var data = ChatCommand(channel, recipient);
        data["action"] = "list";
        if (previous != null)
        {
            data["scope"] = previous.Scope;
            data["after"] = previous.NextCursor;
        }
        var result = await main.CallAsync(GateOperation.Chat, data, stop);
        var page = result.Deserialize(GameJson.Default.ChatPage) ?? throw Wire.Missing("messages");
        if (page.Scope.Length == 0 || previous != null && page.Scope != previous.Scope)
        {
            throw Wire.Missing("scope");
        }
        return page;
    }

    public async Task SendChatAsync(ChatChannel channel, string recipient, string scope, string text)
    {
        var data = ChatCommand(channel, recipient);
        data["action"] = "send";
        data["scope"] = scope;
        data["text"] = text;
        var result = await WriteAsync(main, GateOperation.Chat, data);
        var id = Wire.Text(data, "requestId");
        if (Wire.Text(result, "scope") != scope || Wire.Text(result["messages"]?[0], "id") != $"{Entry.BaseId}/{id}")
        {
            throw new InvalidDataException("聊天回执与本次发送不符。");
        }
    }

    private static JsonObject ChatCommand(ChatChannel channel, string recipient)
    {
        return new JsonObject { ["channel"] = channel.ToString().ToLowerInvariant(), ["recipient"] = recipient };
    }
}
