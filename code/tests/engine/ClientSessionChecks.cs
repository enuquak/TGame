using TGame.Business;
using TGame.Client;

internal static class ClientSessionChecks
{
    internal static Task RunAsync(TestServices services, CancellationToken stop) =>
        DistributedGateChecks.RunAsync(services, stop, scenario: address => CheckAsync(address, stop));

    private static async Task EnterAsync(GameSession session, string name)
    {
        await session.LoginAsync(name, Guid.NewGuid().ToString("N"), register: true);
        var role = await session.CreateAsync(name);
        await session.SelectAsync(role);
    }

    internal static async Task TownAsync(Uri address, CancellationToken stop)
    {
        using var host = new GameSession(address.AbsoluteUri, stop);
        using var guest = new GameSession(address.AbsoluteUri, stop);
        await EnterAsync(host, "TownHost");
        await EnterAsync(guest, "TownGuest");
        await host.GuildAsync(GuildOperation.Create, name: "溪谷");
        var guild = await host.GuildAsync();
        var found = await guest.GuildAsync(GuildOperation.Find, name: guild.Name);
        await guest.GuildAsync(GuildOperation.Join, found.GuildId);
        await host.GuildAsync(GuildOperation.BuildHall, guild.GuildId);
        await guest.GuildAsync(GuildOperation.BuildHall, guild.GuildId);
        await host.GuildAsync(GuildOperation.PostNotice, guild.GuildId, notice: "来河边");
        var channel = await guest.ReadChatAsync(ChatChannel.Guild);
        await guest.SendChatAsync(ChatChannel.Guild, "", channel.Scope, "出发");
        if ((await guest.GuildAsync()).Hall.Notice != "来河边" ||
            (await host.ReadChatAsync(ChatChannel.Guild)).Messages.Single().Text != "出发")
        {
            throw new Exception("公会公告或频道消息未同步。");
        }

        await host.SendMailAsync(guest.Entry.BaseId, "农事", "种子备好了");
        var letter = (await guest.MailAsync()).Letters.Single(row => row.Sender == host.Entry.BaseId);
        await guest.MailAsync(MailOperation.Read, letter.Id);
        await guest.MailAsync(MailOperation.Delete, letter.Id);
        await guest.ClaimWelcomeAsync();
        var activity = await guest.ActivitiesAsync();
        if (activity.Seasons.Count == 0 || (await guest.MailAsync()).Letters.Any(row => row.Id == letter.Id))
        {
            throw new Exception("活动或信箱回执缺失。");
        }

        await GoToFarmAsync(host, stop);
        await host.FarmAsync();
        await host.FarmAsync(FarmOperation.Claim);
        var market = await guest.MarketAsync();
        var stock = (await host.InventoryAsync()).Inventory.Items.First(row => row.ItemId != market.Currency);
        var initial = await guest.InventoryAsync();
        var sale = await host.MarketAsync(MarketAction.List, item: stock.ItemId, quantity: 1, price: 2);
        var order = (await guest.MarketAsync()).Orders.Single(row => row.Id == sale.Orders.Single().Id);
        var bought = await guest.MarketAsync(MarketAction.Buy, orderId: order.Id);
        var wanted = await host.MarketAsync(MarketAction.Request, item: stock.ItemId, quantity: 1, price: 1);
        var supplied = await guest.MarketAsync(MarketAction.Supply, orderId: wanted.Orders.Single().Id);
        if (bought.Orders.Single().Stage != MarketStage.Sold || supplied.Orders.Single().Stage != MarketStage.Sold)
        {
            throw new Exception("出售或求购未完成结算。");
        }

        var listing = await host.MarketAsync(MarketAction.List, item: stock.ItemId, quantity: 1, price: 2);
        var cancel = await host.MarketAsync(MarketAction.Cancel, orderId: listing.Orders.Single().Id);
        var final = await guest.InventoryAsync();
        if (cancel.Orders.Single().Stage != MarketStage.Cancelled ||
            (await host.InventoryAsync()).Stock(stock.ItemId) != stock.Quantity ||
            final.Stock(stock.ItemId) != initial.Stock(stock.ItemId) ||
            final.Stock(market.Currency) != initial.Stock(market.Currency) - 1)
        {
            throw new Exception("成交、反向交货和撤单后背包未对账。");
        }

        await host.GuildAsync(GuildOperation.Transfer, guild.GuildId, target: guest.Entry.BaseId);
        await guest.GuildAsync(GuildOperation.Remove, guild.GuildId, target: host.Entry.BaseId);
        await guest.GuildAsync(GuildOperation.Leave, guild.GuildId);
        if ((await host.GuildAsync()).GuildId.Length > 0)
        {
            throw new Exception("被移除后仍有公会归属。");
        }
    }

