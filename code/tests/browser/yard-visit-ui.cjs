// 两个真实 Blazor 页面共用受控 Gate，观察同一块地和场景内的两个角色。
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function run() {
    const url = new URL(process.env.FARM_CLIENT_URL);
    assert.equal(url.hostname, '127.0.0.1');
    const browser = await chromium.launch({ channel: 'chrome' });
    try {
        const points = [{ x: 0, y: 2 }, { x: 1, y: 0 }, { x: 0, y: -1 }];
        const plots = points.map((_, i) => ({ number: i + 1, crop: i === 2 ? '' : 'river_radish',
            growth: 0, watered: false, ready: i === 1 }));
        const hostActor = { id: 's10', name: '园丁甲', kind: 'player', x: 1, y: 0 };
        const guestActor = { id: 's20', name: '园丁乙', kind: 'player', x: 6, y: 6 };
        const friends = [{ otherId: '10', status: 'Accepted' }, { otherId: '19', status: 'Pending' }]
            .map(row => ({ ...row, otherName: '好友', applicationId: 'a' + row.otherId, incoming: false }));
        const travels = [], waters = [];
        let revision = 4, guestInYard = false, revoked = false, stopGuestScene = false;
        let samePlotRace = false, retryRead = false, renewed = false;

        function farm(data, yard, guest, ok, fail) {
            assert.equal(data.version, yard.version);
            if (guest && revoked) {
                return fail('PermissionDenied');
            }
            if (guest && retryRead && data.action === 'read') {
                retryRead = false;
                return fail('Unavailable');
            }
            if (data.action !== 'read') {
                assert.ok(guest);
                assert.equal(data.action, 'water');
                assert.equal(data.plot, 1);
                if (samePlotRace) {
                    assert.equal(data.expectedRevision, revision);
                    samePlotRace = false;
                    retryRead = true;
                    plots[0].watered = true;
                    revision++;
                    return fail('Aborted');
                }
                waters.push(data);
                assert.equal(data.expectedRevision, 4);
                if (waters.length === 1) {
                    plots[0].watered = true;
                    revision++;
                    return fail('Unavailable');
                }
                assert.deepEqual(data, waters[0]);
            }
            const now = Date.now();
            const field = { baseId: '10', sceneId: yard.sceneId, version: yard.version, day: 1,
                nextDayAt: now + 60000, serverNow: now, revision, plots, rainingToday: false, rainingTomorrow: true };
            return ok(guest ? field : { ...field, starterClaimed: false, crops: [], coins: 7981,
                pendingCoins: 100, currencyName: '私人钱包' });
        }

        async function login(baseId) {
            const guest = baseId === '20';
            const self = guest ? guestActor : hostActor;
            const page = await browser.newPage();
            page.setDefaultTimeout(4500);
            const world = { baseId, soulId: self.id, sceneId: '100', version: baseId + '1', kind: 'World',
                ticket: 'w', name: '河湾', farmPoint: { x: -6, y: -6 }, interactionRadius: 1 };
            const yard = { ...world, sceneId: '110', version: baseId + '2', kind: 'Dungeon', ticket: 'y',
                name: '小院', yardOwner: '10', yardPlots: points, travelPoint: { x: 0, y: 0 }, farmPoint: null };
            let entry = guest ? world : yard;
            let invalidWorldTicket = false;
            await page.routeWebSocket(/\/play\/(main|scene)/, socket => socket.onMessage(raw => {
                const { id, op, data } = JSON.parse(raw.toString());
                const ok = value => socket.send(JSON.stringify({ id, ok: true, data: value }));
                const fail = error => socket.send(JSON.stringify({ id, ok: false, error }));
                switch (op) {
                    case 'login': return ok({ roles: [{ id: baseId, name: self.name }] });
                    case 'friends': return ok({ entries: friends, nextCursor: '' });
                    case 'story': return ok({ storyId: '' });
                    case 'inventory': return ok({ inventory: { baseId, items: [] }, catalog: { names: {} } });
                    case 'quests': return ok({ baseId, quests: [] });
                    case 'selectRole':
                        assert.equal(data.id, baseId);
                        if (invalidWorldTicket) {
                            world.ticket = 'new-world-ticket';
                        }
                        return ok(entry);
                    case 'enterYard':
                        assert.match(socket.url(), /\/main$/);
                        assert.equal(data.owner, '10');
                        assert.equal(data.version, world.version);
                        if (revoked) {
                            invalidWorldTicket = true;
                            return fail('PermissionDenied');
                        }
                        travels.push(data);
                        assert.deepEqual(data, travels[0]);
                        if (travels.length <= 2) {
                            return fail(travels.length === 1 ? 'Unavailable' : 'NotFound');
                        }
                        guestInYard = true;
                        self.x = 0;
                        self.y = 0;
                        entry = yard;
                        return ok(entry);
                    case 'exitDungeon':
                        assert.equal(data.version, yard.version);
                        guestInYard = false;
                        world.version = baseId + '3';
                        entry = world;
                        return ok(entry);
                    case 'attach':
                    case 'snapshot':
                    case 'move':
                        if (invalidWorldTicket) {
                            if (op !== 'attach' || data.ticket !== 'new-world-ticket') {
                                return fail('Unauthenticated');
                            }
                            invalidWorldTicket = false;
                            renewed = true;
                        }
                        if (guest && entry === yard && stopGuestScene) {
                            return fail('PermissionDenied');
                        }
                        if (op === 'move') {
                            self.x += data.dx;
                            self.y += data.dy;
                        }
                        return ok({ ...entry, selfId: self.id, deaths: [],
                            entities: entry === yard && guestInYard ? [hostActor, guestActor] : [self] });
                    case 'farm':
                        assert.match(socket.url(), /\/scene$/);
                        return farm(data, yard, guest, ok, fail);
                    default: return fail('Unimplemented');
                }
            }));
            await page.goto(url.href);
            await page.getByLabel('账号', { exact: true }).fill('yard' + baseId);
            await page.getByLabel('密码', { exact: true }).fill('yard-demo');
            await page.locator('form button.primary').click();
            await page.locator('button.role').click();
            return page;
        }

        const host = await login('10');
        const guest = await login('20');
        const visit = guest.locator('[data-visit-yard="10"]');
        const retryTravel = guest.getByRole('button', { name: '重试本次切场' });
        await visit.waitFor();
        assert.equal(await guest.locator('[data-visit-yard="19"]').count(), 0);
        await visit.click();
        await retryTravel.click();
        await guest.getByText(/NotFound/).waitFor();
        await retryTravel.click();
        await guest.locator('[data-yard-owner="10"][data-yard-mode="guest"]').waitFor();
        await host.locator('.field.yard [data-entity-id="s20"]').waitFor();
        await guest.locator('.field.yard [data-entity-id="s10"]').waitFor();
        await guest.locator('[data-yard-plot="1"][data-state="growing"]').waitFor();
        const ownerTools = '[data-yard-seed],[data-yard-action="claim"],[data-yard-action="plant"],[data-yard-action="harvest"]';
        assert.equal(await guest.locator(ownerTools).count(), 0);
        assert.doesNotMatch(await guest.locator('.field.yard').innerText(), /私人钱包|7981|种袋/);
        for (const n of [1, 2, 3]) {
            await guest.locator('[data-yard-plot="' + n + '"]').press('Enter');
        }
        assert.equal(waters.length, 0);

        await guest.locator('.field.yard').focus();
        await guest.keyboard.down('KeyW');
        try {
            await guest.locator('[data-self="true"][data-y="1"]').waitFor();
        } finally {
            await guest.keyboard.up('KeyW');
        }
        await guest.keyboard.press('KeyE');
        await guest.locator('[data-yard-action="retry"]').click();
        const wet = '[data-yard-plot="1"][data-state="growing"][data-wet="true"]';
        await Promise.all([host, guest].map(page => page.locator(wet).waitFor()));
        assert.equal(waters.length, 2);

        // 两人争浇同一块地，输掉版本比较的一方自动重读；写命令只提交一次。
        plots[0].watered = false;
        revision++;
        samePlotRace = true;
        await guest.locator('[data-yard-action="water"]').click();
        await guest.locator(wet).waitFor();
        assert.equal(samePlotRace, false);

        revoked = true;
        await guest.getByText(/访问权限/).waitFor();
        assert.equal(await guest.locator('[data-yard-action="water"]').count(), 0);
        stopGuestScene = true;
        await guest.getByRole('button', { name: '重新连接' }).waitFor();
        await guest.locator('button.travel').click();
        await guest.locator('.field.world').waitFor();

        // 好友列表还没刷新；拒访后的原场景需用主连接重取票据。
        await visit.click();
        await guest.getByText(/无法拜访/).waitFor();
        await guest.locator('.field.world [data-self="true"]').waitFor();
        assert.ok(renewed);
        console.log('PASS 好友入院同号重试、访客浇水、双人田况同步、撤权退出与拒访换票');
    } finally {
        await browser.close();
    }
}

run().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
