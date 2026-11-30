// Limen 的 Mac Electron 小样（E0）：透明置顶的抽屉窗口 + 悬浮卡，Core 走 bridge 的 Helper 子进程。
// 只读 Core 的设置，不调 set 和 setDrawer；不做自动更新。
const { app, BrowserWindow, Tray, Menu, nativeImage, ipcMain, screen, powerMonitor, clipboard } = require('electron');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { Helper } = require('./helper');

const SELF_TEST = process.argv.includes('--self-test');
const SLOT = 60;      // 每个角色占的高度（点）
const WIDTH = 76;     // 抽屉宽度
const CARD_W = 340;
const CARD_H = 420;

const MODES = {
  level: ['screen-saver', 'pop-up-menu', 'floating', 'status'],
};
const DEFAULT_MODE = { level: 'screen-saver', fullScreen: true, panel: true, top: false, skipTransform: true };

let helper = null;
let drawer = null;
let card = null;
let tray = null;
let mode = { ...DEFAULT_MODE };
let lastFrame = null;
let cardBot = null;     // null：没开；'all'：全员卡；其他：单角色
let shown = true;
const startedAt = Date.now();
const log = [];

// 日志会进“复制诊断信息”，所以只留到第一个路径或引号之前（Core 的错误是“类型名: 消息”，消息里可能带路径）。
function safe(text) {
  const cut = String(text).search(/['"\/\\]/);
  return (cut >= 0 ? String(text).slice(0, cut) : String(text)).slice(0, 120).trim();
}

function note(line, error) {
  const detail = error ? ' ' + (error.code ? error.code + ' ' : '') + safe(error.message ?? error) : '';
  const stamped = new Date().toISOString().slice(11, 19) + ' ' + safe(line) + detail;
  log.push(stamped);
  if (log.length > 200) log.shift();
  if (!app.isPackaged || SELF_TEST) console.log(stamped);
  // 开发时 stdout 被缓冲，另写一份到文件。
  if (!app.isPackaged && process.env.LIMEN_ELECTRON_LOG) { try { fs.appendFileSync(process.env.LIMEN_ELECTRON_LOG, stamped + '\n'); } catch { /* 只是调试 */ } }
}

// ---------- Helper 的位置和隔离 ----------

function helperPath() {
  if (process.env.LIMEN_HELPER) return process.env.LIMEN_HELPER;
  const name = process.platform === 'win32' ? 'AgentIslandHelper.exe' : 'AgentIslandHelper';
  if (app.isPackaged) return path.join(process.resourcesPath, 'helper', name);
  return path.resolve(__dirname, '../../bridge/Helper/bin/Debug/net10.0', name);
}

// 开发和自检时必须隔离到假目录：Core 启动会跑迁移和额度刷新，不能碰真实的 home。
function isolatedRoot() {
  if (process.env.LIMEN_ELECTRON_ROOT) return process.env.LIMEN_ELECTRON_ROOT;
  if (SELF_TEST) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'limen-electron-selftest-'));
    return dir;
  }
  return null;
}

function makeHelper() {
  const root = isolatedRoot();
  if (!app.isPackaged && !root) {
    throw new Error('开发模式必须设置 LIMEN_ELECTRON_ROOT（隔离目录），不能用真实数据');
  }
  const env = { ...process.env };
  if (root) env.LIMEN_ROOT = root;
  return new Helper({ path: helperPath(), env, root, onLog: note });
}

// ---------- 窗口方式（给同学切换着试） ----------

function modeFile() { return path.join(app.getPath('userData'), 'window-mode.json'); }

function loadMode() {
  try { mode = { ...DEFAULT_MODE, ...JSON.parse(fs.readFileSync(modeFile(), 'utf8')) }; } catch { mode = { ...DEFAULT_MODE }; }
}

function saveMode() {
  try { fs.mkdirSync(path.dirname(modeFile()), { recursive: true }); fs.writeFileSync(modeFile(), JSON.stringify(mode)); } catch { /* 只是偏好 */ }
}

