using Godot;
using TGame.Business;

namespace TGame.Client.Desktop;

public partial class Main
{
    private void Market(MarketAction tab = MarketAction.Browse, string cursor = "") =>
        Run(() => LoadMarketAsync(tab, cursor));

    private async Task LoadMarketAsync(MarketAction tab, string cursor = "")
    {
        var page = await game.MarketAsync(tab, cursor);
        var bag = await game.InventoryAsync();
        var title = tab switch
        {
            MarketAction.Mine => "我的订单",
            MarketAction.Pending => "待结算",
            _ => "交易大厅"
        };
        OpenSheet(title);
        var currency = bag.ItemName(page.Currency);
        Line($"{currency}余额    {bag.Stock(page.Currency)}");
        Choice("出售与求购", () =>
        {
            OpenSheet("整单交易");
            Choice("上架出售", () => Trade(false, bag, page.Currency, tab));
            Choice("发布求购", () => Trade(true, bag, page.Currency, tab));
            Choice("领取欢迎礼", () => Run(async () =>
            {
                await game.ClaimWelcomeAsync();
                await LoadMarketAsync(tab);
                Notice("欢迎礼已领取。");
            }));
            Choice("返回交易大厅", () => Market());
        });
        if (tab != MarketAction.Browse)
        {
            Choice("交易大厅", () => Market());
        }
        if (tab != MarketAction.Mine)
        {
            Choice("我的订单", () => Market(MarketAction.Mine));
        }
        if (tab != MarketAction.Pending)
        {
            Choice("待结算", () => Market(MarketAction.Pending));
        }
        Choice("刷新", () => Market(tab));
        if (page.Orders.Count == 0)
        {
            Line("当前没有订单。");
        }

        foreach (var row in page.Orders)
        {
            var maker = row.Wanted ? row.Buyer : row.Seller;
            var kind = row.Wanted ? "求购" : "出售";
            var label = $"{bag.ItemName(row.Item)} × {row.Quantity}    总价 {row.Price} {currency}";
            Line($"{kind}    ·    {Stage(row.Stage)}\n{label}\n发布人    {maker}\n单号    {row.Id}");
            if (row.Stage == MarketStage.Open)
            {
                if (maker == game.Entry.BaseId)
                {
                    Choice("撤单退回背包", () => Settle(MarketAction.Cancel, row.Id));
                }
                else if (row.Wanted && bag.Stock(row.Item) >= row.Quantity)
                {
                    Choice($"交货领取 {row.Price} {currency}", () => Settle(MarketAction.Supply, row.Id));
                }
                else if (!row.Wanted && bag.Stock(row.Currency) >= row.Price)
                {
                    Choice($"购买整单    {row.Price} {currency}", () => Settle(MarketAction.Buy, row.Id));
                }
                else
                {
                    Line("库存或余额不足");
                }
            }
            else if (row.Stage is not (MarketStage.Cancelled or MarketStage.Rejected or MarketStage.Sold))
            {
                Choice("继续结算", () => Settle(MarketAction.Resume, row.Id));
            }
        }
        if (page.Cursor.Length > 0)
        {
            Choice("下一页", () => Market(tab, page.Cursor));
        }

        void Settle(MarketAction action, string id) => Run(async () =>
        {
            var result = await game.MarketAsync(action, orderId: id);
            await LoadMarketAsync(tab);
            Notice(Stage(result.Orders[0].Stage));
        });
    }

    private void Trade(bool wanted, PlayerInventoryView bag, string currencyId, MarketAction tab)
    {
        OpenSheet(wanted ? "求购    ·    托管货款" : "出售    ·    托管物品");
        var currency = bag.ItemName(currencyId);
        var ids = bag.Catalog.Names.Keys
            .Where(id => id != currencyId && (wanted || bag.Stock(id) > 0))
            .OrderBy(bag.ItemName).ToArray();
        if (ids.Length == 0)
        {
            Line("背包里没有可出售的物品。");
            Choice("返回交易所", () => Market(tab));
            return;
        }
        Line($"{currency}余额    {bag.Stock(currencyId)}");
        var items = new OptionButton();
        foreach (var id in ids)
        {
            items.AddItem($"{bag.ItemName(id)}    库存 {bag.Stock(id)}");
        }
        content.AddChild(items);
        var quantity = Amount("数量");
        var price = Amount($"整单总价  ·  {currency}");
        Choice(wanted ? "确认求购" : "确认上架", () => Run(async () =>
        {
            var id = ids[items.Selected];
            var count = (int)quantity.Value;
            var total = (int)price.Value;
            if (wanted ? total > bag.Stock(currencyId) : count > bag.Stock(id))
            {
                Notice("库存或余额不足。");
                return;
            }
            var action = wanted ? MarketAction.Request : MarketAction.List;
            await game.MarketAsync(action, item: id, quantity: count, price: total);
            await LoadMarketAsync(MarketAction.Mine);
            Notice("已发布订单。");
        }));
        Choice("返回交易所", () => Market(tab));
    }

    private SpinBox Amount(string label)
    {
        Line(label);
        var amount = new SpinBox { MinValue = 1, MaxValue = int.MaxValue, Step = 1, Value = 1 };
        content.AddChild(amount);
        return amount;
    }

    private static string Stage(MarketStage stage) => stage switch
    {
        MarketStage.Escrow => "托管中",
        MarketStage.Open => "可成交",
        MarketStage.Charging => "扣款中",
        MarketStage.Delivering => "交货中",
        MarketStage.Paying => "正在付款给卖家",
        MarketStage.Sold => "已成交",
        MarketStage.Returning => "退回中",
        MarketStage.Cancelled => "已撤单",
        _ => "托管失败"
    };
}
