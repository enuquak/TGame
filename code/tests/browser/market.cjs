// 对指定的真实 Gate 操作三个预备角色。账号信息仅从进程环境读取。
const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const { setTimeout: delay } = require('node:timers/promises');

async function wait(work) {
    for (let i = 0; i < 200; i++) {
        const result = work();
        if (result) { return result; }
        await delay(100);
    }
    throw new Error('等待 Gate 回执超时');
}

async function login(browser, url, actor) {
    const context = await browser.newContext();
    const page = await context.newPage();
    const replies = [];
    page.on('websocket', ws => {
        const requests = new Map();
        ws.on('framesent', frame => {
            const {id, op, data} = JSON.parse(frame.payload);
            if (op === 'market' || op === 'inventory') { requests.set(id, [op, data.action]); }
        });
        ws.on('framereceived', frame => {
            const reply = JSON.parse(frame.payload);
            const req = requests.get(reply.id);
            if (req) { replies.push({op:req[0], action:req[1], ...reply}); requests.delete(reply.id); }
        });
    });
    await page.goto(url);
    await page.getByLabel('账号', {exact:true}).fill(actor.account);
    await page.getByLabel('密码', {exact:true}).fill(actor.password);
    await page.locator('form button.primary').click();
    const choice = page.locator('button.role').filter({hasText:actor.role});
    const id = await choice.getAttribute('data-role-id');
    await choice.click();
    const panel = page.locator('[data-market]');
    await panel.getByRole('button',{name:'打开交易所'}).click();
    await wait(() => replies.some(r => r.op === 'market' && r.ok));
    async function command(action, click) {
        const start = replies.length;
        await click();
        return wait(() => replies.slice(start).find(r => r.op === 'market' && r.action === action));
    }
    async function inventory() {
        const start = replies.length;
        await panel.getByRole('button',{name:'刷新',exact:true}).click();
        const reply = await wait(() => replies.slice(start).find(r => r.op === 'inventory' && r.ok));
        assert.equal(reply.data.inventory.baseId,id);
        return Object.fromEntries(reply.data.inventory.items.map(s => [s.itemId,s.quantity]));
    }
    return {id,panel,command,inventory,context, currency:replies.find(r => r.op === 'market' && r.ok).data.currency};
}

async function run() {
    const url = process.env.MARKET_URL;
    const roles = JSON.parse(process.env.MARKET_ROLES_JSON || '[]');
    const item = process.env.MARKET_ITEM || 'wood';
    const price = Number(process.env.MARKET_PRICE || 7);
    assert.ok(url && roles.length === 3 && Number.isSafeInteger(price) && price > 0,
        '需要 MARKET_URL 以及含三个 {account,password,role} 的 MARKET_ROLES_JSON');
    const browser = await chromium.launch({channel:process.env.C05_BROWSER || 'chrome',headless:true});
    try {
        const actors = await Promise.all(roles.map(actor => login(browser,url,actor)));
        assert.equal(new Set(actors.map(a => a.id)).size,3);
        const [seller,...buyers] = actors;
        const {currency} = seller;
        const before = await Promise.all(actors.map(a => a.inventory()));
        assert.equal(before[0][item],1,'卖家须准备恰好一件待售物品');
        assert.ok(before.slice(1).every(row => (row[currency] || 0) >= price),'两个买家须先领取欢迎礼或备足游戏币');
        await seller.panel.getByLabel('背包物品').selectOption(item);
        await seller.panel.getByLabel('整单售价').fill(String(price));
        const listed = await seller.command('list',() => seller.panel.locator('[data-market-list]').click());
        assert.ok(listed.ok,listed.error);
        const order = listed.data.orders[0];
        assert.equal(order.stage,'Open');
        const buyButtons = await Promise.all(buyers.map(async buyer => {
            let page = await buyer.command('browse',() => buyer.panel.getByRole('button',{name:'刷新',exact:true}).click());
            while (!page.data.orders.some(row => row.id === order.id)) {
                assert.ok(page.data.cursor,'在售单不可见');
                page = await buyer.command('browse',() => buyer.panel.getByRole('button',{name:'加载更多'}).click());
            }
            return buyer.panel.locator('[data-order-id="' + order.id + '"]').getByRole('button',{name:/确认购买/});
        }));
        const purchases = await Promise.all(buyers.map((buyer,i) => buyer.command('buy',() => buyButtons[i].click())));
        assert.equal(purchases.filter(reply => reply.ok).length,1);
        assert.equal(purchases.find(reply => !reply.ok).error,'FailedPrecondition');
        const winner = purchases.findIndex(reply => reply.ok) + 1;
        // 从持久身份重新进入游戏，读取 Gate 回报的实际背包。
        for (const actor of actors) { await actor.context.close(); }
        const restored = [];
        for (const actor of roles) {
            restored.push(await login(browser,url,actor));
        }
        const after = await Promise.all(restored.map(a => a.inventory()));
        for (let i = 0; i < 3; i++) {
            const goods = (before[i][item] || 0) + Number(i === winner) - Number(i === 0);
            const balance = (before[i][currency] || 0) + price * (Number(i === 0) - Number(i === winner));
            assert.equal(after[i][item] || 0,goods);
            assert.equal(after[i][currency] || 0,balance);
        }
        console.log('PASS market race and restored inventories. Order',order.id);
    } finally {
        await browser.close();
    }
}
run().catch(error => { console.error(error.message); process.exitCode = 1; });
