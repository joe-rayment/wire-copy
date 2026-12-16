// A window to drag files OUT of (workspace-80vp3, gates/probe-documents.mjs --arrive), or
// a link (gates/probe-read-page.mjs).
//
// A file manager is what a person drags a document from; a gate needs the same thing
// without installing one. This is a tiny separate Electron app whose whole window is one
// draggable tile: pressing the mouse on it and moving starts a REAL operating-system file
// drag (webContents.startDrag) carrying the files named with --file=<path>. The probe then
// carries the drag across the screen with real pointer events and lets go over Wire Copy.
const { app, BrowserWindow, ipcMain, nativeImage } = require('electron')
const path = require('path')

if (process.env.DRAG_SOURCE_USERDATA) app.setPath('userData', process.env.DRAG_SOURCE_USERDATA)
const files = process.argv.filter(a => a.startsWith('--file=')).map(a => a.slice('--file='.length))
const at = (process.argv.find(a => a.startsWith('--at=')) || '--at=0,0').slice(5).split(',').map(Number)
// --link=<url>: the tile is a link instead, dragged the way a person drags a link or an
// address out of a browser: Chromium's own drag of an <a href>, which carries the address
// (text/uri-list) and no file.
const link = (process.argv.find(a => a.startsWith('--link=')) || '').slice('--link='.length)

app.whenReady().then(() => {
  const win = new BrowserWindow({
    x: at[0], y: at[1], width: 200, height: 150, title: 'Drag source', resizable: false,
    webPreferences: { preload: path.join(__dirname, 'preload.js') }
  })
  win.setMenu(null)
  win.loadFile(path.join(__dirname, 'index.html'), link ? { query: { link } } : undefined)
  const icon = nativeImage.createFromPath(path.join(__dirname, '..', '..', 'build', 'icon.png')).resize({ width: 16, height: 16 }) // small: it must not cover what the probe looks at
  ipcMain.on('drag-source:start', e => {
    if (files.length) e.sender.startDrag({ file: files[0], files, icon })
  })
  // --open=<url>: also a plain browser window on that page, with none of Wire Copy's
  // handling — the control that shows what a page does with a dropped file when nothing
  // stands in the way.
  const open = process.argv.find(a => a.startsWith('--open='))
  if (open) {
    const plain = new BrowserWindow({ x: 0, y: 0, width: 900, height: 700, title: 'Plain browser' })
    plain.setMenu(null)
    plain.on('page-title-updated', e => e.preventDefault())
    plain.loadURL(open.slice('--open='.length))
  }
})
app.on('window-all-closed', () => app.quit())
