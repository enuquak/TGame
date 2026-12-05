export const kinds = { Tree: '树', Grass: '草', Fish: '鱼' };
export const gridSize = 8;
export const gridOf = n => Math.floor(n / gridSize);
export const id = prefix => prefix + '-' + crypto.randomUUID();
const integer = n => Number.isInteger(n) && Math.abs(n) <= 2147483647;
const positive = n => integer(n) && n > 0;
const own = (obj, key) => Object.hasOwn(obj ?? {}, key);
export function definition(scene, point) {
  return point.resourceTemplate ? scene.resourceTemplates?.[point.resourceTemplate] : point;
}
export const resource = point => Boolean(point.resourceTemplate || own(kinds, point.kind));
export function contains(area, point) {
  return point.x >= area.min.x && point.x <= area.max.x && point.y >= area.min.y && point.y <= area.max.y;
}
export function problems(scenes, refs) {
  const errors = [];
  const extent = refs.sceneSpace?.halfExtent ?? refs.halfExtent ?? 100;
  const inside = p => p && integer(p.x) && integer(p.y) && Math.abs(p.x) <= extent && Math.abs(p.y) <= extent;
  for (const [name, scene] of Object.entries(scenes)) {
    const areas = scene.resourceAreas ?? {};
    const seen = new Set();
    const add = (key, message) => errors.push({scene:name, key, message});
    function checkTemplate(key, t) {
      if (!own(kinds,t.kind) || !t.name?.trim() || !own(refs.items,t.itemId)) { add(key,'检查类型、名称及物品引用'); }
      if (![t.capacity,t.refillSeconds,t.yieldQuantity ?? 1].every(positive)) { add(key,'容量、产量、补货秒数须为正整数'); }
    }
    for (const [key,t] of Object.entries(scene.resourceTemplates ?? {})) { checkTemplate(key,t); }
    for (const [key,a] of Object.entries(areas)) {
      if (!a.name?.trim() || !inside(a.min) || !inside(a.max) || a.min.x >= a.max.x || a.min.y >= a.max.y) {
        add(key,'矩形须有名称，两个角均在界内且宽高大于零');
      }
    }
    for (const p of scene.spawns ?? []) {
      if (!p.key || seen.has(p.key)) { add(p.key,'重复或缺少放置 key'); }
      seen.add(p.key);
      if (!resource(p)) { continue; }
      if (p.resourceTemplate && !own(scene.resourceTemplates,p.resourceTemplate)) { add(p.key,'资源模板不存在'); }
      if (!p.resourceTemplate) { checkTemplate(p.key,p); }
      const where = ' (' + p.x + ', ' + p.y + ')';
      if (!inside(p) || scene.blockedCells?.some(c => c.x === p.x && c.y === p.y)) { add(p.key,'越界或位于阻挡格' + where); }
      if (Object.values(areas).some(a => a.min && a.max && a.excluded && contains(a,p))) { add(p.key,'位于禁放区' + where); }
      if (p.areaId && (!own(areas,p.areaId) || areas[p.areaId].excluded || !contains(areas[p.areaId],p))) {
        add(p.key,'放置点不在所引用的区域内' + where);
      }
    }
  }
  return errors;
}

export function simulate(template, events, time) {
  let remaining = template.capacity, round = 1, refillAt = null, accepted = 0, attempts = 0;
  function advance(t) {
    if (refillAt !== null && t >= refillAt) {
      remaining = template.capacity;
      round++;
      refillAt = null;
    }
  }
  for (const e of events) {
    if (e.time > time) { break; }
    advance(e.time);
    const count = Math.min(e.count,remaining);
    remaining -= count;
    accepted += count;
    attempts += e.count;
    if (count && !remaining) { refillAt = e.time + template.refillSeconds; }
  }
  advance(time);
  return {remaining,round,refillAt,accepted,attempts,output:accepted * (template.yieldQuantity ?? 1)};
}

export function brush(scene, area, count, distance, seed) {
  const candidates = [];
  const occupied = (scene.spawns ?? []).map(p => ({x:p.x,y:p.y}));
  const excluded = Object.values(scene.resourceAreas ?? {}).filter(a => a.excluded);
  let state = seed >>> 0;
  function sample(lo,hi) {
    state = (Math.imul(1664525,state) + 1013904223) >>> 0;
    return lo + Math.floor(state / 4294967296 * (hi-lo+1));
  }
  for (let i = 0; i < 2000 && candidates.length < count; i++) {
    const p = {x:sample(area.min.x,area.max.x),y:sample(area.min.y,area.max.y)};
    if (excluded.some(a => contains(a,p)) || scene.blockedCells?.some(c => c.x === p.x && c.y === p.y)) { continue; }
    if (occupied.some(c => Math.hypot(c.x-p.x,c.y-p.y) < distance)) { continue; }
    candidates.push(p);
    occupied.push(p);
  }
  return candidates;
}

export function gatherUses(quests,itemId) {
  return Object.entries(quests ?? {}).flatMap(([key,q]) =>
    (q.steps ?? []).flatMap((step,i) => step.source === 'Gather' && step.target === itemId
      ? [key + ' · ' + (q.displayName ?? key) + ' · 步骤 ' + (i+1)] : []));
}
