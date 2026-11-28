const { contextBridge, ipcRenderer } = require('electron')
contextBridge.exposeInMainWorld('dragSource', { start: () => ipcRenderer.send('drag-source:start') })
