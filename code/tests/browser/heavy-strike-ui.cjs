// 隔离 UI 短测：加载真实 Blazor 客户端，按顺序投递几帧受控的 Gate 回执。
const assert = require('node:assert/strict');
const {chromium} = require('playwright');

async function run() {
    const url = process.env.HM_CLIENT_URL;
    assert.ok(url, '需要 HM_CLIENT_URL 指向本地构建的客户端。');
    const browser = await chromium.launch({channel:process.env.C05_BROWSER || 'chrome'});
    try {
        const page = await browser.newPage({viewport:{width:390,height:844}});
        page.setDefaultTimeout(10000);
        const admission = {ticket:'test',baseId:'1',soulId:'2',sceneId:'3',version:'4',kind:'Dungeon',name:'重击测试'};
        const actor = {id:'2',kind:'player',name:'旅人',x:1,y:0};
        const remainingMs = 4000;
        const endsAt = Date.now() + 3 * 86400000 + remainingMs;
        let combat = {hp:100,maxHp:100,down:false,warning:{x:2,y:0,radius:1,endsAt,remainingMs}};
        const retries = [];
        await page.routeWebSocket(/\/play\/(main|scene)/, socket => {
            socket.onMessage(raw => {
                const {op,data,id} = JSON.parse(raw.toString());
                let body;
                if (op === 'login') { body = {roles:[{id:'1',name:'旅人'}]}; }
                if (op === 'selectRole') { body = admission; }
                if (op === 'story') { body = {storyId:''}; }
                if (op === 'retryWave') {
                    retries.push(data);
                    combat = {hp:100,maxHp:100,down:false};
                }
                if (['retryWave','attach','snapshot','move'].includes(op)) {
                    body = {...admission,selfId:actor.id,entities:[actor],deaths:[],combat};
                }
                socket.send(JSON.stringify(body ? {id,ok:true,data:body} : {id,ok:false,error:'Unavailable'}));
            });
        });
        await page.goto(url);
        await page.getByLabel('账号',{exact:true}).fill('test-role');
        await page.getByLabel('密码',{exact:true}).fill('test-password');
        await page.locator('form button.primary').click();
        await page.locator('button.role').click();
        const circle = page.locator('.strike-warning');
        await circle.waitFor();
        assert.equal(await circle.getAttribute('data-ends-at'),String(endsAt));
        const seconds = Number.parseFloat(await page.locator('[data-strike-notice] span').innerText());
        assert.ok(seconds > 0 && seconds <= 4, '调快服务器时间后应显示预警的剩余秒数，实得 '+seconds);
        const bounds = await circle.boundingBox();
        assert.ok(bounds.width > 0 && Math.abs(bounds.width - bounds.height) < 2);
        combat = {hp:50,maxHp:100,down:false};
        await page.locator('[data-player-hp="50"]').waitFor();
        await page.getByText(/失去 50 点生命/).waitFor();
        await circle.waitFor({state:'detached'});
        combat = {hp:0,maxHp:100,down:true,retryToken:'down-A'};
        await page.locator('[data-retry-wave]').click();
        await page.locator('[data-player-hp="100"]').waitFor();
        assert.deepEqual(retries.map(r => [r.version,r.retryToken]),[['4','down-A']]);
        assert.ok(retries[0].requestId);
        await page.locator('[data-retry-wave]').waitFor({state:'detached'});
        console.log('PASS narrow-screen warning, damage, down and token-bound retry.');
    } finally {
        await browser.close();
    }
}
run().catch(error => { console.error(error.message); process.exitCode = 1; });
