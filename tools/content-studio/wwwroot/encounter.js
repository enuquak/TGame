import { el, button, field, group, orderTools, unique } from './ui.js';

export function mount(root, ctx) {
  const entries = new Map(Object.entries(ctx.data));
  const scenes = [...new Set([...ctx.refs.dungeons, ...entries.keys()])];
  const templates = Object.keys(ctx.refs.templates);
  let selected = scenes[0];

  function check(scene, entry) {
    const issues = [];
    if (!ctx.refs.dungeons.includes(scene)) { issues.push('配置引用的副本场景已不存在'); }
    const waves = new Set();
    if (!entry.waves.length) { issues.push('请添加至少一个波次'); }
    entry.waves.forEach((wave, i) => {
      const prefix = '波次 ' + (i + 1);
      if (!wave.key?.trim() || waves.has(wave.key)) { issues.push(prefix + ' 的键为空或重复'); }
      waves.add(wave.key);
      const spawns = new Set();
      if (!wave.spawns.length) { issues.push(prefix + ' 缺少生成点'); }
      wave.spawns.forEach((spawn, j) => {
        const point = prefix + ' / 生成点 ' + (j + 1);
        if (!spawn.key?.trim() || spawns.has(spawn.key)) { issues.push(point + ' 的键为空或重复'); }
        spawns.add(spawn.key);
        if (!templates.includes(spawn.template)) { issues.push(point + ' 需要有效的怪物模板'); }
        if (![spawn.x, spawn.y].every(Number.isInteger)) { issues.push(point + ' 的坐标须为整数'); }
      });
    });
    return issues;
  }
  function render() {
    const entry = entries.get(selected);
    const scene = field('副本场景', selected ?? '', value => { selected = value; render(); }, scenes);
    const add = button('＋ 添加波次', () => {
      let current = entries.get(selected);
      if (!current) {
        current = {waves:[]};
        entries.set(selected, current);
      }
      current.waves.push({key:unique('wave_', current.waves.map(wave => wave.key)), spawns:[]});
      redraw();
    });
    add.disabled = !selected || !ctx.refs.dungeons.includes(selected);
    root.replaceChildren(group('panel', group('bar', el('h2','副本编排'), add), scene));
    if (!entry) {
      const hint = selected ? '此场景还没有波次。添加波次后可安排生成点。' : '工作区中尚未定义 Dungeon 场景。';
      root.append(el('p', hint, 'panel empty'));
      return;
    }
    const remove = button('移除此副本的编排', () => {
      if (confirm('移除 ' + selected + ' 的所有波次？')) { entries.delete(selected); redraw(); }
    }, 'danger');
    const errors = el('p', '', 'error');
    const updateErrors = () => { errors.textContent = check(selected, entry).join('；'); };
    const edit = (object, key, value) => { object[key] = value; ctx.changed(); updateErrors(); };
    root.append(group('bar', el('h2', '波次顺序 · ' + entry.waves.length), remove), errors);
    entry.waves.forEach((wave, i) => {
      const addSpawn = button('＋ 生成点', () => {
        wave.spawns.push({key:unique('spawn_', wave.spawns.map(spawn => spawn.key)),
          template:templates[0] ?? '', x:0, y:0});
        redraw();
      });
      addSpawn.disabled = !templates.length;
      const card = group('panel wave',
        group('bar', el('h3','波次 ' + (i + 1)), orderTools(entry.waves, i, redraw, '波次 ' + (i + 1))),
        field('波次键', wave.key, value => edit(wave, 'key', value)));
      wave.spawns.forEach((spawn, j) => {
        const template = field('怪物模板', spawn.template, value => edit(spawn, 'template', value), templates);
        for (const option of template.querySelector('select').options) {
          const definition = ctx.refs.templates[option.value];
          if (definition?.name) { option.textContent = definition.name + ' · ' + option.value; }
        }
        card.append(group('spawn',
          field('生成点键', spawn.key, value => edit(spawn, 'key', value)), template,
          field('坐标 X', spawn.x, value => edit(spawn, 'x', value), 'number'),
          field('坐标 Y', spawn.y, value => edit(spawn, 'y', value), 'number'),
          orderTools(wave.spawns, j, redraw, '生成点 ' + (j + 1))));
      });
      card.append(addSpawn);
      if (!templates.length) { card.append(el('small','请先在怪物模板页建立并保存一个模板。')); }
      root.append(card);
    });
    updateErrors();
  }
  function redraw() { ctx.changed(); render(); }
  ctx.validate = () => {
    for (const [scene, entry] of entries) {
      const problems = check(scene, entry);
      if (problems.length) { selected = scene; render(); throw Error(scene + '：' + problems[0]); }
    }
    ctx.data = Object.fromEntries(entries);
  };
  render();
}
