// 本地真实 Blazor 组件 + 受控场景 Gate，专验同号确认、换日和访问边界。
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function run() {
    const url = new URL(process.env.FARM_CLIENT_URL);
    assert.ok(['localhost', '127.0.0.1'].includes(url.hostname));
    const browser = await chromium.launch({ channel: 'chrome' });
    try {
        const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
        page.setDefaultTimeout(8000);
        const entry = { baseId: '1', soulId: '2', sceneId: '3', version: '4', kind: 'World',
            name: 'MainWorld', ticket: 'test', interactionRadius: 2, farmPoint: { x: 0, y: 0 } };
        const self = { id: '2', kind: 'player', name: '测试旅人', x: 0, y: 0 };
        const plot = n => ({ number: n, crop: '', growth: 0, watered: false, ready: false });
        const farm = { baseId: '1', sceneId: '3', version: '4', day: 45000001, revision: 8, coins: 6,
            pendingCoins: 0, currencyName: '游戏币', starterClaimed: false, plots: [1,2,3,4].map(plot),
            crops: [{ id: 'river_radish', seedName: '萝卜种', produceName: '萝卜', growthDays: 1,
                yield: 1, buyPrice: 3, shipPrice: 7, starterSeeds: 2, seeds: 0, produce: 0 }],
            jarRecipes: [{ crop: 'river_radish', productItem: 'pickled_radish', productName: '河湾腌萝卜',
                days: 1, shipPrice: 18, stock: 0 }], jar: null };
        const writes = [];
        let inventories = 0;
        let rollover = false;
        let wrongRole = false;
        let raining = false;
        await page.routeWebSocket(/\/play\/(main|scene)/, socket => {
            socket.onMessage(raw => {
                const { id, op, data } = JSON.parse(raw.toString());
                let result;
                if (op === 'login') {
                    result = { roles: [{ id: '1', name: self.name }] };
                } else if (op === 'selectRole') {
                    result = entry;
                } else if (op === 'inventory') {
                    inventories++;
                    result = { inventory: { baseId: '1', items: [] }, catalog: { names: {} } };
                } else if (op === 'quests') {
                    result = { baseId: '1', quests: [] };
                } else if (op === 'story') {
                    result = { storyId: '' };
                } else if (['attach','snapshot','move'].includes(op)) {
                    result = { ...entry, selfId: self.id, entities: [self], deaths: [], raining };
                } else if (op === 'farm') {
                    assert.match(socket.url(), /\/play\/scene$/);
                    if (data.action === 'read') {
                        assert.deepEqual(data, { action: 'read', version: '4' });
                        if (rollover) {
                            farm.day++;
                            if (farm.plots[1].watered) {
                                farm.plots[1].ready = true;
                            }
                            if (farm.jar) {
                                farm.jar.ready = true;
                            }
                            rollover = false;
                        }
                    } else {
                        writes.push(data);
                        if (data.action === 'claim') {
                            farm.starterClaimed = true;
                            farm.crops[0].seeds = 2;
                            if (writes.length === 1) {
                                socket.send(JSON.stringify({ id, ok: false, error: 'Unavailable' }));
                                return;
                            }
                        } else if (data.action === 'plant') {
                            assert.equal(data.plot, 2);
                            assert.equal(data.crop, farm.crops[0].id);
                            farm.plots[1].crop = data.crop;
                        } else if (data.action === 'water') {
                            farm.plots[1].watered = true;
                            rollover = true;
                        } else if (data.action === 'harvest') {
                            farm.plots[1] = plot(2);
                            farm.crops[0].produce++;
                        } else if (data.action === 'ship') {
                            assert.equal(data.quantity, 1);
                            farm.crops[0].produce--;
                            farm.pendingCoins += 7;
                        } else if (data.action === 'buy') {
                            assert.equal(data.quantity, 2);
                            farm.coins -= 6;
                            farm.crops[0].seeds += 2;
                        } else if (data.action === 'put-jar') {
                            assert.equal(data.crop, 'river_radish');
                            assert.equal(data.quantity, undefined);
                            farm.crops[0].produce--;
                            farm.jar = { inputName: '萝卜', productName: '河湾腌萝卜', readyAt: Date.now() + 1100, ready: false };
                            rollover = true;
                        } else if (data.action === 'collect-jar') {
                            assert.equal(data.crop, undefined);
                            assert.ok(farm.jar.ready);
                            farm.jar = null;
                            farm.jarRecipes[0].stock++;
                        } else if (data.action === 'ship-jar') {
                            assert.equal(data.crop, 'river_radish');
                            assert.equal(data.quantity, 1);
                            farm.jarRecipes[0].stock--;
                            farm.pendingCoins += 18;
                        }
                        farm.revision++;
                    }
                    const serverNow = Date.now();
                    result = { ...farm, baseId: wrongRole ? '999' : '1', serverNow,
                        rainingToday: raining, rainingTomorrow: !raining,
                        nextDayAt: serverNow + (rollover ? 1100 : 60000) };
                }
                socket.send(JSON.stringify(result ? { id, ok: true, data: result } : { id, ok: false, error: 'Unavailable' }));
            });
        });
        await page.goto(url.href);
        await page.getByLabel('账号',{exact:true}).fill('farm-test');
        await page.getByLabel('密码',{exact:true}).fill('test-password');
        await page.locator('form button.primary').click();
        await page.locator('button.role').click();
        await page.locator('[data-farm-point]:enabled').waitFor();
        await page.keyboard.press('KeyE');
        const panel = page.locator('[data-farm-panel]');
        const action = op => panel.locator('[data-farm-action="'+op+'"]');
        await panel.locator('[data-plot="4"]').waitFor();
        assert.equal(await panel.locator('[data-plot]').count(), 4);
        assert.equal(await panel.getAttribute('data-day'), '45000001');
        await panel.locator('[data-farm-weather][data-today="sun"][data-tomorrow="rain"]').waitFor();
        await page.locator('[data-world-weather="sun"]').waitFor();
        assert.ok(!(await panel.innerText()).includes('45000001'));
        const before = inventories;
        await action('claim').click();
        await action('retry').click();
        await action('claim').waitFor();
        assert.deepEqual(writes[0], writes[1]);
        assert.equal(writes[0].expectedRevision, 8);
        assert.ok(writes[0].requestId);
        await panel.locator('[data-plot="2"]').click();
        await action('plant').click();
        await action('water').click();
        await panel.locator('[data-plot="2"][data-ready="true"]').waitFor();
        assert.ok(inventories > before);
        await action('harvest').click();
        await action('ship').click();
        await panel.locator('[data-farm-quantity]').fill('2');
        await action('buy').click();
        await panel.getByText(/可用 0 · 待结算 7/).waitFor();
        assert.deepEqual(writes.slice(2).map(w => w.action), ['plant','water','harvest','ship','buy']);
        const jar = panel.locator('[data-preserves-jar]');
        assert.equal(await jar.getAttribute('data-state'), 'empty');
        assert.ok(await action('put-jar').isDisabled());
        await action('plant').click();
        await action('water').click();
        await panel.locator('[data-plot="2"][data-ready="true"]').waitFor();
        await action('harvest').click();
        await action('put-jar').click();
        await panel.locator('[data-preserves-jar][data-state="processing"]').waitFor();
        assert.ok(Number(await jar.getAttribute('data-ready-at')) > 0);
        assert.ok(await action('collect-jar').isDisabled());
        await panel.locator('[data-preserves-jar][data-state="ready"]').waitFor();
        await action('collect-jar').click();
        await jar.locator('[data-jar-stock]').filter({ hasText: /^1$/ }).waitFor();
        await jar.locator('[data-jar-quantity]').fill('1');
        await action('ship-jar').click();
        await panel.getByText(/可用 0 · 待结算 25/).waitFor();
        raining = true;
        await action('read').click();
        await panel.locator('[data-farm-weather][data-today="rain"][data-tomorrow="sun"]').waitFor();
        await page.locator('[data-world-weather="rain"]').waitFor();
        await page.locator('.field.world .rain-layer').waitFor();
        wrongRole = true;
        await action('read').click();
        await panel.getByRole('alert').waitFor();
        assert.equal(await panel.locator('[data-plot]').count(), 0);
        self.x = 6;
        await panel.waitFor({state:'detached'});
        await page.locator('[data-farm-point]').click();
        await page.getByText('请走近菜圃再操作。').waitFor();
        console.log('PASS 菜圃 E、原号重试、腌制出货、换日、天气预报与主场景雨幕、角色和距离保护');
    } finally {
        await browser.close();
    }
}
run().catch(error => { console.error(error.message); process.exitCode = 1; });
