import {el,group,button} from './ui.js';
import {post} from './review.js';

export function questPreview(root,ctx,current) {
  const trace = el('ol');
  trace.id = 'trace';
  const run = button('重放权威事件',async () => {
    trace.replaceChildren();
    run.disabled = true;
    try {
      const quest = current();
      if (!quest?.value.steps.length) { throw Error('请先配置任务步骤'); }
      const steps = quest.value.steps;
      const events = [];
      function event(step,id) { return {source:step.source, target:step.target, id}; }
      if (steps[0].source === 'Gather') {
        events.push({...event(steps[0],'missing'),missingReceipt:true});
      }
      const early = steps.length > 1 ? event(steps[1],'early') : null;
      if (early) { events.push(early); }
      for (const [index,step] of steps.entries()) {
        for (let count = 0; count < step.required && events.length < 63; count++) {
          const item = event(step,'step-' + (index+1) + '-' + (count+1));
          events.push(item);
          if (!count) { events.push(item); }
        }
        if (!index && early && events.length < 64) { events.push(early); }
      }
      const reply = await post('quests','preview',ctx,{quest:quest.id,events});
      for (const row of reply.trace) {
        const outcome = row.error || (row.matched ? '命中步骤 ' + row.matched : '未命中');
        trace.append(el('li',row.input.source + ' / ' + row.input.target + ' · ' + row.input.id + ' · ' + outcome +
          ' → ' + row.targetId + ' ' + row.count + '/' + row.required + (row.completed ? ' · 完成' : '')));
      }
    } catch (e) { trace.append(el('li',e.message,'error')); }
    finally { run.disabled = false; }
  });
  run.id = 'preview';
  root.append(group('panel',group('bar',el('h2','Player 事件与进度'),run),trace));
}
