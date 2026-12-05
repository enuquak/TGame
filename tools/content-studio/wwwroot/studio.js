import { el } from './ui.js';

const sections = {
  monsters: ['怪物模板','◇','monster'], encounters: ['副本波次','▤','encounter'],
  levels: ['等级表','▦','level'], stories: ['剧情','✎','story'],
  skills: ['技能','⚔','skill'], quests: ['任务','☷','quest'], world: ['世界资源','⌖','world-resource']
};
const $ = selector => document.querySelector(selector);
let active, ctx, dirty = false, busy = false;
function state(label) {
  $('#status').textContent = label;
  $('#save').disabled = busy || !ctx || !dirty;
  $('#reload').disabled = busy;
  $('#editor').inert = busy;
  $('nav').inert = busy;
}
function message(text = '') {
  $('#message').textContent = text;
  $('#message').hidden = !text;
}
async function request(url, init) {
  const response = await fetch(url, init);
  const body = await response.json();
  if (!response.ok) { throw Error(body.error || response.statusText); }
  return body;
}
async function open(key) {
  if (busy || (dirty && !confirm('放弃当前未保存的修改？'))) { return; }
  busy = true;
  dirty = false;
  ctx = null;
  active = key;
  const [title,,moduleName] = sections[key];
  $('h1').textContent = title;
  $('#file').textContent = ['world','skills'].includes(key) ? 'scene.yaml' : key + '.yaml';
  for (const node of $('nav').children) {
    node.setAttribute('aria-current', node.dataset.key === key ? 'page' : 'false');
  }
  const root = $('#editor');
  root.replaceChildren();
  message();
  state('读取中');
  try {
    const snapshot = await request('/api/sections/' + key);
    ctx = { ...snapshot, changed() { dirty = true; state('未保存'); }, save };
    const path = './' + moduleName + '.js';
    let module;
    const probe = await fetch(path, { method: 'HEAD' });
    if (probe.ok) { module = await import(path); }
    if (module) {
      await module.mount(root, ctx);
    } else {
      rawEditor(root, ctx);
    }
    busy = false;
    state('已载入');
  } catch (error) {
    busy = false;
    ctx = null;
    message(error.message);
    state('读取失败');
  }
}
function rawEditor(root, context) {
  const label = el('label', '分区内容 · JSON');
  const area = el('textarea');
  area.value = JSON.stringify(context.data, null, 2);
  area.oninput = context.changed;
  context.validate = () => { context.data = JSON.parse(area.value); };
  label.append(area);
  root.append(label);
}
async function save() {
  if (busy || !ctx || !dirty) { return false; }
  message();
  busy = true;
  state('校验并保存中');
  try {
    await ctx.validate?.();
    const result = await request('/api/sections/' + active, {
      method:'PUT', headers:{'Content-Type':'application/json'},
      body: JSON.stringify({version:ctx.version, data:ctx.data})
    });
    ctx.version = result.version;
    ctx.refs = result.refs;
    dirty = false;
    busy = false;
    state('已保存');
    return true;
  } catch (error) {
    busy = false;
    message(error.message);
    state('未保存');
    return false;
  }
}
for (const [key,[title,icon]] of Object.entries(sections)) {
  const node = el('button');
  node.dataset.key = key;
  node.append(el('b', icon), title);
  node.onclick = () => open(key);
  $('nav').append(node);
}
$('#save').onclick = save;
$('#reload').onclick = () => open(active);
window.addEventListener('beforeunload', event => {
  if (dirty) { event.preventDefault(); event.returnValue = ''; }
});
request('/api/workspace').then(info => { $('#path').textContent = info.path; }).catch(error => message(error.message));
open('monsters');
