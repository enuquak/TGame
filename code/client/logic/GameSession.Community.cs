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

    public async Task<ChatPage> ReadChatAsync(string recipient = "", ChatPage? previous = null)
    {
        var data = ChatCommand(recipient);
        data["action"] = "list";
        if (previous != null)
        {
            data["scope"] = previous.Scope;
            data["after"] = previous.NextCursor;
        }
        var result = await main.CallAsync(GateOperation.Chat, data, stop);
        return result.Deserialize(GameJson.Default.ChatPage) ?? throw Wire.Missing("messages");
    }

    public async Task SendChatAsync(string recipient, string scope, string text)
    {
        var id = RequestId();
        var data = ChatCommand(recipient);
        data["action"] = "send";
        data["requestId"] = id;
        data["scope"] = scope;
        data["text"] = text;
        var result = await main.CallAsync(GateOperation.Chat, data, stop);
        if (Wire.Text(result, "scope") != scope || Wire.Text(result["messages"]?[0], "id") != $"{Entry.BaseId}/{id}")
        {
            throw new InvalidDataException("聊天回执与本次发送不符。");
        }
    }

    private static JsonObject ChatCommand(string recipient)
    {
        var channel = recipient.Length == 0 ? ChatChannel.Scene : ChatChannel.Private;
        return new JsonObject { ["channel"] = channel.ToString().ToLowerInvariant(), ["recipient"] = recipient };
    }
}