    internal static async Task CommunityAsync(Uri address, CancellationToken stop)
    {
        using var host = new GameSession(address.AbsoluteUri, stop);
        using var guest = new GameSession(address.AbsoluteUri, stop);
        await EnterAsync(host, "GardenHost");
        await EnterAsync(guest, "GardenGuest");
        var ownerId = host.Entry.BaseId;
        var guestId = guest.Entry.BaseId;
        await guest.ApplyAsync(ownerId);
        var request = (await host.FriendsAsync()).Entries.Single();
        await host.RespondAsync(request, FriendOperation.Accept);
        var chat = await guest.ReadChatAsync(ChatChannel.Private, ownerId);
        await guest.SendChatAsync(ChatChannel.Private, ownerId, chat.Scope, "去浇水");
        var message = (await host.ReadChatAsync(ChatChannel.Private, guestId)).Messages.Single();
        if (message.Text != "去浇水" || message.Sender != guestId)
        {
            throw new Exception("私聊回执不符。");
        }

        await GoToFarmAsync(host, stop);
        await host.TravelAsync(yard: true);
        await guest.TravelAsync(yard: true, owner: ownerId);
        await guest.LandAsync();
        if (guest.Yard!.CanWork || guest.Yard.Crops.Count != 0)
        {
            throw new Exception("普通访客不应获得公仓权限。");
        }
        await host.LandAsync();
        await host.LandAsync(LandAction.AddMember, member: guestId);
        await guest.LandAsync();
        await guest.LandAsync(LandAction.Till, 1, 0);
        await host.LandAsync();
        if (host.Yard!.Tiles.Single().Ground != Ground.Soil || guest.View.SceneId != host.View.SceneId)
        {
            throw new Exception("院主没有看到帮工开垦的土地。");
        }
        await host.LandAsync(LandAction.RemoveMember, member: guestId);
        await guest.LandAsync();
        if (guest.Yard.CanWork)
        {
            throw new Exception("收回授权后仍有共耕权限。");
        }
        await guest.TravelAsync();
        await host.RespondAsync((await host.FriendsAsync()).Entries.Single(), FriendOperation.Remove);
        if ((await guest.FriendsAsync()).Entries.Count != 0)
        {
            throw new Exception("解除好友后仍有好友记录。");
        }
    }

