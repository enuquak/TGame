// 对已接入 HM01 的制作台运行。启动器须传 --draft 指向临时副本。
const assert = require('node:assert/strict');
const {chromium} = require('playwright');
const fs = require('node:fs');
const path = require('node:path');

async function check() {
  const base = process.env.STUDIO_URL;
  assert.ok(base,'请设置 STUDIO_URL');
  const {path:entry} = await (await fetch(base + '/api/workspace')).json();
  assert.ok(fs.existsSync(path.join(path.dirname(entry),'.content-studio-draft')),'短测需要独立草稿副本');
  const endpoint = base + '/api/sections/monsters';
  const initial = (await (await fetch(endpoint)).json()).data;
  const browser = await chromium.launch({channel:process.env.C05_BROWSER || 'chrome'});
  try {
    const page = await browser.newPage();
    await page.goto(base);
    const card = page.locator('.panel').filter({has:page.locator('input')}).filter({
      has:page.getByRole('heading',{name:initial.reedwarden.name,exact:true})
    });
    const toggle = card.getByLabel('启用预警重击');
    await toggle.check();
    const damage = card.locator('[data-strike=damage]');
    await damage.fill('0');
    await page.locator('#save').click();
    await page.locator('#message').filter({hasText:'整数'}).waitFor();
    async function save() {
      const completed = page.waitForResponse(r => r.url() === endpoint && r.request().method() === 'PUT');
      await page.locator('#save').click();
      assert.equal((await completed).status(),200);
      await page.locator('#status').filter({hasText:'已保存'}).waitFor();
    }
    await damage.fill('37');
    await save();
    await page.reload();
    assert.equal(await damage.inputValue(),'37');
    const edited = (await (await fetch(endpoint)).json()).data;
    assert.deepEqual(edited.reedling,initial.reedling);
    await toggle.uncheck();
    await save();
    const cleared = (await (await fetch(endpoint)).json()).data;
    assert.ok(!Object.hasOwn(cleared.reedwarden,'heavyStrike'));
    console.log('PASS heavyStrike validation, save, reload and removal.');
  } finally {
    await browser.close();
  }
}
check().catch(error => { console.error(error.message); process.exitCode = 1; });
