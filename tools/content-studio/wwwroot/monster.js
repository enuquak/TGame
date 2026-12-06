import { el, button, field, group, unique } from './ui.js';
import { strikeError, strikeFields } from './heavy-strike.js';

export function mount(root, ctx) {
  const records = Object.entries(ctx.data).map(([id, template]) => ({id, template}));
  const errors = new Map();

  function check() {
    const ids = records.map(record => record.id);
    let first = '';
    for (const record of records) {
      const {id, template} = record;
      const issues = [];
      if (!id || id.trim() !== id) { issues.push('请填写无首尾空格的模板 ID'); }
      if (ids.indexOf(id) !== ids.lastIndexOf(id)) { issues.push('模板 ID 重复'); }
      if (!String(template.name ?? '').trim()) { issues.push('请填写显示名称'); }
      if (!Number.isInteger(template.maxHp) || template.maxHp < 1) { issues.push('生命上限须为正整数'); }
      const strikeIssue = strikeError(template.heavyStrike);
      if (strikeIssue) { issues.push(strikeIssue); }
      errors.get(record).textContent = issues.join(' · ');
      if (!first && issues.length) { first = (id || '新模板') + '：' + issues[0]; }
    }
    return first;
  }
  function render(focus = false) {
    errors.clear();
    const add = button('＋ 新建怪物', () => {
      const id = unique('monster_', records.map(record => record.id));
      records.push({id, template:{name:'新怪物', maxHp:12}});
      ctx.changed();
      render(true);
    });
    root.replaceChildren(group('bar', el('h2', '模板库 · ' + records.length), add));
    if (!records.length) { root.append(el('p', '还没有怪物模板。创建首个模板后，可在副本波次中引用。', 'panel empty')); }
    for (const record of records) {
      const {template} = record;
      const heading = el('h3', template.name);
      const error = el('p', '', 'error');
      errors.set(record, error);
      const change = () => { heading.textContent = template.name; ctx.changed(); check(); };
      const remove = button('删除模板', () => {
        if (confirm('删除怪物模板 ' + record.id + '？已保存的副本引用需先调整。')) {
          records.splice(records.indexOf(record), 1);
          ctx.changed();
          render();
        }
      }, 'danger');
      root.append(group('panel', group('bar', heading, remove), group('fields',
        field('模板 ID', record.id, value => { record.id = value; change(); }),
        field('显示名称', template.name, value => { template.name = value; change(); }),
        field('生命上限', template.maxHp, value => { template.maxHp = value; change(); }, 'number')
      ), strikeFields(template, change), error));
    }
    check();
    if (focus) { root.lastElementChild.querySelector('input').select(); }
  }
  ctx.validate = () => {
    const error = check();
    if (error) { throw Error(error); }
    ctx.data = Object.fromEntries(records.map(({id, template}) => [id, template]));
  };
  render();
}
