using TGame.Business;

namespace TGame.Server.Logic;

public sealed partial class Player
{
    private const string BridgeWorld = "MainWorld";
    private const string BridgeGuide = "guide";
    private const string BridgeShoal = "shoal";
    private const string BridgeFish = "fish";
    private const string BridgeDungeon = "FirstDungeon";

    private enum BridgeStage { Meet = 1, Gather = 2, HandIn = 3, Clear = 4, Return = 5, Complete = 6 }

    private static bool HasBridgeChapter(ServerConfiguration config) =>
        config.MainScene is { Name: BridgeWorld } world &&
        world.Spawns.Any(s => s.Kind == SpawnKind.Npc && s.Key == BridgeGuide) &&
        world.Spawns.Any(s => s.Kind == SpawnKind.Fish && s.Key == BridgeShoal && s.ItemId == BridgeFish) &&
        config.Encounters.ContainsKey(BridgeDungeon);

    private BridgeStage CurrentBridgeStage()
    {
        if (properties.HasBridgeStage)
        {
            return (BridgeStage)properties.BridgeStage;
        }

        // 旧委托的两步分别对应首次谈话和采鱼，交鱼仍须实际扣包。
        if (properties.Quests.TryGetValue("meet_guide", out var legacy))
        {
            if (legacy.Completed)
            {
                return BridgeStage.HandIn;
            }
            if (legacy.StepIndex > 0 || legacy.Count > 0)
            {
                return BridgeStage.Gather;
            }
        }
        return BridgeStage.Meet;
    }

    private BridgeChapter ReadBridge(string sceneKey)
    {
        properties.Inventory.TryGetValue(BridgeFish, out var fish);
        var stage = CurrentBridgeStage();
        var (objective, target) = stage switch
        {
            BridgeStage.Meet => ("去桥边与守桥人交谈", "guide"),
            BridgeStage.Gather => ("在河湾采一条银鳞鱼", "fish"),
            BridgeStage.HandIn when fish < 1 => ("鱼已不在背包里，去河湾补采一条", "fish"),
            BridgeStage.HandIn => ("将一条银鳞鱼交给守桥人", "guide"),
            BridgeStage.Clear when sceneKey == BridgeDungeon => ("清除暗泉最后一波怪物", "boss"),
            BridgeStage.Clear => ("进入暗泉副本", "entrance"),
            BridgeStage.Return => ("返回桥边，告诉守桥人暗泉已清", "return"),
            BridgeStage.Complete => ("桥灯已点亮", "none"),
            _ => throw new InvalidDataException("无效的守桥人章节进度。")
        };
        return new BridgeChapter
        {
            Objective = objective, Target = target, LampLit = stage == BridgeStage.Complete,
            World = BridgeWorld, GuideSpawn = BridgeGuide, FishSpawn = BridgeShoal
        };
    }

    private string AdvanceBridge(QuestEventSource source, string target, string sceneKey)
    {
        var stage = CurrentBridgeStage();
        var dialogue = string.Empty;
        if (source == QuestEventSource.Talk && target == BridgeGuide && sceneKey == BridgeWorld)
        {
            switch (stage)
            {
                case BridgeStage.Meet:
                    stage = BridgeStage.Gather;
                    dialogue = "桥灯的灯芯受了潮。去河湾采一条银鳞鱼给我吧。";
                    break;
                case BridgeStage.Gather:
                    dialogue = "去河湾的浅滩看看，银鳞鱼群就在那儿。带一条回来就够了。";
                    break;
                case BridgeStage.HandIn:
                    if (properties.Inventory.TryGetValue(BridgeFish, out var fish) && fish > 0)
                    {
                        properties.Inventory[BridgeFish] = fish - 1;
                        stage = BridgeStage.Clear;
                        dialogue = "鱼收到了。沿小路进暗泉，清掉最后一波怪物再回来。";
                    }
                    else
                    {
                        dialogue = "你身上还没有鱼，再去河湾采一条吧。";
                    }
                    break;
                case BridgeStage.Clear:
                    dialogue = "鱼已经收好了。沿小路进暗泉，清掉最后一波怪物，再回来找我。";
                    break;
                case BridgeStage.Return:
                    stage = BridgeStage.Complete;
                    dialogue = "暗泉终于安静了。来，我们一起点亮桥灯。";
                    break;
                case BridgeStage.Complete:
                    dialogue = "看，桥灯还亮着。多亏你，过桥的人夜里也能看清路了。";
                    break;
            }
        }
        else if (stage == BridgeStage.Gather && source == QuestEventSource.Gather && target == BridgeFish)
        {
            stage = BridgeStage.HandIn;
        }
        else if (stage == BridgeStage.Clear && source == QuestEventSource.DungeonCleared && target == BridgeDungeon)
        {
            stage = BridgeStage.Return;
        }

        // 首次事件固定迁移结果，之后普通任务可独立推进。
        if (!properties.HasBridgeStage || properties.BridgeStage != (int)stage)
        {
            properties.BridgeStage = (int)stage;
        }
        return dialogue;
    }
}
