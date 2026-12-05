import { el, button, field, group, orderTools, unique } from './ui.js';

export function mount(root, ctx) {
  const stories = new Map(Object.entries(ctx.data));
  let selected = stories.keys().next().value;
  let previewIndex = null;

  function redraw() {
    previewIndex = null;
    ctx.changed();
    render();
  }

  function render() {
    const ids = [...stories.keys()];
    const picker = field('剧情 ID', selected ?? '', id => {
      selected = id;
      previewIndex = null;
      render();
    }, ids);
    const add = button('新增剧情', () => {
      selected = unique('story_', ids);
      stories.set(selected, {trigger:'monsterDeath', target:'mossling', steps:[{kind:'text', text:''}]});
      redraw();
    });
    root.replaceChildren(group('panel', group('bar', el('h2', '剧情'), add), picker));
    const story = stories.get(selected);
    if (!story) { return; }

    root.append(group('panel', el('h3', '怪物死亡'),
      field('怪物生成点键', story.target, value => { story.target = value; ctx.changed(); })));
    const addStep = kind => {
      story.steps.push(kind === 'text' ? {kind, text:''} : {kind, cue:'spotlight'});
      redraw();
    };
    root.append(group('bar', el('h3', '时间线'),
      group('actions', button('添加台词', () => addStep('text')), button('添加聚光', () => addStep('cue')))));
    story.steps.forEach((step, index) => {
      const label = '步骤 ' + (index + 1);
      const card = group('panel', group('bar', el('h3', label), orderTools(story.steps, index, redraw, label)));
      if (step.kind === 'text') {
        const area = el('textarea');
        area.value = step.text;
        area.setAttribute('aria-label', label + ' 台词');
        area.oninput = () => { step.text = area.value; ctx.changed(); };
        card.append(area);
      } else {
        card.append(field('舞台动作', step.cue, value => { step.cue = value; ctx.changed(); }, ['spotlight']));
      }
      root.append(card);
    });

    const preview = button('预览时间线', () => { previewIndex = 0; render(); });
    preview.disabled = !story.steps.length;
    root.append(preview);
    if (previewIndex === null) { return; }
    const step = story.steps[previewIndex];
    const caption = step.kind === 'text' ? step.text : '一束光照亮了战场。';
    const stage = el('p', caption);
    stage.setAttribute('role', 'status');
    stage.style.cssText = 'padding:2rem;text-align:center;color:white;background:#253a34';
    if (step.kind === 'cue') {
      stage.style.background = 'radial-gradient(ellipse at center, #967032, #253a34 70%)';
      if (!matchMedia('(prefers-reduced-motion: reduce)').matches) {
        stage.animate([{opacity:.4}, {opacity:1}], 550);
      }
    }
    const last = previewIndex + 1 === story.steps.length;
    root.append(group('panel', el('h3', '预览 · ' + (previewIndex + 1) + ' / ' + story.steps.length), stage,
      button(last ? '结束预览' : '下一步', () => { previewIndex = last ? null : previewIndex + 1; render(); })));
  }

  ctx.validate = () => {
    for (const [id, story] of stories) {
      if (!id.trim() || story.trigger !== 'monsterDeath' || !story.target.trim() || !story.steps.length) {
        throw Error(id + ' 需要死亡触发、怪物生成点键和至少一个步骤。');
      }
      for (const [index, step] of story.steps.entries()) {
        const text = step.kind === 'text' && step.text?.trim() && step.cue === undefined;
        const cue = step.kind === 'cue' && step.cue === 'spotlight' && step.text === undefined;
        if (!text && !cue) { throw Error(id + ' 的步骤 ' + (index + 1) + ' 无效。'); }
      }
    }
    ctx.data = Object.fromEntries(stories);
  };
  render();
}
