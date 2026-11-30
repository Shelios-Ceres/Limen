// 渲染进程只拿到这几个窄接口，碰不到子进程和 Node。
const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('limen', {
  onFrame: fn => ipcRenderer.on('frame', (_e, frame) => fn(frame)),
  onVisible: fn => ipcRenderer.on('visible', (_e, on) => fn(on)),
  onCard: fn => ipcRenderer.on('card', (_e, data) => fn(data)),
  pointer: over => ipcRenderer.send('pointer', over),
  hover: id => ipcRenderer.send('hover', id),
  leave: () => ipcRenderer.send('leave'),
  cardHover: over => ipcRenderer.send('card-hover', over),
  cardSize: height => ipcRenderer.send('card-size', height),
  onCursor: fn => ipcRenderer.on('cursor', (_e, c) => fn(c)),
  sawMouseMove: () => ipcRenderer.send('saw-mousemove'),
});
