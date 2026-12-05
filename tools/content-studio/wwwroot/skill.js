import {el, group, field} from './ui.js';
import {review} from './review.js';
import {skillPreview} from './skill-preview.js';

export function mount(root, ctx) {
  const skill = ctx.data.basic_melee;
  const fields = group('fields');
  ctx.validate = () => {
    for (const [key, value] of Object.entries(skill)) {
      if (!Number.isSafeInteger(value) || value < 1) { throw Error(key + ' 须为正整数'); }
    }
  };
  for (const [key, label] of [['attackRange','近战距离（格）'],['attackIntervalMilliseconds','攻击间隔（毫秒）'],['attackDamage','基础伤害']]) {
    if (key in skill) {
      fields.append(field(label, skill[key], value => { skill[key] = value; ctx.changed(); }, 'number'));
    }
  }
  root.append(group('panel', group('bar', el('h2','普通近战'), el('code','basic_melee')), fields));
  skillPreview(root, ctx);
  review(root, 'skills', ctx);
  if (Object.keys(ctx.refs.levels).length) {
    root.append(el('p','攻击力取自当前等级的 baseAttack，可在等级表修改。','panel'));
  }
}
