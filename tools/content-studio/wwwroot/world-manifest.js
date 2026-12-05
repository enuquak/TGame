import { definition, gridOf, resource } from './world-model.js';

function sorted(value) {
  if (Array.isArray(value)) {return value.map(sorted);}
  if (!value || typeof value!=='object') {return value;}
  return Object.fromEntries(Object.keys(value).sort().map(key=>[key,sorted(value[key])]));
}
const byKey=(a,b)=>a.key<b.key?-1:a.key>b.key?1:0;
export function sourceOf(scene) {
  return sorted({
    templates:scene.resourceTemplates ?? {},areas:scene.resourceAreas ?? {},
    points:(scene.spawns ?? []).filter(resource).toSorted(byKey)
  });
}
export async function manifest(name,source) {
  const cells=new Map();
  const scene={resourceTemplates:source.templates};
  for (const p of source.points.toSorted(byKey)) {
    const cell=gridOf(p.x)+','+gridOf(p.y);
    if (!cells.has(cell)) {cells.set(cell,[]);}
    const t=definition(scene,p);
    cells.get(cell).push({key:p.key,x:p.x,y:p.y,kind:t.kind,itemId:t.itemId,
      capacity:t.capacity,yieldQuantity:t.yieldQuantity ?? 1,refillSeconds:t.refillSeconds});
  }
  // 矩形用闭区间表达所覆盖的编辑格，覆盖大区域时无需枚举空格。
  const areaCells=Object.fromEntries(Object.entries(source.areas).map(([key,a])=>
    [key,[gridOf(a.min.x),gridOf(a.min.y),gridOf(a.max.x),gridOf(a.max.y)]]));
  const data=sorted({schema:1,scene:name,source,cells:Object.fromEntries(cells),areaCells});
  const bytes=new TextEncoder().encode(JSON.stringify(data));
  const hash=await crypto.subtle.digest('SHA-256',bytes);
  const digest=Array.from(new Uint8Array(hash),v=>v.toString(16).padStart(2,'0')).join('');
  return {...data,digest};
}
