// 抽屉：角色引擎直接在网页里跑，SVG 交给浏览器画。
// 吸取 Windows 的教训：SVG 和上一帧一样就不写 DOM；窗口隐藏时停掉循环；Pixel 按需降帧。
import * as pixelLib from './engine/characters.mjs';
import * as classicLib from './engine/classic.mjs';

const SIZE = 52;
const strip = document.getElementById('strip');
const slots = new Map(); // id -> slot
let theme = null;
let frame = null;
let visible = true;
let timer = null;
let last = performance.now();
let hoverTimer = null;
let hovered = null;

const lib = () => (theme === 'classic' ? classicLib : pixelLib);
const calm = state => lib().CALM.includes(state);

function makeBot(b, index) {
  const engine = lib().createBot(b.kind, { seed: 17 + index * 31, tempo: b.tempo || 1, rim: true, look: b.look || undefined });
  return engine;
}

function rebuild() {
  strip.textContent = '';
  slots.clear();
  if (!frame) return;
  const order = frame.order || [];
  const bots = frame.bots.filter(b => b.visible).sort((a, b) => order.indexOf(a.id) - order.indexOf(b.id));
  bots.forEach((b, index) => {
    const el = document.createElement('div');
    el.className = 'bot';
    el.dataset.id = b.id;
    strip.appendChild(el);
    const slot = { id: b.id, look: b.look, seq: -1, hold: 'idle', svg: '', el, engine: makeBot(b, index) };
    slots.set(b.id, slot);
    apply(slot, b);
  });
}

function apply(slot, b) {
  if (slot.seq === b.seq) return;
  slot.seq = b.seq;
  let entry = b.entry, hold = b.hold;
  if (b.resting && lib().PHASES.includes('resting')) { entry = 'resting'; hold = 'resting'; }
  // 小样不做工作组轮换（grouped）：直接演 hold。
  if (b.grouped && !b.resting) entry = hold;
  slot.hold = hold;
  slot.engine.setState(entry, b.oneShot ? 0 : -1);
  wake();
}

function onFrame(next) {
  const layout = (f) => f ? f.theme + '|' + f.bots.filter(b => b.visible).map(b => b.id + ':' + b.look).join(',') + '|' + (f.order || []).join(',') : '';
  const changed = layout(next) !== layout(frame);
  frame = next;
  if (changed) { theme = next.theme; rebuild(); return; }
  for (const b of next.bots) { const slot = slots.get(b.id); if (slot) apply(slot, b); }
}

function fps() {
  let busy = false;
  for (const slot of slots.values()) if (!calm(slot.hold) || !calm(slot.engine.state)) busy = true;
  if (theme === 'pixel') return busy || hovered ? 15 : 10;
  const want = Math.min(30, frame?.fps || 30);
  return busy || hovered ? want : Math.min(want, 15);
}

function tick() {
  timer = null;
  if (!visible || slots.size === 0) return; // 隐藏时整个循环停掉，显示时 wake() 再起
  const now = performance.now();
  const dt = Math.min(0.25, (now - last) / 1000);
  last = now;
  for (const slot of slots.values()) {
    try {
      slot.engine.advance(dt);
      // 自己会结束的动作（finished、spawning…）落回 idle 时，接着演 agent 的 phase。
      if (slot.engine.state === 'idle' && slot.hold !== 'idle') slot.engine.setState(slot.hold, -1);
      const svg = slot.engine.svg(SIZE, 'b' + slot.id);
      if (svg !== slot.svg) { slot.svg = svg; slot.el.innerHTML = svg; }
    } catch { /* 一个角色出错只丢这一帧 */ }
  }
  timer = setTimeout(tick, 1000 / fps());
}

function wake() {
  if (timer || !visible) return;
  last = performance.now();
  timer = setTimeout(tick, 0);
}

// ---------- 指针：点击穿透、注视、悬停开卡、点一下 ----------

function botAt(x, y) {
  const el = document.elementFromPoint(x, y);
  return el?.closest?.('.bot')?.dataset.id ?? null;
}

let pointerOver = false;
let sawMouseMove = false;

function pointerAt(x, y, inside) {
  const id = inside ? botAt(x, y) : null;
  if (!!id !== pointerOver) { pointerOver = !!id; window.limen.pointer(pointerOver); }
  for (const slot of slots.values()) {
    const r = slot.el.getBoundingClientRect();
    slot.engine.setGaze(x - (r.left + r.width / 2), y - (r.top + r.height / 2));
  }
  if (id !== hovered) {
    if (hovered) window.limen.leave();
    hovered = id;
    clearTimeout(hoverTimer);
    if (id) hoverTimer = setTimeout(() => window.limen.hover(id), 400);
  }
  wake();
}

function pointerOut() {
  for (const slot of slots.values()) slot.engine.clearGaze();
  if (pointerOver) { pointerOver = false; window.limen.pointer(false); }
  if (hovered) { hovered = null; clearTimeout(hoverTimer); window.limen.leave(); }
}

document.addEventListener('mousemove', e => {
  if (!sawMouseMove) { sawMouseMove = true; window.limen.sawMouseMove(); }
  pointerAt(e.clientX, e.clientY, true);
});
document.addEventListener('mouseleave', pointerOut);

// 兜底：Mac 上不能获得焦点的面板可能收不到 mouse-moved（Swift 版为此轮询指针），
// 主进程在光标靠近抽屉时按 100 毫秒推送光标位置，走同一套逻辑。
window.limen.onCursor(c => {
  if (c.near) pointerAt(c.x, c.y, c.inside);
  else pointerOut();
});

document.addEventListener('click', e => {
  const id = botAt(e.clientX, e.clientY);
  if (id) { slots.get(id)?.engine.poke(); wake(); }
});

window.limen.onFrame(onFrame);
window.limen.onVisible(on => { visible = on; if (on) wake(); });
document.addEventListener('visibilitychange', () => { visible = !document.hidden; if (visible) wake(); });
