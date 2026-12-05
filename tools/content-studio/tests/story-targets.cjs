const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright');

async function run() {
  const browser = await chromium.launch({channel:'msedge', headless:true});
  try {
    const page = await browser.newPage();
    // 只提供本地插件文件，页面不连接制作台服务或游戏服。
    await page.route('http://studio.test/**', route => {
      const file = new URL(route.request().url()).pathname.slice(1);
      if (file === '') { return route.fulfill({contentType:'text/html',body:'<main></main>'}); }
      assert.ok(['story.js','ui.js'].includes(file));
      return route.fulfill({path:path.join(__dirname,'../wwwroot',file),contentType:'text/javascript'});
    });
    await page.goto('http://studio.test/');
    await page.evaluate(async () => {
      const {mount} = await import('/story.js');
      window.ctx = {changed() {}, data:{intro:{trigger:'monsterDeath',target:'mossling',steps:[{kind:'text',text:'结束'}]}},
        refs:{scenes:{MainWorld:{spawns:[{kind:'Monster',key:'mossling'}]},FirstDungeon:{}},
          encounters:{FirstDungeon:{waves:[{spawns:[{key:'mossling'}]}]}}}};
      mount(document.querySelector('main'),window.ctx);
    });
    const select = page.getByLabel('死亡触发目标', {exact:false});
    assert.deepEqual(await select.locator('option').allTextContents(),
      ['同名怪物，请指定场景','MainWorld / mossling','FirstDungeon / mossling']);
    await assert.rejects(page.evaluate(() => window.ctx.validate()), /请指定有效的场景/);
    for (const scene of ['FirstDungeon','MainWorld']) {
      await select.selectOption({label:scene+' / mossling'});
      const saved = await page.evaluate(() => { window.ctx.validate(); return window.ctx.data.intro; });
      assert.equal(saved.scene,scene);
      assert.equal(saved.target,'mossling');
    }
    console.log('PASS story target dropdown disambiguates static and wave monsters.');
  } finally {
    await browser.close();
  }
}
run().catch(error => {console.error(error);process.exitCode=1;});