function targetDisplay() {
  const all = screen.getAllDisplays();
  return all.find(d => d.internal) || screen.getPrimaryDisplay();
}

function visibleBots() {
  if (!lastFrame) return [];
  const order = lastFrame.order || [];
  return lastFrame.bots
    .filter(b => b.visible)
    .sort((a, b) => order.indexOf(a.id) - order.indexOf(b.id));
}

function drawerBounds() {
  const d = targetDisplay();
  const count = Math.max(1, visibleBots().length);
  const height = count * SLOT + 16;
  const side = lastFrame?.side === 'right' ? 'right' : 'left';
  const area = mode.top ? d.bounds : d.workArea;
  const x = side === 'right' ? area.x + area.width - WIDTH : area.x;
  let y;
  if (mode.top) y = d.bounds.y;
  else if (lastFrame?.pinnedTop != null) y = area.y + lastFrame.pinnedTop;
  else y = Math.round(area.y + (area.height - height) * (lastFrame?.offset ?? 0.4));
  y = Math.max(d.bounds.y, Math.min(y, d.bounds.y + d.bounds.height - height));
  return { x: Math.round(x), y: Math.round(y), width: WIDTH, height };
}

function applyMode(win) {
  win.setAlwaysOnTop(true, mode.level);
  win.setVisibleOnAllWorkspaces(true, { visibleOnFullScreen: mode.fullScreen, skipTransformProcessType: mode.skipTransform });
}

function createDrawer() {
  drawer = new BrowserWindow({
    ...drawerBounds(),
    type: process.platform === 'darwin' && mode.panel ? 'panel' : undefined,
    transparent: true,
    frame: false,
    resizable: false,
    movable: false,
    hasShadow: false,
    focusable: false,
    skipTaskbar: true,
    show: false,
    backgroundColor: '#00000000',
    enableLargerThanScreen: true,
    acceptFirstMouse: true,
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      contextIsolation: true,
      sandbox: false,
      backgroundThrottling: true,
    },
  });
  applyMode(drawer);
  drawer.setIgnoreMouseEvents(true, { forward: true });
  drawer.loadFile(path.join(__dirname, 'drawer.html'));
  drawer.once('ready-to-show', () => { if (shown) drawer.showInactive(); });
}

function createCard() {
  card = new BrowserWindow({
    width: CARD_W, height: CARD_H,
    type: process.platform === 'darwin' && mode.panel ? 'panel' : undefined,
    transparent: true, frame: false, resizable: false, movable: false, hasShadow: true,
    focusable: false, skipTaskbar: true, show: false, backgroundColor: '#00000000', acceptFirstMouse: true,
    webPreferences: { preload: path.join(__dirname, 'preload.js'), contextIsolation: true, sandbox: false },
  });
  applyMode(card);
  card.loadFile(path.join(__dirname, 'card.html'));
}

function rebuildWindows() {
  cardBot = null;
  drawer?.destroy(); card?.destroy();
  createDrawer(); createCard();
}

function placeDrawer() {
  if (!drawer || drawer.isDestroyed()) return;
  const want = drawerBounds();
  const have = drawer.getBounds();
  if (want.x !== have.x || want.y !== have.y || want.height !== have.height) drawer.setBounds(want);
}

// ---------- 轮询 frame ----------

let polling = false;
async function poll() {
  if (polling || !helper || helper.status !== 'running') return;
  polling = true;
  try {
    const frame = await helper.call({
      method: 'frame',
      now: (Date.now() - startedAt) / 1000,
      shown,
      cardOpen: cardBot !== null,
      cardBot: cardBot && cardBot !== 'all' ? cardBot : null,
      bubbles: [],
      dismissed: [],
    });
    if (frame.error) { note('frame error:', frame.error); return; }
    const layoutChanged = !lastFrame || JSON.stringify(visibleBots().map(b => b.id)) !==
      JSON.stringify(frame.bots.filter(b => b.visible).map(b => b.id)) || lastFrame.side !== frame.side;
    lastFrame = frame;
    if (layoutChanged) placeDrawer();
    drawer?.webContents.send('frame', frame);
  } catch (error) {
    note('poll:', error);
  } finally {
    polling = false;
  }
}

