import {el, group, field, button, orderTools, unique} from './ui.js';

import {questPreview} from './quest-preview.js';
import {compatibility} from './quest-compatibility.js';
import {questReview} from './quest-review.js';

export function mount(root, ctx) {
  const list = Object.entries(ctx.data).map(([id,value]) => ({id,value}));
  const items = ctx.refs.items;
  const npcs = Object.fromEntries(Object.entries(ctx.refs.scenes).flatMap(([scene,def]) =>
    (def.spawns || []).filter(s => s.kind === 'Npc').map(s => [s.key,s.name + ' · ' + scene])));
  const dungeons = Object.fromEntries(ctx.refs.dungeons
    .filter(id => ctx.refs.encounters[id]?.waves?.length)
    .map(id => [id,'副本通关']));
  const targets = {Gather:items,Talk:npcs,DungeonCleared:dungeons};
  let selected = list[0];
  const pane = el('div');
  root.append(pane);
  function render() {
    const add = button('＋ 新任务', () => {
      selected = {id:unique('quest_',list.map(q => q.id)),value:{displayName:'新任务',steps:[]}};
      list.push(selected);
      redraw();
    });
    pane.replaceChildren(group('bar',el('h2','任务目录 · ' + list.length),add));
    if (!selected) { return; }
    const picker = el('select');
    picker.setAttribute('aria-label','选择任务');
    list.forEach((q,index) => picker.add(new Option(q.value.displayName + ' · ' + q.id,index,false,q === selected)));
    picker.onchange = () => { selected = list[Number(picker.value)]; render(); };
    const {value} = selected;
    const updateLabel = () => {
      picker.selectedOptions[0].textContent = value.displayName + ' · ' + selected.id;
      ctx.changed();
    };
    const remove = button('删除任务',() => {
      if (confirm('删除任务 ' + selected.id + '？')) {
        list.splice(list.indexOf(selected),1);
        selected = list[0];
        redraw();
      }
    },'danger');
    pane.append(group('panel',picker,group('fields',
      field('任务 ID',selected.id,v => { selected.id = v; updateLabel(); }),
      field('任务名称',value.displayName,v => { value.displayName = v; updateLabel(); })),remove));
    const append = button('＋ 添加步骤',() => {
      value.steps.push({source:'Gather',target:Object.keys(items)[0] || '',required:1}); redraw();
    });
    pane.append(group('bar',el('h2','事件顺序'),append));
    value.steps.forEach((step,index) => {
      const refs = targets[step.source] || {};
      const target = field('目标引用',step.target,v => { step.target = v; ctx.changed(); },Object.keys(refs));
      for (const option of target.querySelector('select').options) {
        option.textContent = option.value + ' · ' + (refs[option.value] || '引用缺失');
      }
      const source = field('权威事件',step.source,v => {
        step.source = v;
        step.target = Object.keys(targets[v])[0] || '';
        redraw();
      },Object.keys(targets));
      pane.append(group('panel',group('bar',el('h3','步骤 ' + (index+1)),orderTools(value.steps,index,redraw,'步骤')),
        group('fields',source,target,field('所需次数',step.required,v => { step.required = v; ctx.changed(); },'number'))));
    });
  }
  function redraw() { ctx.changed(); render(); }
  ctx.validate = () => {
    const ids = new Set();
    for (const {id,value} of list) {
      if (!id || id.trim() !== id || ids.has(id)) { throw Error('任务 ID 为空、带首尾空格或重复'); }
      ids.add(id);
      if (!value.displayName?.trim() || !value.steps.length) { throw Error(id + ' 缺少名称或步骤'); }
      for (const [i,step] of value.steps.entries()) {
        const refs = targets[step.source];
        if (!refs || !Object.hasOwn(refs,step.target) ||
            !Number.isSafeInteger(step.required) || step.required < 1) {
          throw Error(id + ' 第 ' + (i+1) + ' 步的事件、目标或次数无效');
        }
      }
    }
    ctx.data = Object.fromEntries(list.map(q => [q.id,q.value]));
  };
  render();
  questPreview(root,ctx,() => selected);
  compatibility(root,ctx);
  questReview(root,ctx);
}
