// 真实 Blazor、受控双连接。以非默认地块坐标核对移动、操作目标与同号重试。
const assert = require('node:assert/strict');
const {chromium} = require('playwright');

async function run() {
    const url = new URL(process.env.FARM_CLIENT_URL);
    assert.equal(url.hostname, '127.0.0.1');
    const browser = await chromium.launch({channel:'chrome'});
    try {
        const page = await browser.newPage({viewport:{width:960,height:800}});
        page.setDefaultTimeout(4000);
        const world = {baseId:'1',soulId:'2',sceneId:'3',version:'4',kind:'World',name:'MainWorld',
            ticket:'world',farmPoint:{x:0,y:0},interactionRadius:1};
        const yard = {...world,sceneId:'7',version:'8',ticket:'yard',kind:'Dungeon',name:'内院',
            farmPoint:null,travelPoint:{x:0,y:0},yardOwner:'1',yardPlots:[{x:0,y:2},{x:2,y:1},{x:1,y:2},{x:3,y:2}]};
        const self = {id:'2',kind:'player',name:'园丁',x:0,y:0};
        const plots = yard.yardPlots.map((_,i)=>({number:i+1,crop:'',growth:0,ready:false,watered:false,sprinkled:false}));
        const crops = ['river_radish','green_bean'].map((id,i)=>({id,seedName:i?'青荚豆种':'萝卜种',
            produceName:i?'青荚豆':'萝卜',growthDays:2,yield:1,buyPrice:1,shipPrice:1,starterSeeds:2,seeds:0,produce:0}));
        let entry=world, claimed=false, revision=0, rain=false;
        const travel=[], writes=[];
        await page.routeWebSocket(/\/play\/(main|scene)/, socket => {
            socket.onMessage(raw => {
                const {id,op,data}=JSON.parse(raw.toString());
                const reject=error=>socket.send(JSON.stringify({id,ok:false,error}));
                let result;
                if(op==='login') result={roles:[{id:'1',name:self.name}]};
                if(op==='selectRole') result=entry;
                if(op==='enterYard'||op==='exitDungeon'){
                    assert.match(socket.url(),/\/main$/);
                    travel.push({op,...data});
                    if(travel.length===1)return reject('Unavailable');
                    entry=op==='enterYard'?yard:world;
                    self.x=self.y=0;
                    result=entry;
                }
                if(op==='inventory') result={inventory:{baseId:'1',items:[]},catalog:{names:{}}};
                if(op==='quests') result={baseId:'1',quests:[]};
                if(op==='story') {assert.equal(entry,world);result={storyId:''};}
                if(['attach','snapshot','move'].includes(op)){
                    if(op==='move'){assert.equal(data.version,entry.version);self.x+=data.dx;self.y+=data.dy;}
                    result={...entry,selfId:self.id,entities:[self],deaths:[]};
                }
                if(op==='farm'){
                    assert.match(socket.url(),/\/scene$/);
                    assert.equal(data.version,yard.version);
                    const plot=plots[data.plot-1];
                    if(data.action!=='read'){
                        writes.push(data);
                        if(data.action==='claim'&&!claimed){
                            claimed=true;crops.forEach(c=>c.seeds=2);revision++;
                            return reject('Unavailable');
                        }
                        if(data.action==='plant'){assert.equal(data.expectedRevision,revision++);plot.crop=data.crop;}
                        if(data.action==='water'){assert.equal(data.expectedRevision,revision++);plot.watered=true;}
                        if(data.action==='harvest'){assert.equal(data.expectedRevision,revision++);plot.crop='';plot.ready=false;}
                    }
                    const now=Date.now();
                    result={baseId:'1',sceneId:entry.sceneId,version:entry.version,day:5,nextDayAt:now+60000,
                        serverNow:now,revision,starterClaimed:claimed,currencyName:'币',coins:0,pendingCoins:0,
                        plots,crops,rainingToday:rain,rainingTomorrow:!rain};
                }
                if(!result)return reject('Unimplemented');
                socket.send(JSON.stringify({id,ok:true,data:result}));
            });
        });
        async function login(){
            await page.goto(url.href);
            await page.getByLabel('账号',{exact:true}).fill('yard-demo');
            await page.getByLabel('密码',{exact:true}).fill('yard-test');
            await page.locator('form button.primary').click();
            await page.locator('button.role').click();
        }
        const field=page.locator('.field.yard');
        const plot=page.locator('[data-yard-plot="1"]');
        const action=value=>page.locator('[data-yard-action="'+value+'"]');
        await login();
        await page.locator('[data-enter-yard]').click();
        await page.getByRole('button',{name:'重试本次切场'}).click();
        assert.deepEqual(travel[0],travel[1]);
        assert.equal(Object.hasOwn(travel[0],'owner'),false);
        await field.waitFor();
        assert.equal(await page.locator('[data-farm-action], [data-player-hp], .chapter-hud').count(),0);
        await action('claim').click();
        await action('retry').click();
        assert.deepEqual(writes[0],writes[1]);
        await plot.click();
        await page.getByText(/走近.*1 号田/).waitFor();
        assert.equal(writes.length,2);
        await page.locator('[data-yard-seed]').focus();
        await page.locator('[data-yard-seed]').selectOption('green_bean');
        await page.keyboard.press('KeyE');
        assert.equal(writes.length,2);
        await field.click({position:{x:10,y:10}});
        await page.keyboard.down('KeyW');
        try {await page.locator('[data-self="true"][data-y="1"]').waitFor();}
        finally {await page.keyboard.up('KeyW');}
        await page.keyboard.press('KeyE');
        await page.locator('[data-yard-plot="1"][data-state="growing"][data-crop="green_bean"]').waitFor();
        await page.keyboard.press('KeyE');
        await page.locator('[data-yard-plot="1"][data-wet="true"]').waitFor();
        rain=true;plots[0].ready=true;plots[1].sprinkled=plots[2].sprinkled=true;
        plots[1].crop='river_radish';plots[1].ready=true;
        await action('read').click();
        await page.locator('[data-yard-weather="rain"]').waitFor();
        assert.equal(await page.locator('[data-yard-plot][data-sprinkled="true"]').count(),2);
        await page.locator('[data-yard-plot="2"][data-crop="river_radish"][data-state="ready"]').waitFor();
        if(process.env.YARD_SCREENSHOT)await field.screenshot({path:process.env.YARD_SCREENSHOT});
        await login(); // 选择角色直接取得小院 admission，重新读已有田地。
        await page.locator('[data-yard-plot="1"][data-state="ready"]').waitFor();
        await plot.click();
        await page.locator('[data-yard-plot="1"][data-state="empty"]').waitFor();
        assert.deepEqual(writes.slice(2).map(w=>[w.action,w.plot]),[['plant',1],['water',1],['harvest',1]]);
        await field.focus();
        await page.keyboard.down('KeyS');
        try {await page.locator('[data-self="true"][data-y="0"]').waitFor();}
        finally {await page.keyboard.up('KeyS');}
        await page.locator('button.travel').click();
        await page.locator('.field.world').waitFor();
        assert.equal(travel.at(-1).op,'exitDungeon');
        assert.equal(await field.count(),0);
        console.log('PASS 小院切场、WASD/E、原号确认、喷水、作物、换日与重新入场');
    } finally {await browser.close();}
}
run().catch(error=>{console.error(error);process.exitCode=1;});
