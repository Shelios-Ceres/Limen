// Core 的子进程：stdin 一行 JSON 请求，stdout 一行 JSON 回复。
// Helper 的回复不带 id，所以一次只发一条，按先进先出配对。
const { spawn } = require('child_process');
const readline = require('readline');

class Helper {
  constructor({ path, env, root, onLog }) {
    this.path = path;
    this.env = env;
    this.root = root; // 非空时先 configure 到隔离目录
    this.onLog = onLog || (() => {});
    this.queue = [];
    this.busy = null;
    this.child = null;
    this.status = 'stopped';
    this.restarts = 0;
    this.stderrTail = [];
    this.stopping = false;
  }

  async start() {
    this.stopping = false;
    this.child = spawn(this.path, [], { env: this.env, stdio: ['pipe', 'pipe', 'pipe'] });
    this.status = 'starting';
    const child = this.child;
    readline.createInterface({ input: child.stdout }).on('line', line => this.onLine(line));
    child.stderr.on('data', chunk => {
      this.stderrTail.push(String(chunk));
      if (this.stderrTail.length > 20) this.stderrTail.shift();
    });
    child.on('error', error => this.onLog('helper error:', error));
    child.on('exit', code => this.onExit(child, code));

    if (this.root) {
      const configured = await this.call({ method: 'configure', root: this.root });
      if (configured.rooted !== true) throw new Error('helper did not take the isolated root');
    }
    const started = await this.call({ method: 'appStart' });
    if (started.ok !== true) throw new Error('appStart failed: ' + JSON.stringify(started));
    this.status = 'running';
  }

  onLine(line) {
    let reply;
    try { reply = JSON.parse(line); } catch { return; } // 不是 JSON 的行直接丢掉
    const pending = this.busy;
    this.busy = null;
    if (pending) pending.resolve(reply);
    this.pump();
  }

  onExit(child, code) {
    if (child !== this.child) return;
    this.child = null;
    this.status = this.stopping ? 'stopped' : 'crashed';
    const error = new Error('helper exited ' + code);
    if (this.busy) { this.busy.reject(error); this.busy = null; }
    for (const item of this.queue.splice(0)) item.reject(error);
    if (this.stopping) return;
    this.restarts++;
    this.onLog('helper exited with ' + code + ', restart #' + this.restarts);
    const wait = Math.min(30000, 1000 * 2 ** Math.min(this.restarts, 5));
    // 重启没成功（比如 configure 失败）就结束这个进程，交给 exit 再按退避重试。
    setTimeout(() => this.start().catch(e => { this.onLog('helper restart failed:', e); this.child?.kill(); }), wait);
  }

  call(request, timeoutMs = 15000) {
    // 重启期间的请求不排队：不能赶在新进程的 configure 之前送到。
    const setup = request.method === 'configure' || request.method === 'appStart';
    if (!setup && this.status !== 'running') return Promise.reject(new Error('helper ' + this.status));
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('helper timeout: ' + request.method)), timeoutMs);
      this.queue.push({
        line: JSON.stringify(request),
        resolve: value => { clearTimeout(timer); resolve(value); },
        reject: error => { clearTimeout(timer); reject(error); },
      });
      this.pump();
    });
  }

  pump() {
    if (this.busy || !this.child || this.queue.length === 0) return;
    this.busy = this.queue.shift();
    this.child.stdin.write(this.busy.line + '\n');
  }

  stop() {
    this.stopping = true;
    if (this.child) this.child.stdin.end(); // stdin 关闭后 Helper 自己退出
  }
}

module.exports = { Helper };
