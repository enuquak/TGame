import {review} from './review.js';
import {el,group,button} from './ui.js';

export function questReview(root,ctx) {
  review(root,'quests',ctx);
  const status = el('small');
  const copy = button('导出当前草稿',() => {
    try {
      ctx.validate();
      const draft = {section:'quests',version:ctx.version,data:ctx.data};
      const url = URL.createObjectURL(new Blob([JSON.stringify(draft,null,2)],{type:'application/json'}));
      const link = el('a');
      link.href = url;
      link.download = 'quests-draft.json';
      link.click();
      setTimeout(() => URL.revokeObjectURL(url),1000);
      status.textContent = '已导出任务条件、步骤及原工作区版本，可用于冲突对照。';
    } catch (e) { status.textContent = e.message; }
  });
  root.append(group('panel',copy,status));
}