    private static async Task CheckAsync(Uri address, CancellationToken stop)
    {
        using var host = new GameSession(address.AbsoluteUri, stop);
        using var other = new GameSession(address.AbsoluteUri, stop);
        await EnterAsync(host, "RiverHost");
        await EnterAsync(other, "RiverGuest");
        var first = host.View;
        await host.StepAsync(0, 0);
        if (host.View.Frame <= first.Frame || !host.View.Entities.Any(e => e.Id == other.View.Self.Id))
        {
            throw new Exception("增量帧没有同步附近角色。");
        }

        await host.RecoverAsync();
        var blocks = await host.WorldBlocksAsync();
        if (host.Entry.Version != first.Version || !blocks.Blocks.Any(row => row.Id == blocks.CurrentBlock))
        {
            throw new Exception("重新连入时场景版本或分块不符。");
        }
        var guide = host.View.Entities.First(actor => actor.Kind == ActorKind.Npc);
        await host.InteractAsync(guide);
        var bag = await host.InventoryAsync();
        var quests = await host.QuestsAsync();
        if (!host.IsGuide(guide) || bag.Catalog.Names.Count == 0 || quests.Quests.Count == 0)
        {
            throw new Exception("守桥人、物品目录或任务进度缺失。");
        }
        if (await host.StoryAsync() is { } story)
        {
            await host.StoryAsync(story, skip: true);
        }

        var village = await host.GuideAsync(guide.Id);
        if (village.Gifts.Count == 0)
        {
            throw new Exception("未能读取守桥人的赠礼信息。");
        }
        if (village.Order is { Accepted: false } order)
        {
            var accepted = await host.GuideAsync(guide.Id, GuideAction.AcceptOrder, village.Day, order.Item);
            if (!accepted.Order.Accepted)
            {
                throw new Exception("守桥人委托未接取。");
            }
        }

        var config = TestNodes.LoadConfiguration();
        var world = config.Scenes[host.Entry.Name];
        if (!world.BlockedCells.SetEquals(host.Entry.BlockedCells.Select(cell => new TGame.GridCell(cell.X, cell.Y))))
        {
            throw new Exception("场景障碍没有随入场回执同步。");
        }
        await GoToFarmAsync(host, stop);

        var fair = await host.FairAsync();
        if (fair.Board == null || fair.HasLastEntry)
        {
            throw new Exception("新角色的丰收展台状态不正确。");
        }
        await host.FarmAsync();
        await host.FarmAsync(FarmOperation.Claim);
        var seed = ((FarmView)host.Farm!).Crops.First(c => c.Seeds > 0);
        await host.FarmAsync(FarmOperation.Plant, 1, seed.Id);
        await host.TravelAsync(yard: true);
        await host.FarmAsync();
        await host.LandAsync();
        await host.LandAsync(LandAction.Till, 1, 0);
        var crop = host.Yard!.Crops.First(c => c.Seeds > 0);
        await host.LandAsync(LandAction.Plant, 1, 0, crop.Crop);
        var layout = config.FarmYard!.Yard!;
        if (host.Entry.YardExtent != new Admission.MapPoint(layout.HalfWidth, layout.HalfHeight) ||
            host.Farm!.Plots[0].Crop != seed.Id ||
            host.Yard!.Tiles.Single().Crop != crop.Crop ||
            host.View.Entities.Any(e => e.Id == other.View.Self.Id))
        {
            throw new Exception("小院的个人田、公仓地块或可见角色与入场不符。");
        }

        await host.TravelAsync();
        await host.StepAsync(0, 0);
        if (!host.InWorld || host.Yard != null || host.Farm != null || host.View.Version == first.Version)
        {
            throw new Exception("离院后仍保留旧场景。");
        }

        await host.TravelAsync();
        await host.FarmAsync(FarmOperation.ReadMeals);
        if (host.Farm is not FarmView { Meals: not null })
        {
            throw new Exception("未能读取矿洞口粮。");
        }
        var invitation = host.View.Combat!.PartyCode!;
        await other.TravelAsync(partyCode: invitation);
        await host.StepAsync(0, 0);
        if (host.View.Combat!.PartySize != 2 || host.View.SceneId != other.View.SceneId)
        {
            throw new Exception("组队邀请未进入同一副本。");
        }
    }

    private static async Task GoToFarmAsync(GameSession host, CancellationToken stop)
    {
        var farm = host.Entry.FarmPoint!;
        var interval = TestNodes.LoadConfiguration().SceneSpace.MoveIntervalMilliseconds;
        for (int i = 0; i < Math.Abs(farm.X) + Math.Abs(farm.Y); i++)
        {
            await Task.Delay(interval + 15, stop);
            var dx = Math.Sign(farm.X - host.View.Self.X);
            var dy = dx == 0 ? Math.Sign(farm.Y - host.View.Self.Y) : 0;
            await host.StepAsync(dx, dy);
        }
    }
}
