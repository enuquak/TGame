using System.Text.Json.Serialization;
using TGame.Business;

namespace TGame.Client;

// Protobuf 集合只有 getter，Gate 的聊天序号使用十进制字符串。
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    NumberHandling = JsonNumberHandling.AllowReadingFromString, UseStringEnumConverter = true)]
[JsonSerializable(typeof(LandView))]
[JsonSerializable(typeof(FriendResult))]
[JsonSerializable(typeof(ChatPage))]
[JsonSerializable(typeof(MarketResult))]
[JsonSerializable(typeof(GuildResult))]
[JsonSerializable(typeof(MailboxResult))]
[JsonSerializable(typeof(ActivityPage))]
[JsonSerializable(typeof(GuideGiftResult))]
[JsonSerializable(typeof(FairResult))]
[JsonSerializable(typeof(DockResult))]
[JsonSerializable(typeof(PlayerInventoryView))]
[JsonSerializable(typeof(QuestSnapshot))]
[JsonSerializable(typeof(StoryFrame))]
internal partial class GameJson : JsonSerializerContext;
