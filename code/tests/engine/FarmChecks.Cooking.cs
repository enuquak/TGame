using Grpc.Core;
using YamlDotNet.RepresentationModel;
using TGame;
using TGame.Business;
using TGame.Server.Engine;
using TGame.Server.Logic;

internal static partial class FarmChecks
{
    private static async Task CheckCookingAsync(TestServices services, ServerConfiguration config, Clock clock,
        FailedWrite writes, LogicThread logic, EntityManager entities, EntityDispatcher calls, PlayerService players, Player player,
        Func<FarmCommand, Task<FarmResult>> send, CancellationToken stop)
    {
        var cook = new FarmCommand { Operation = FarmOperation.Cook, RequestId = "cook", Crop = "bean_omelet", ExpectedRevision = 1 };
        await Refused(() => send(cook), StatusCode.FailedPrecondition);
        foreach (var item in new[] { "egg", "bean" })
        {
            await logic.InvokeAsync(() => player.ApplyMarketAsync(new MarketAsset
            {
                Owner = player.Id, Item = item, Receipt = item, Delta = 1
            }, stop), stop);
        }
        writes.Reject = true;
        await Refused(() => send(cook), StatusCode.Unavailable);
        var cooked = await send(cook);
        await send(cook);
        var bag = await logic.InvokeAsync(() => player.ReadInventoryAsync(player.Id, config, stop, clock), stop);
        if (bag.Items.Single(i => i.ItemId == "bean_omelet").Quantity != 1 ||
            bag.Items.Any(i => i.ItemId is "egg" or "bean" && i.Quantity != 0))
        {
            throw new Exception("料理归档重试后的材料或成品数错误。");
        }

        var locked = ConfigureFarm(node =>
        {
            var entry = (YamlMappingNode)node["meals"][cook.Crop];
            entry.Children.Add("unlockKey", "bridgekeeper_fish_soup");
        });
        var legacy = ConfigureFarm(node =>
        {
            node.Children.Remove("coop");
            node.Children.Remove("meals");
            node.Children.Remove("guide");
        });
        Task<FarmResult> ReadWith(Player owner, ServerConfiguration options) => logic.InvokeAsync(() =>
            owner.ApplyFarmAsync(new ApplyFarmCommand
            {
                BaseId = owner.Id, Command = new FarmCommand { Operation = FarmOperation.Read }
            }, options, clock, stop), stop);
        if ((await ReadWith(player, legacy)).Meals.Count != 0 || (await ReadWith(player, locked)).Meals.Single(m => m.Recipe == cook.Crop).Unlocked)
        {
            throw new Exception("旧配置或带钥匙食谱的初始状态错误。");
        }
        await logic.InvokeAsync(async () =>
        {
            player.UnlockRecipe("bridgekeeper_fish_soup");
            await player.Archive.SaveAsync(stop);
        }, stop);
        var id = player.Id;
        await entities.DestroyAsync(id, stop);
        player = await players.LoadAsync(id, stop);
        var other = await players.CreateAsync(stop);
        if (!(await ReadWith(player, locked)).Meals.Single(m => m.Recipe == cook.Crop).Unlocked || (await ReadWith(other, locked)).Meals.Single(m => m.Recipe == cook.Crop).Unlocked)
        {
            throw new Exception("食谱解锁未持久化或串入其他角色。");
        }

        await logic.InvokeAsync(async () =>
        {
            var points = new SceneSinglePoints(logic, new SceneInstances(logic, services.Ids, config.SceneSpace), entities);
            var dungeon = await points.OpenAsync(SceneKind.Dungeon, (id, instance) =>
                new SceneSinglePoint(id, instance, logic, BusinessPropertySchema.Create(), clock, config.Farm), stop);
            try
            {
                var point = (SceneSinglePoint)dungeon.Entry!;
                point.Properties.ChallengeId = services.Ids.GenId();
                point.Properties.ChallengeOwner = player.Id;
                var soul = await entities.CreateAsync(id => new PlayerSoul(id, player.Id, logic, services.Ids), stop);
                var gate = new PeerIdentity(new ServerProcess(ProcessType.GateSvr, 1).Name, 1);
                var control = new PlayerControl { SoulId = soul.Id, PlayerId = player.Id, SessionId = Guid.NewGuid().ToString("N") };
                soul.EnterScene(dungeon, PlayerControlIdentity.ControllerId(gate, control));
                var methods = new PeerRpcMethods();
                new SceneInteractions(logic, entities, calls, config).Bind(methods);
                new SceneViewService(logic, entities, clock).Bind(methods);
                var request = new UseSceneFarm
                {
                    Control = control, SceneId = dungeon.Id, Version = soul.Visit.Version, Command = new FarmCommand
                    {
                        Operation = FarmOperation.Eat, Crop = cook.Crop, ExpectedRevision = cooked.Revision, RequestId = "eat"
                    }
                };
                Task<FarmResult> Eat() => CombatChecks.Call<FarmResult>(methods, request);
                await Refused(Eat, StatusCode.FailedPrecondition);
                point.HitOwner(50);
                var hurt = (await CombatChecks.View(methods, soul)).Combat.Hp;
                writes.Reject = true;
                await Refused(Eat, StatusCode.Unavailable);
                if ((await CombatChecks.View(methods, soul)).Combat.Hp != hurt)
                {
                    throw new Exception("背包写入待确认时提前回血。");
                }
                await Eat();
                await Eat();
                var healed = (await CombatChecks.View(methods, soul)).Combat.Hp;
                var after = await player.ReadInventoryAsync(player.Id, config, stop, clock);
                if (healed != hurt + 30 || after.Items.Any(i => i.ItemId == "bean_omelet" && i.Quantity != 0))
                {
                    throw new Exception("副本生命与背包未精确结算一餐。");
                }
            }
            finally
            {
                await points.CloseAsync(dungeon);
            }
        }, stop);
    }
}
