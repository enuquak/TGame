import {el, group, field, button} from './ui.js';
import {post} from './review.js';

export function skillPreview(root, ctx) {
  const targets = Object.entries(ctx.refs.scenes).flatMap(([scene,definition]) =>
    (definition.spawns || []).filter(s => s.kind === 'Monster').map(s => ({scene, key:s.key, name:s.name})));
  const labels = targets.map(t => t.scene + ' / ' + t.key + ' · ' + t.name);
  let selected = Math.max(0, targets.findIndex(t => t.key === 'mossling'));
  const levels = Object.keys(ctx.refs.levels);
  let level = Number(levels[0] || 1);
  const controls = group('fields', field('目标生成点', labels[selected] || '', value => { selected = labels.indexOf(value); }, labels));
  if (levels.length) {
    controls.append(field('角色等级',level,value => { level = Number(value); },levels));
  }
  let rangeCheck = false;
  controls.append(field('预演场景','三击与重放',value => { rangeCheck = value === '距离检查'; },['三击与重放','距离检查']));
  const trace = el('ol');
  trace.id = 'trace';
  const run = button('运行近战预演', async () => {
    run.disabled = true;
    trace.replaceChildren();
    try {
      const {scene,key} = targets[selected];
      const result = await post('skills','preview',ctx,{scene,target:key,level,rangeCheck});
      for (const row of result.trace) {
        const hp = row.hit || row.dead ? ' · HP ' + row.hp + '/' + row.maxHp : '';
        trace.append(el('li', row.ms + ' ms · ' + row.action + ' · ' + row.reason + hp));
      }
    } catch (e) { trace.append(el('li',e.message,'error')); }
    finally { run.disabled = false; }
  });
  run.id = 'preview';
  run.disabled = !targets.length;
  root.append(group('panel', group('bar',el('h2','Scene 攻击回执'),run),controls,trace));
}
