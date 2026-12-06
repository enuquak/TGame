import {el,field,group} from './ui.js';

const parameters = [
  ['windupMs','预警时长（毫秒）',1500],
  ['cooldownMs','冷却时长（毫秒）',3000],
  ['damage','伤害（生命值）',50],
  ['radius','落点半径（格）',1]
];

export function strikeError(strike) {
  if (strike === undefined) { return ''; }
  for (const [key,label] of parameters) {
    const value = strike?.[key];
    if (!Number.isInteger(value) || value < 1 || value > 2147483647) {
      return label + '须为 1 到 2147483647 之间的整数';
    }
  }
  return '';
}

export function strikeFields(template, change) {
  const section = el('fieldset');
  section.className = 'strike-fields';
  section.append(el('legend','首领重击'));
  const enable = el('input');
  enable.type = 'checkbox';
  enable.checked = template.heavyStrike !== undefined;
  const label = el('label');
  label.className = 'strike-toggle';
  label.append(enable, '启用预警重击');
  const fields = group('fields');
  let draft = template.heavyStrike;
  function render() {
    fields.replaceChildren();
    fields.hidden = !enable.checked;
    if (!enable.checked) { return; }
    for (const [key,title] of parameters) {
      const control = field(title,template.heavyStrike?.[key] ?? '',value => {
        template.heavyStrike ??= {};
        template.heavyStrike[key] = value;
        change();
      },'number');
      const input = control.querySelector('input');
      input.min = '1';
      input.max = '2147483647';
      input.step = '1';
      input.dataset.strike = key;
      fields.append(control);
    }
  }
  enable.onchange = () => {
    if (enable.checked) {
      template.heavyStrike = draft ?? Object.fromEntries(parameters.map(([key,,value]) => [key,value]));
    } else {
      draft = template.heavyStrike;
      delete template.heavyStrike;
    }
    render();
    change();
  };
  render();
  section.append(label,fields);
  return section;
}
