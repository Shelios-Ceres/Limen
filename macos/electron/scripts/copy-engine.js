// 构建前把角色引擎从 Windows 版原样复制过来，不另存改过的副本。
const fs = require('fs');
const path = require('path');

const from = path.resolve(__dirname, '../../../windows/src/AgentIsland.WinUI/Drawer/Characters');
const to = path.resolve(__dirname, '../src/engine');
fs.mkdirSync(to, { recursive: true });
for (const file of ['characters.mjs', 'classic.mjs']) {
  fs.copyFileSync(path.join(from, file), path.join(to, file));
}
console.log('engine copied to', to);
