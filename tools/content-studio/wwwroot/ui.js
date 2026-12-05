export function el(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) { node.textContent = text; }
  if (className) { node.className = className; }
  return node;
}
export function button(text, action, style) {
  const node = el('button', text, style);
  node.type = 'button';
  node.onclick = action;
  return node;
}
export function field(title, value, change, options) {
  const label = el('label', title);
  const control = el(Array.isArray(options) ? 'select' : 'input');
  if (Array.isArray(options)) {
    for (const choice of options) { control.add(new Option(choice, choice)); }
    if (!options.includes(String(value))) { control.add(new Option(String(value) || '请选择', value)); }
  } else {
    control.type = options || 'text';
  }
  control.value = value;
  control.oninput = () => change(control.type === 'number' && control.value !== '' ? Number(control.value) : control.value);
  label.append(control);
  return label;
}
export function group(className, ...nodes) {
  const node = el('div', undefined, className);
  node.append(...nodes);
  return node;
}
export function unique(prefix, keys) {
  let index = 1;
  while (keys.includes(prefix + index)) { index++; }
  return prefix + index;
}
export function orderTools(list, index, redraw, label) {
  const tools = group('tools');
  for (const [delta, title] of [[-1,'上移'],[1,'下移']]) {
    const dest = index + delta;
    const move = button(title, () => {
      [list[dest], list[index]] = [list[index], list[dest]];
      redraw();
    });
    move.disabled = dest < 0 || dest >= list.length;
    move.setAttribute('aria-label', title + label);
    tools.append(move);
  }
  tools.append(button('删除', () => {
    if (confirm('删除' + label + '？')) { list.splice(index, 1); redraw(); }
  }, 'danger'));
  return tools;
}
