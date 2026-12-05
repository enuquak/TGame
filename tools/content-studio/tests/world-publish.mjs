// 在全新的临时草稿发布 QA 布局，再调用服务器的场景加载及库存入口。
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { mkdtemp, rm } from 'node:fs/promises';
import { once } from 'node:events';
import { tmpdir } from 'node:os';
import { resolve, join } from 'node:path';
import { createInterface } from 'node:readline';

const host = resolve(process.argv[2] ?? 'tools/content-studio/bin/Debug/net10.0/ContentStudio.dll');
const temp = await mkdtemp(join(tmpdir(),'tgame-world-qa-'));
const draft = join(temp,'config');
const proc = spawn('dotnet',[host,'--config',resolve('code/server/config/server.yaml'),'--draft',draft,'--port','0'],
  {stdio:['ignore','pipe','inherit'],windowsHide:true});
const closed = once(proc,'close');
const deadline = setTimeout(()=>proc.kill(),30000);
try {
  let url;
  for await (const line of createInterface({input:proc.stdout})) {
    const match = line.match(/http:\/\/127\.0\.0\.1:\d+/);
    if (match) {url=match[0]+'/api/sections/world';break;}
  }
  assert.ok(url,'制作台未启动，请先编译 ContentStudio。');
  const initial = await fetch(url);
  assert.equal(initial.status,200,'需要宿主的 world 分区（SKED01）。');
  const {data,version}=await initial.json();
  const world=data.MainWorld;
  const shoal=world.spawns.find(p=>p.key==='shoal');
  const dungeonCopy=structuredClone(data.FirstDungeon);
  world.resourceAreas={...world.resourceAreas,bank:{name:'河岸',min:{x:-4,y:-2},max:{x:6,y:3}}};
  world.resourceTemplates={...world.resourceTemplates,pool:{kind:'Fish',name:'河岸鱼群',itemId:'fish',capacity:1,refillSeconds:20}};
  Object.assign(shoal,{x:-1,areaId:'bank'});
  world.spawns.push({key:'qa-fish',resourceTemplate:'pool',areaId:'bank',x:1,y:1});
  const put=(version,data)=>fetch(url,{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({version,data})});
  const published=await put(version,data);
  const result=await published.json();
  assert.equal(published.status,200,JSON.stringify(result));
  assert.deepEqual(result.data.FirstDungeon,dungeonCopy);
  assert.equal((await put(version,data)).status,409);
  world.resourceTemplates.pool.itemId='missing-item';
  assert.equal((await put(result.version,data)).status,422);
  assert.equal((await (await fetch(url)).json()).version,result.version);
  const check=spawnSync('dotnet',['run','--no-build','--project','code/tests/engine','--',
    '--world-resource-qa',join(draft,'server.yaml')],{stdio:'inherit',windowsHide:true,timeout:15000});
  assert.equal(check.status,0,'请先编译 code/tests/engine。');
  console.log('PASS world publication, stale version and invalid item rollback.');
} finally {
  clearTimeout(deadline);
  proc.kill();
  await closed;
  await rm(temp,{recursive:true,force:true});
}
