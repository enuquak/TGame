// 使用真实 Blazor 组件和受控 Gate，核对他人交物、丢回执确认和离开收集板。
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function run() {
    const url = new URL(process.env.FARM_CLIENT_URL);
    assert.equal(url.hostname, '127.0.0.1');
    const browser = await chromium.launch({ channel: 'chrome' });
    try {
        const page = await browser.newPage({ viewport: { width: 900, height: 780 } });
        page.setDefaultTimeout(4500);
        const entry = { baseId: '1', soulId: '2', sceneId: '3', version: '4', kind: 'World',
            name: 'MainWorld', interactionRadius: 2, ticket: 'fixture' };
        const self = { id: '2', kind: 'player', name: '旅人', x: 4, y: 6 };
        const board = { x: 4, y: 6, stage: 'Ruined', revision: 0,
            deck: [5, 6, 7, 8].map(x => ({ x, y: 6 })) };
        const wood = { itemId: 'wood', name: '原木', required: 2, delivered: 0 };
        const fish = { itemId: 'river_perch', name: '河鲈', required: 1, delivered: 0 };
        const commands = [];
        const moves = [];
        let failMoveOnce = false;
        let snapshotFailures = 0;
        let rejectSnapshots = false;
        let failSnapshotOnce = false;
        let attaches = 0;
        await page.routeWebSocket(/\/play\/(main|scene)/, socket => {
            socket.onMessage(raw => {
                const { id, op, data } = JSON.parse(raw.toString());
                let result;
                if (op === 'login') result = { roles:[{ id:'1', name:self.name }] };
                if (op === 'selectRole') result = entry;
                if (op === 'inventory') result = { inventory:{baseId:'1',items:[]}, catalog:{names:{}} };
                if (op === 'quests') result = {baseId:'1', quests:[]};
                if (op === 'story') result = {storyId:''};
                if (op === 'attach') {
                    attaches++;
                }
                if (op === 'move') {
                    assert.equal(data.version, entry.version);
                    moves.push(data.sequence);
                    if (failMoveOnce) {
                        failMoveOnce = false;
                        socket.send(JSON.stringify({id, ok:false, error:'Unavailable'}));
                        return;
                    }
                    self.x += data.dx;
                    self.y += data.dy;
                }
                if (op === 'snapshot' && (failSnapshotOnce || rejectSnapshots)) {
                    if (failSnapshotOnce) {
                        self.y = 12;
                        failSnapshotOnce = false;
                    }
                    snapshotFailures++;
                    socket.send(JSON.stringify({id, ok:false, error:'Aborted'}));
                    return;
                }
                if (['attach','snapshot','move'].includes(op)) {
                    result = {...entry, selfId:self.id, entities:[self], deaths:[], dockBoard:board};
                }
                if (op === 'dock') {
                    assert.match(socket.url(), /\/play\/scene$/);
                    assert.equal(data.version, entry.version);
                    if (data.action === 'give') {
                        commands.push(data);
                        assert.equal(data.itemId, 'wood');
                        assert.equal(data.quantity, 1);
                        if (commands.length === 1) {
                            wood.delivered = 2;
                            board.revision++;
                            board.stage = 'Frame';
                            socket.send(JSON.stringify({id,ok:false,error:'Unavailable'}));
                            return;
                        }
                        assert.deepEqual(commands[0], data);
                    }
                    result = {baseId:'1',sceneId:'3',version:'4',stage:board.stage,revision:board.revision,
                        materials:[wood,fish],requestId:data.requestId || ''};
                }
                socket.send(JSON.stringify(result ? {id,ok:true,data:result} : {id,ok:false,error:'Unavailable'}));
            });
        });
        await page.goto(url.href);
        await page.getByLabel('账号',{exact:true}).fill('dock-demo');
        await page.getByLabel('密码',{exact:true}).fill('dock-password');
        await page.locator('form button.primary').click();
        await page.locator('button.role').click();
        await page.locator('[data-dock-board]').click();
        const panel = page.locator('[data-dock-panel]');
        await panel.locator('[data-material="wood"][data-delivered="0"]').waitFor();
        wood.delivered = 1;
        board.revision++;
        const row = panel.locator('[data-material="wood"][data-delivered="1"]');
        await row.waitFor();
        await row.locator('[data-dock-give]').click();
        await panel.locator('[data-dock-retry]').click();
        await panel.locator('[data-material="wood"][data-delivered="2"]').waitFor();
        assert.equal(commands.length, 2);
        assert.ok(commands[0].requestId);
        self.x = -5;
        await panel.waitFor({state:'detached'});
        assert.equal(await page.locator('[data-dock-deck] [data-deck-y="6"]').count(), 4);

        // 一直按住 A。首个 move 被拒绝，下一次采样必须使用新的序号并更新 HUD。
        failMoveOnce = true;
        await page.keyboard.down('KeyA');
        try {
            await page.locator('.position').filter({hasText:/X -(?:[6-9]|\d{2,})\s/}).waitFor();
        } finally {
            await page.keyboard.up('KeyA');
        }
        assert.ok(moves.length >= 2 && moves[1] > moves[0]);

        // 用新坐标辨别键松开后的成功快照。
        failSnapshotOnce = true;
        await page.locator('.position').filter({hasText:/Y 12$/}).waitFor();
        assert.equal(snapshotFailures, 1);
        assert.equal(attaches, 1);

        rejectSnapshots = true;
        await page.getByRole('button', {name:'重新连接', exact:true}).waitFor();
        assert.equal(snapshotFailures - 1, 21);
        assert.equal(attaches, 1);
        console.log('PASS 码头交物、按键移动与快照瞬时恢复、持续拒绝后重新连接提示');
    } finally {
        await browser.close();
    }
}
run().catch(error => { console.error(error.message); process.exitCode=1; });
