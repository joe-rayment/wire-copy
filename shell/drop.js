// Documents dropped on the window (workspace-80vp3).
//
// This runs in EVERY page of the app — the terminal, the launcher, the story list and
// the live web page alike (main.js registers it on each session). A file dragged over
// any of them is taken HERE, before the page's own scripts can see it:
//   - the page never learns a file was over it and never receives it. A web site in the
//     live pane with a drop zone of its own (a mail composer, an upload box) therefore
//     cannot be handed a private document by a drop that was meant for the reader;
//   - the file's PATH goes to the shell, which passes it to the reader. The file is not
//     read here, not copied, and the path is not logged.
// While a file is over the window the app's own panes show the hint below.
const { ipcRenderer, webUtils } = require('electron')

// A real drag of real files (never an event a page made up).
const carriesFiles = e => e.isTrusted && e.dataTransfer && Array.from(e.dataTransfer.types || []).includes('Files')

let lastBeat = 0
function over (e) {
  if (!carriesFiles(e)) return
  e.preventDefault() // this pane accepts the drop
  e.stopImmediatePropagation()
  e.dataTransfer.dropEffect = 'copy'
  const now = Date.now()
  if (now - lastBeat > 200) {
    lastBeat = now
    ipcRenderer.send('doc:drag') // heartbeat: the shell keeps the hint up while these arrive
  }
}
window.addEventListener('dragenter', over, true)
window.addEventListener('dragover', over, true)
window.addEventListener('dragleave', e => { if (carriesFiles(e)) e.stopImmediatePropagation() }, true)
window.addEventListener('drop', e => {
  if (!carriesFiles(e)) return
  e.preventDefault()
  e.stopImmediatePropagation()
  const paths = []
  for (const file of Array.from(e.dataTransfer.files || [])) {
    try {
      const p = webUtils.getPathForFile(file)
      if (p) paths.push(p)
    } catch {}
  }
  ipcRenderer.send('doc:drop', paths)
}, true)

// The hint. The shell sends doc:hint only to the app's own panes; a web page is never
// sent it, so nothing is ever added to a site's page.
let hint = null
ipcRenderer.on('doc:hint', (_e, on) => {
  if (!on) {
    if (hint) { hint.remove(); hint = null }
    return
  }
  if (hint || !document.documentElement || window.innerWidth < 320 || window.innerHeight < 160) return
  hint = document.createElement('div')
  Object.assign(hint.style, {
    position: 'fixed',
    inset: '0',
    zIndex: '2147483647',
    pointerEvents: 'none',
    display: 'flex',
    flexDirection: 'column',
    alignItems: 'center',
    justifyContent: 'center',
    gap: '10px',
    background: 'rgba(8, 8, 8, 0.84)',
    outline: '2px dashed rgba(255, 255, 255, 0.8)',
    outlineOffset: '-14px',
    color: '#ffffff',
    font: '600 22px/1.3 ui-monospace, "JetBrains Mono", Menlo, Consolas, monospace',
    textAlign: 'center'
  })
  const head = document.createElement('div')
  head.textContent = 'Drop to read'
  const sub = document.createElement('div')
  sub.textContent = 'PDF, Word or PowerPoint — stays in memory only, nothing is saved'
  Object.assign(sub.style, { fontWeight: '400', fontSize: '15px', opacity: '0.85', maxWidth: '80%' })
  hint.append(head, sub)
  document.documentElement.appendChild(hint)
})
