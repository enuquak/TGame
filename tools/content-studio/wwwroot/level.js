import { el, button, group } from './ui.js';

export function mount(root, ctx) {
  const rows = Object.entries(ctx.data).map(([id, value]) => ({level:Number(id), value}));
  const errors = new Map();
  let pasteOpen = false;
  const paste = el('textarea');
  paste.setAttribute('aria-label','等级、基础攻击、升级经验三列 TSV');
  paste.placeholder = '1\t4\t100\n2\t6\t0';
  const pasteError = el('p', '', 'error');

  function validate() {
    const ids = rows.map(row => row.level);
    const max = Math.max(0, ...ids);
    let first = rows.length ? '' : '请至少保留一个等级。';
    for (const row of rows) {
      const {baseAttack, requiredExperience} = row.value;
      const issues = [];
      if (!Number.isSafeInteger(row.level) || row.level < 1) { issues.push('等级须为正整数'); }
      if (ids.indexOf(row.level) !== ids.lastIndexOf(row.level)) { issues.push('等级重复'); }
      if (!Number.isSafeInteger(baseAttack) || baseAttack < 0) { issues.push('基础攻击须为非负整数'); }
      if (row.level === max && requiredExperience !== 0) { issues.push('满级经验须为 0'); }
      if (row.level !== max && (!Number.isSafeInteger(requiredExperience) || requiredExperience <= 0)) {
        issues.push('升级经验须为正整数');
      }
      errors.get(row).textContent = issues.join(' · ');
      if (!first && issues.length) { first = '等级 ' + row.level + '：' + issues[0]; }
    }
    return first;
  }
  function applyPaste() {
    const updates = new Map();
    for (const [index, line] of paste.value.trimEnd().split(/\r?\n/).entries()) {
      const cells = line.split('\t').map(cell => cell.trim());
      const [level, baseAttack, requiredExperience] = cells.map(Number);
      if (cells.length !== 3 || cells.some(cell => !/^\d+$/.test(cell) || !Number.isSafeInteger(Number(cell))) ||
          level < 1 || updates.has(level)) {
        pasteError.textContent = '第 ' + (index + 1) + ' 行需要三个整数，等级须为正数且唯一。';
        return;
      }
      updates.set(level, {baseAttack, requiredExperience});
    }
    for (const [level, values] of updates) {
      const existing = rows.find(row => row.level === level);
      if (existing) { Object.assign(existing.value, values); }
      else { rows.push({level, value:values}); }
    }
    rows.sort((a,b) => a.level - b.level);
    paste.value = '';
    pasteError.textContent = '';
    pasteOpen = false;
    ctx.changed();
    render();
  }
  function render() {
    errors.clear();
    const add = button('＋ 新增等级', () => {
      const level = 1 + Math.max(0, ...rows.map(row => Number(row.level) || 0));
      rows.push({level, value:{baseAttack:0, requiredExperience:0}});
      ctx.changed();
      render();
      root.querySelector('tbody tr:last-child input')?.select();
    });
    const toggle = button(pasteOpen ? '收起粘贴区' : '批量粘贴', () => { pasteOpen = !pasteOpen; render(); });
    root.replaceChildren(group('bar', el('h2','等级曲线 · ' + rows.length), group('actions', toggle, add)));
    if (pasteOpen) {
      root.append(group('panel', el('h3','按等级更新或追加'), el('small','按等级、基础攻击、升级经验排列，每行三列，以制表符分隔。'),
        paste, pasteError, button('应用到草稿', applyPaste)));
    }
    const table = el('table');
    const headings = table.createTHead().insertRow();
    for (const label of ['等级','基础攻击','升级经验','行状态','操作']) { headings.append(el('th', label)); }
    const body = table.createTBody();
    rows.forEach((row, index) => {
      const tr = body.insertRow();
      for (const [target, key, title] of [[row,'level','等级'],[row.value,'baseAttack','基础攻击'],
        [row.value,'requiredExperience','升级经验']]) {
        const input = el('input');
        input.type = 'number';
        input.step = '1';
        input.value = target[key];
        input.setAttribute('aria-label','第 ' + (index + 1) + ' 行 ' + title);
        input.oninput = () => {
          target[key] = input.value === '' ? '' : Number(input.value);
          ctx.changed();
          validate();
        };
        tr.insertCell().append(input);
      }
      const error = el('span', '', 'error');
      tr.insertCell().append(error);
      errors.set(row, error);
      tr.insertCell().append(button('删除', () => {
        if (confirm('删除等级 ' + row.level + '？')) { rows.splice(index,1); ctx.changed(); render(); }
      }, 'danger'));
    });
    root.append(group('panel grid', table, el('small', '最高等级的升级经验填 0，表示满级。')));
    validate();
  }
  ctx.validate = () => {
    const error = validate();
    if (error) { throw Error(error); }
    ctx.data = Object.fromEntries(rows.map(row => [String(row.level),row.value]));
  };
  render();
}