// ---------- 悬浮卡 ----------

async function openCard(id) {
  if (!card || card.isDestroyed()) return;
  cardBot = id;
  const d = targetDisplay();
  const b = drawer.getBounds();
  const right = lastFrame?.side === 'right';
  const x = right ? b.x - CARD_W - 4 : b.x + b.width + 4;
  const y = Math.max(d.workArea.y, Math.min(b.y, d.workArea.y + d.workArea.height - CARD_H));
  card.setBounds({ x, y, width: CARD_W, height: CARD_H });
  await sendCard();
  // 等 Helper 期间卡可能已经被关掉或换了角色。
  if (cardBot !== id || !card || card.isDestroyed()) return;
  card.showInactive();
  if (tray) buildMenu();
}

async function sendCard() {
  if (!cardBot || !helper || helper.status !== 'running') return;
  try {
    const cards = await helper.call({ method: 'card', id: cardBot === 'all' ? null : cardBot });
    const ids = (cards.cards || []).map(c => c.id);
    const tasks = {};
    for (const id of ids) tasks[id] = await helper.call({ method: 'tasks', id });
    card.webContents.send('card', { cards, tasks, chinese: lastFrame?.chinese === true });
  } catch (error) {
    note('card:', error);
  }
}

function closeCard() {
  const wasOpen = cardBot !== null;
  cardBot = null;
  if (card && !card.isDestroyed()) card.hide();
  if (tray && wasOpen) buildMenu();
}

// ---------- 托盘 ----------

function trayImage() {
  // 16×16 的小机器人头，作为 template image（只用 alpha）。
  const size = 16, buf = Buffer.alloc(size * size * 4);
  const on = (x, y) => {
    const head = x >= 2 && x <= 13 && y >= 4 && y <= 13;
    const eye = (x === 5 || x === 6 || x === 9 || x === 10) && (y === 7 || y === 8);
    const antenna = (x === 7 || x === 8) && y >= 1 && y <= 3;
    return (head && !eye) || antenna;
  };
  for (let y = 0; y < size; y++) for (let x = 0; x < size; x++) {
    const i = (y * size + x) * 4;
    if (on(x, y)) { buf[i] = 0; buf[i + 1] = 0; buf[i + 2] = 0; buf[i + 3] = 255; }
  }
  const image = nativeImage.createFromBitmap(buf, { width: size, height: size });
  image.setTemplateImage(true);
  return image;
}

function buildMenu() {
  const levelItems = MODES.level.map(level => ({
    label: level, type: 'radio', checked: mode.level === level,
    click: () => { mode.level = level; saveMode(); applyMode(drawer); applyMode(card); buildMenu(); },
  }));
  const menu = Menu.buildFromTemplate([
    { label: 'Limen Electron 小样 ' + app.getVersion(), enabled: false },
    { type: 'separator' },
    { label: shown ? '隐藏抽屉' : '显示抽屉', click: () => setShown(!shown) },
    cardBot ? { label: '关闭卡片', click: () => closeCard() } : { label: '打开全员卡', click: () => openCard('all') },
    { type: 'separator' },
    { label: '窗口层级（测试用）', submenu: levelItems },
    {
      label: '全屏应用上也显示', type: 'checkbox', checked: mode.fullScreen,
      click: () => { mode.fullScreen = !mode.fullScreen; saveMode(); applyMode(drawer); applyMode(card); buildMenu(); },
    },
    {
      label: '全屏设置时不切换进程类型（skipTransformProcessType）', type: 'checkbox', checked: mode.skipTransform,
      click: () => { mode.skipTransform = !mode.skipTransform; saveMode(); applyMode(drawer); applyMode(card); buildMenu(); },
    },
    {
      label: '用 panel 类型窗口（会重建窗口）', type: 'checkbox', checked: mode.panel,
      click: () => { mode.panel = !mode.panel; saveMode(); rebuildWindows(); buildMenu(); },
    },
    {
      label: '贴到屏幕最上沿（试刘海）', type: 'checkbox', checked: mode.top,
      click: () => { mode.top = !mode.top; saveMode(); placeDrawer(); buildMenu(); },
    },
    { label: '恢复默认窗口方式', click: () => { mode = { ...DEFAULT_MODE }; saveMode(); rebuildWindows(); buildMenu(); } },
    { type: 'separator' },
    { label: '复制诊断信息', click: () => copyDiagnostic() },
    { type: 'separator' },
    { label: '退出', click: () => app.quit() },
  ]);
  tray.setContextMenu(menu);
}

