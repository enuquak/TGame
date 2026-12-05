import {el, button, group} from './ui.js';

export async function post(key, action, ctx, extra = {}) {
  await ctx.validate?.();
  const response = await fetch('/api/sections/' + key + '/' + action, {
    method:'POST', headers:{'Content-Type':'application/json'},
    body:JSON.stringify({version:ctx.version, data:ctx.data, ...extra})
  });
  const reply = await response.json();
  if (!response.ok) { throw Error(reply.error || response.statusText); }
  return reply;
}
export function review(root, key, ctx) {
  const diff = el('pre');
  diff.style.whiteSpace = 'pre-wrap';
  const check = button('检查保存差异', async () => {
    try {
      const result = await post(key,'review',ctx);
      diff.textContent = result.diff;
    } catch (e) { diff.textContent = e.message; }
  });
  root.append(group('panel', check, diff));
}
