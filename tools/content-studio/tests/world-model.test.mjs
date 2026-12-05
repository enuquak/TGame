import {manifest,sourceOf} from '../wwwroot/world-manifest.js';
import test from 'node:test';
import assert from 'node:assert/strict';
import {brush, gatherUses, gridOf, problems, simulate} from '../wwwroot/world-model.js';

const fish={kind:'Fish',name:'银鳞鱼',itemId:'fish',capacity:1,refillSeconds:20};
const bank={name:'河岸',min:{x:-6,y:-2},max:{x:6,y:3}};
const shoal={key:'shoal',resourceTemplate:'pool',areaId:'bank',x:5,y:1};
const scene={resourceTemplates:{pool:fish},resourceAreas:{bank},spawns:[shoal]};
const refs={items:{fish:'鲜鱼'},sceneSpace:{halfExtent:100}};

test('耗尽才启动补货，到期先补再采；回看使用同一组事件',()=>{
  const events=[{time:0,count:2}];
  assert.deepEqual(simulate(fish,events,19),{remaining:0,round:1,refillAt:20,accepted:1,attempts:2,output:1});
  assert.deepEqual(simulate(fish,events,20),{remaining:1,round:2,refillAt:null,accepted:1,attempts:2,output:1});
  assert.equal(simulate({...fish,capacity:3,refillSeconds:30},[{time:0,count:1}],30).remaining,2);
  assert.equal(simulate(fish,[...events,{time:20,count:1}],20).output,2);
});

test('同名放置分场景，跨零移动保留 ID，禁放含边且优先',()=>{
  const scenes={MainWorld:structuredClone(scene),FirstDungeon:structuredClone(scene)};
  const p=scenes.MainWorld.spawns[0];
  p.x=-1;
  assert.equal(gridOf(p.x),-1);
  assert.equal(p.key,scenes.FirstDungeon.spawns[0].key);
  assert.equal(scenes.FirstDungeon.spawns[0].x,5);
  assert.deepEqual(problems(scenes,refs),[]);
  scenes.MainWorld.resourceAreas.dry={...bank,excluded:true,min:{x:-1,y:1}};
  assert.deepEqual(problems(scenes,refs).map(e=>[e.scene,e.key]),[['MainWorld','shoal']]);
  delete scenes.MainWorld.resourceTemplates.pool;
  assert.match(problems(scenes,refs)[0].message,/模板/);
});

test('同种子候选可重复，与阻挡、间距及 Gather 引用一致',()=>{
  const source={...scene,blockedCells:[{x:1,y:1}]};
  const list=brush(source,bank,8,2,99);
  assert.deepEqual(brush(source,bank,8,2,99),list);
  assert.equal(list.length,8);
  for (const [i,p] of list.entries()) {
    assert.ok(!(p.x===1 && p.y===1));
    assert.ok([...list.slice(0,i),shoal].every(c=>Math.hypot(c.x-p.x,c.y-p.y)>=2));
  }
  assert.deepEqual(gatherUses({q:{steps:[{source:'Talk',target:'fish'},{source:'Gather',target:'fish'}]}},'fish'),['q · q · 步骤 2']);
});

test('已发布版本导出摘要可重复，移动只改变对应格且保留原归档',async()=>{
  const first=await manifest('MainWorld',sourceOf(scene));
  const repeat=await manifest('MainWorld',sourceOf(structuredClone(scene)));
  assert.equal(repeat.digest,first.digest);
  const moved=structuredClone(scene);
  moved.spawns[0].x=-1;
  const next=await manifest('MainWorld',sourceOf(moved));
  assert.notEqual(next.digest,first.digest);
  assert.equal(next.cells['-1,0'][0].key,first.cells['0,0'][0].key);
  assert.equal(first.source.points[0].x,5);
  assert.deepEqual(next.areaCells.bank,[-1,-1,0,0]);
});
