// 悬浮卡：任务树 + 额度 + token。任务名是 agent 写的文字，一律用 textContent，不拼 HTML。
const panel = document.getElementById('panel');

function el(tag, cls, text) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
}

function render({ cards, tasks }) {
  panel.textContent = '';
  for (const c of cards.cards || []) {
    const t = tasks[c.id] || {};
    const section = el('div', 'section');
    const head = el('div', 'head');
    const left = el('div');
    left.appendChild(el('span', 'name', c.name + ' '));
    left.appendChild(el('span', 'phase', c.phase || ''));
    head.appendChild(left);
    if (t.quota?.windows?.length) {
      const q = el('div', 'quota');
      t.quota.windows.forEach((w, i) => {
        if (i) q.appendChild(document.createTextNode(' · '));
        q.appendChild(el('span', w.warn ? 'warn' : '', w.label + ' ' + w.value));
      });
      head.appendChild(q);
    }
    section.appendChild(head);
    if (t.summary) section.appendChild(el('div', 'summary', t.summary));
    for (const row of t.rows || []) {
      if (row.kind !== 'task') { section.appendChild(el('div', 'row more', row.name)); continue; }
      const line = el('div', 'row ' + row.state);
      line.style.paddingLeft = (row.depth * 12) + 'px';
      line.appendChild(el('span', 'title', row.name));
      if (row.depth > 0) line.appendChild(el('span', 'word', row.word));
      section.appendChild(line);
      if (row.depth === 0) {
        const sub = el('div', 'sub ' + row.state);
        sub.appendChild(el('span', 'title', [row.activity || row.word, row.object].filter(Boolean).join(' ')));
        const m = row.metrics;
        if (m) sub.appendChild(el('span', '', [m.cache != null ? m.cache + '%' : null, m.speed ? m.speed + ' tok/s' : null].filter(Boolean).join(' · ')));
        section.appendChild(sub);
      }
    }
    if (c.tokens) {
      const tok = el('div', 'tokens');
      tok.appendChild(el('span', '', c.tokens.label));
      tok.appendChild(el('span', '', c.tokens.today + ' / ' + c.tokens.month));
      section.appendChild(tok);
    }
    panel.appendChild(section);
  }
  // 窗口按内容收高，透明的空白不挡住下面的点击。
  window.limen.cardSize(Math.ceil(panel.getBoundingClientRect().height) + 14);
}

window.limen.onCard(render);
document.addEventListener('mouseenter', () => window.limen.cardHover(true));
document.addEventListener('mouseleave', () => window.limen.cardHover(false));
