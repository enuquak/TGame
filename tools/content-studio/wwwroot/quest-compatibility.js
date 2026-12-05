import {el,group,button} from './ui.js';
import {post} from './review.js';

export function compatibility(root,ctx) {
  const panel = group('panel');
  panel.id = 'compatibility';
  const state = el('p');
  const rows = el('ul');
  let revision = 0;
  const check = async () => {
    const ticket = ++revision;
    try {
      const report = await post('quests','compatibility',ctx);
      if (ticket !== revision) { return; }
      let title = '允许保存到发布源';
      if (!report.hasBaseline) { title = '缺少发布基线。启动时以 --published 指定已发布的 quests.yaml。'; }
      else if (!report.canPublish) { title = '阻止发布：保留旧任务并为新玩法创建新的任务 ID。'; }
      if (report.draft) { title += ' 当前工作区为草稿，允许保存。'; }
      state.textContent = title;
      rows.replaceChildren(...report.rows.map(row => el('li',row.id + ' · ' + row.change + ' · ' + row.progress,row.blocks ? 'error' : '')));
    } catch (e) {
      if (ticket === revision) { state.textContent = e.message; }
    }
  };
  const changed = ctx.changed;
  ctx.changed = () => {
    revision++;
    rows.replaceChildren();
    state.textContent = '草稿已修改，请重新检查发布影响。';
    changed();
  };
  panel.append(group('bar',el('h2','已发布角色进度兼容性'),button('检查发布影响',check)),state,rows);
  root.append(panel);
  check();
}