function setShown(value) {
  shown = value;
  if (shown) { drawer.showInactive(); drawer.webContents.send('visible', true); }
  else { closeCard(); drawer.hide(); drawer.webContents.send('visible', false); }
  buildMenu();
}

// ---------- 诊断：只有数字和状态，不含路径、标题和任务名 ----------

async function diagnostic() {
  const metrics = app.getAppMetrics().map(m => ({
    type: m.type,
    cpuPercent: Math.round(m.cpu.percentCPUUsage * 10) / 10,
    memoryMB: Math.round(m.memory.workingSetSize / 1024),
  }));
  let helperMemoryMB = null;
  let version = null;
  try { version = await helper.call({ method: 'version' }); } catch { /* 留空 */ }
  try {
    if (helper?.child?.pid && process.platform !== 'win32') {
      const { execFileSync } = require('child_process');
      const rss = execFileSync('ps', ['-o', 'rss=', '-p', String(helper.child.pid)], { encoding: 'utf8' });
      helperMemoryMB = Math.round(Number(rss.trim()) / 1024);
    }
  } catch { /* 留空 */ }
  const displays = screen.getAllDisplays().map(d => ({
    internal: d.internal, scale: d.scaleFactor, bounds: d.bounds, workArea: d.workArea,
  }));
  return {
    app: app.getVersion(),
    electron: process.versions.electron,
    os: process.platform + ' ' + os.release() + ' ' + process.arch + (process.getSystemVersion ? ' (' + process.getSystemVersion() + ')' : ''),
    uptimeSeconds: Math.round((Date.now() - startedAt) / 1000),
    mode,
    shown,
    displays,
    drawerWanted: drawerBounds(),
    drawerActual: drawer && !drawer.isDestroyed() ? drawer.getBounds() : null,
    drawerVisible: drawer && !drawer.isDestroyed() ? drawer.isVisible() : false,
    pointer: { sawMouseMove, cursorPolls, lastCursorInside },
    bots: visibleBots().map(b => ({ id: b.id, phase: b.phase })),
    helper: { status: helper?.status, restarts: helper?.restarts, core: version?.core, runtime: version?.runtime, arch: version?.arch, memoryMB: helperMemoryMB },
    processes: metrics,
    log: log.slice(-20).map(line => line.replace(/\/Users\/[^\s/]+/g, '~')),
  };
}

async function copyDiagnostic() {
  clipboard.writeText(JSON.stringify(await diagnostic(), null, 2));
}

// ---------- IPC ----------

let sawMouseMove = false;
let cursorPolls = 0;
let lastCursorInside = false;
ipcMain.on('saw-mousemove', () => { sawMouseMove = true; });

