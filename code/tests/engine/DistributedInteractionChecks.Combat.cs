using System.Net.WebSockets;
using System.Text.Json;

internal static partial class DistributedInteractionChecks
{
    internal static async Task AttackAsync(ClientWebSocket scene, string version,
        Func<ClientWebSocket, string, object, Task<JsonElement>> call, CancellationToken stop)
    {
        var initial = await call(scene, "snapshot", new { });
        var monster = initial.GetProperty("entities").EnumerateArray().Single(actor => actor.GetProperty("kind").GetString() == "monster");
        var targetId = monster.GetProperty("id").GetString();
        var previousHp = monster.GetProperty("hp").GetInt32();
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var command = new { targetId, version, requestId = Guid.NewGuid().ToString("N") };
            var hit = await call(scene, "attack", command);
            var replay = await call(scene, "attack", command);
            if (hit.GetRawText() != replay.GetRawText() || hit.GetProperty("requestId").GetString() != command.requestId)
            {
                throw new Exception("原号重试没有返回同一次攻击回执。");
            }

            if (!hit.GetProperty("hit").GetBoolean())
            {
                var reason = hit.GetProperty("reason").GetString();
                if (reason is not ("cooldown" or "out_of_range"))
                {
                    throw new Exception($"意外的攻击拒绝 {reason}。");
                }
                // 怪物按权威时钟追踪至玩家附近。
                await Task.Delay(150, stop);
                continue;
            }

            int hp = hit.GetProperty("hp").GetInt32();
            var next = await call(scene, "snapshot", new { });
            var actors = next.GetProperty("entities").EnumerateArray().Where(actor => actor.GetProperty("id").GetString() == targetId);
            if (hp >= previousHp || hp < 0)
            {
                throw new Exception("命中后的权威生命值无效。");
            }

            if (hit.GetProperty("dead").GetBoolean())
            {
                var deaths = next.GetProperty("deaths").EnumerateArray();
                if (hp != 0 || actors.Any() || !deaths.Any(id => id.GetString() == targetId))
                {
                    throw new Exception("致死回执、视野离场与死亡通知不一致。");
                }
                var story = await call(scene, "story", new { });
                var storyId = story.GetProperty("storyId").GetString();
                if (storyId != "mossling_intro" || story.GetProperty("kind").GetString() != "text")
                {
                    throw new Exception("正式击杀没有启动默认剧情。");
                }

                var choice = new { version, storyId, cursor = 0, skip = false };
                var cue = await call(scene, "storyChoice", choice);
                var retried = await call(scene, "storyChoice", choice);
                if (cue.GetProperty("cue").GetString() != "spotlight" || retried.GetRawText() != cue.GetRawText())
                {
                    throw new Exception("剧情游标重试越过了聚光步骤。");
                }
                return;
            }

            if (actors.Single().GetProperty("hp").GetInt32() != hp)
            {
                throw new Exception("回执和可见实体的生命值不一致。");
            }
            previousHp = hp;
        }
    }
}