// 光标兜底：靠近抽屉（外扩 150 点）时每 100 毫秒把位置推给渲染进程；离开时推一次 near:false。
let cursorNear = false;
let cardHoveredByPoll = false;
function pollCursor() {
  if (!shown || !drawer || drawer.isDestroyed()) return;
  // 卡片同理：非活动窗口可能收不到 mouseenter/mouseleave，按光标位置判断是不是停在卡上。
  if (cardBot && card && !card.isDestroyed() && card.isVisible()) {
    const c = card.getBounds(), q = screen.getCursorScreenPoint();
    const onCard = q.x >= c.x && q.x < c.x + c.width && q.y >= c.y && q.y < c.y + c.height;
    if (onCard !== cardHoveredByPoll) {
      cardHoveredByPoll = onCard;
      cardHovered = onCard;
      if (!onCard) setTimeout(() => { if (!cardHovered) closeCard(); }, 350);
    }
  } else {
    cardHoveredByPoll = false;
  }
  // 开发时可以用 LIMEN_ELECTRON_FAKE_CURSOR="x,y"（相对抽屉左上角）模拟光标，验证悬停开卡这条路。
  const fake = !app.isPackaged && process.env.LIMEN_ELECTRON_FAKE_CURSOR ? process.env.LIMEN_ELECTRON_FAKE_CURSOR.split(",").map(Number) : null;
  const real = screen.getCursorScreenPoint();
  const p = fake ? { x: drawer.getBounds().x + fake[0], y: drawer.getBounds().y + fake[1] } : real;
  const b = drawer.getBounds();
  const margin = 150;
  const near = p.x >= b.x - margin && p.x <= b.x + b.width + margin && p.y >= b.y - margin && p.y <= b.y + b.height + margin;
  if (!app.isPackaged && process.env.LIMEN_ELECTRON_LOG && cursorPolls === 0 && !pollCursor.once) { pollCursor.once = true; note('cursor ' + p.x + ',' + p.y + ' drawer ' + [b.x, b.y, b.width, b.height].join(' ')); }
  if (!near && !cursorNear) return;
  cursorNear = near;
  const inside = p.x >= b.x && p.x < b.x + b.width && p.y >= b.y && p.y < b.y + b.height;
  lastCursorInside = inside;
  cursorPolls++;
  drawer.webContents.send('cursor', { near, inside, x: p.x - b.x, y: p.y - b.y });
  if (!app.isPackaged && inside !== pollCursor.lastInside) { pollCursor.lastInside = inside; note('cursor inside=' + inside + ' at ' + (p.x - b.x) + ',' + (p.y - b.y)); }
}

ipcMain.on('pointer', (_e, over) => {
  if (drawer && !drawer.isDestroyed()) drawer.setIgnoreMouseEvents(!over, { forward: true });
});
ipcMain.on('hover', (_e, id) => { if (!app.isPackaged) note('hover ' + id); if (id) openCard(id); });
ipcMain.on('leave', () => {
  setTimeout(() => { if (!cardHovered) closeCard(); }, 350);
});
let cardHovered = false;
ipcMain.on('card-size', (_e, height) => {
  if (!card || card.isDestroyed()) return;
  const b = card.getBounds();
  const h = Math.max(60, Math.min(CARD_H, Math.round(height)));
  if (h !== b.height) card.setBounds({ ...b, height: h });
});
ipcMain.on('card-hover', (_e, over) => {
  cardHovered = over;
  if (!over) setTimeout(() => { if (!cardHovered) closeCard(); }, 350);
});

// ---------- 自检（CI 冒烟用）：不开窗口，量一遍 Helper 和引擎 ----------

async function selfTest() {
  const results = [];
  // Windows 上 Electron 的 stdout 不一定接得到，结果同时写到 LIMEN_SELFTEST_OUT 指定的文件。
  const say = line => {
    console.log(line);
    if (process.env.LIMEN_SELFTEST_OUT) { try { fs.appendFileSync(process.env.LIMEN_SELFTEST_OUT, line + '\n'); } catch { /* 写不了就只打到 stdout */ } }
  };
  const check = (name, ok, detail = '') => { results.push({ name, ok, detail }); say((ok ? 'ok   ' : 'FAIL ') + name + (detail ? '  ' + detail : '')); };
  try {
    helper = makeHelper();
    await helper.start();
    check('helper starts (configure + appStart)', true);
    const version = await helper.call({ method: 'version' });
    check('version', !!version.core, version.runtime + ' ' + version.arch);
    await new Promise(r => setTimeout(r, 3000));
    const frame = await helper.call({ method: 'frame', now: 1, shown: true, cardOpen: false, bubbles: [], dismissed: [] });
    check('frame', Array.isArray(frame.bots) && frame.bots.length > 0, frame.bots?.length + ' bots, theme ' + frame.theme);
    const cards = await helper.call({ method: 'card', id: null });
    check('card', Array.isArray(cards.cards), (cards.cards || []).length + ' cards');
    const diag = await helper.call({ method: 'diagnose' });
    check('sqlite', String(diag.sqlite).startsWith('ok'), String(diag.sqlite));
    const tasks = await helper.call({ method: 'tasks', id: 'claude' });
    check('tasks', Array.isArray(tasks.rows), (tasks.rows || []).length + ' rows, ' + tasks.summary);
    for (const file of ['characters.mjs', 'classic.mjs']) {
      const lib = await import('file://' + path.join(__dirname, 'engine', file).replace(/\\/g, '/'));
      const bot = lib.createBot('claude', { seed: 1, tempo: 1, rim: true });
      bot.setState('thinking', 0);
      bot.advance(0.1);
      const svg = bot.svg(44, 'b0');
      check('engine ' + file, svg.startsWith('<svg') || svg.includes('<'), svg.length + ' chars');
    }
    // 渲染进程：真的加载抽屉页和卡片页（CSP、file:// 下的 .mjs 模块、preload），看画出了几个角色、几段卡片。
    lastFrame = frame;
    createDrawer();
    createCard();
    await Promise.all([drawer, card].map(w => new Promise(r => w.webContents.once('did-finish-load', r))));
    drawer.webContents.send('frame', frame);
    await new Promise(r => setTimeout(r, 1500));
    const drawn = await drawer.webContents.executeJavaScript("document.querySelectorAll('#strip .bot svg').length");
    const wanted = frame.bots.filter(b => b.visible).length;
    check('drawer page draws', drawn > 0 && drawn === wanted, drawn + ' of ' + wanted + ' characters');
    card.webContents.send('card', { cards, tasks: { claude: tasks }, chinese: false });
    await new Promise(r => setTimeout(r, 300));
    const sections = await card.webContents.executeJavaScript("document.querySelectorAll('#panel .section').length");
    check('card page renders', sections === (cards.cards || []).length, sections + ' sections');
  } catch (error) {
    check('self test', false, error.message + ' ' + (helper?.stderrTail.join('').slice(-400) || ''));
  }
  helper?.stop();
  const failed = results.filter(r => !r.ok).length;
  say(failed ? `SELF TEST FAILED (${failed})` : 'SELF TEST OK');
  app.exit(failed ? 1 : 0);
}

// ---------- 启动 ----------

// 开发时不加锁：Claude 应用的容器里建不了锁文件。
if (!SELF_TEST && app.isPackaged && !app.requestSingleInstanceLock()) app.quit();

app.whenReady().then(async () => {
  if (SELF_TEST) return selfTest();
  if (process.platform === 'darwin') app.dock?.hide();
  loadMode();
  // 托盘先出来：Helper 起不来时也能看到菜单、复制诊断信息、退出。
  tray = new Tray(trayImage());
  tray.setToolTip('Limen 小样');
  createDrawer();
  createCard();
  buildMenu();
  try {
    helper = makeHelper();
    await helper.launch();
  } catch (error) {
    note('helper:', error);
  }
  await poll();
  placeDrawer();
  setInterval(poll, 500);
  setInterval(pollCursor, 100);
  // 开发时截图用：启动后直接打开全员卡。
  if (!app.isPackaged && process.env.LIMEN_ELECTRON_OPEN_CARD) setTimeout(() => openCard('all'), 4000);
  setInterval(() => { if (cardBot) sendCard(); }, 2000);
  screen.on('display-metrics-changed', placeDrawer);
  screen.on('display-added', placeDrawer);
  screen.on('display-removed', placeDrawer);
  const event = kind => helper?.status === 'running' && helper.call({ method: 'systemEvent', kind }).catch(() => {});
  powerMonitor.on('suspend', () => event('sleep'));
  powerMonitor.on('resume', () => { event('wake'); placeDrawer(); });
  powerMonitor.on('unlock-screen', () => { event('unlock'); placeDrawer(); });
});

app.on('window-all-closed', () => { /* 菜单栏应用：窗口关了也不退出 */ });
app.on('before-quit', () => helper?.stop());
