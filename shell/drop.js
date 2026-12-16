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
//
// A web address dragged in from OUTSIDE the app (a browser's address bar, a link in
// another program) is taken the same way, and the page is read aloud: only its address
// goes to the shell. A drag that starts INSIDE the app — a link dragged within a site in
// the live pane, or from one pane to another — is not taken: the page keeps its own drag
// and drop. Every pane tells the shell when a drag starts and ends in it, and the shell
// tells every pane, so a pane can tell the one kind of drag from the other.
const { ipcRenderer, webUtils } = require('electron')

const typesOf = e => Array.from((e.dataTransfer && e.dataTransfer.types) || [])

// A real drag of real files (never an event a page made up).
const carriesFiles = e => e.isTrusted && !!e.dataTransfer && typesOf(e).includes('Files')

// A drag from inside the app is under way (this pane or another one).
let dragInside = false
ipcRenderer.on('drag:inside', (_e, on) => { dragInside = !!on })
window.addEventListener('dragstart', e => {
  if (!e.isTrusted) return
  // After the page's own handlers: a drag the page cancelled never started.
  setTimeout(() => {
    if (e.defaultPrevented) return
    dragInside = true
    ipcRenderer.send('drag:inside', true)
  }, 0)
}, true)
window.addEventListener('dragend', e => {
  if (!e.isTrusted) return
  dragInside = false
  ipcRenderer.send('drag:inside', false)
}, true)

// A real drag of a web address from outside the app, with no files in it.
const carriesLink = e => e.isTrusted && !!e.dataTransfer && !dragInside &&
  typesOf(e).includes('text/uri-list') && !typesOf(e).includes('Files')

// The first http(s) address in a text/uri-list (lines starting with # are comments).
function webAddressIn (uriList) {
  for (const line of String(uriList || '').split(/\r?\n/)) {
    const candidate = line.trim()
    if (!candidate || candidate.startsWith('#')) continue
    try {
      const u = new URL(candidate)
      if (u.protocol === 'http:' || u.protocol === 'https:') return u.href
    } catch {}
  }
  return null
}

let lastBeat = 0
function over (e) {
  const kind = carriesFiles(e) ? 'file' : carriesLink(e) ? 'link' : null
  if (!kind) return
  e.preventDefault() // this pane accepts the drop
  e.stopImmediatePropagation()
  e.dataTransfer.dropEffect = 'copy'
  const now = Date.now()
  if (now - lastBeat > 200) {
    lastBeat = now
    ipcRenderer.send('doc:drag', kind) // heartbeat: the shell keeps the hint up while these arrive
  }
}
window.addEventListener('dragenter', over, true)
window.addEventListener('dragover', over, true)
window.addEventListener('dragleave', e => { if (carriesFiles(e) || carriesLink(e)) e.stopImmediatePropagation() }, true)
window.addEventListener('drop', e => {
  if (carriesFiles(e)) {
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
    return
  }
  if (carriesLink(e)) {
    e.preventDefault()
    e.stopImmediatePropagation()
    const url = webAddressIn(e.dataTransfer.getData('text/uri-list'))
    ipcRenderer.send('page:drop', url)
  }
}, true)

// The hint. The shell sends doc:hint only to the app's own panes; a web page is never
// sent it, so nothing is ever added to a site's page.
let hint = null
const HINTS = {
  file: ['Drop to read', 'PDF, Word or PowerPoint — stays in memory only, nothing is saved'],
  link: ['Drop to read aloud', 'The page is read from where its text starts — follow along in your browser']
}
let hintKind = null
ipcRenderer.on('doc:hint', (_e, on, kind) => {
  const want = on ? (HINTS[kind] ? kind : 'file') : null
  if (want !== hintKind && hint) { hint.remove(); hint = null }
  hintKind = want
  if (!want) return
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
  head.textContent = HINTS[want][0]
  const sub = document.createElement('div')
  sub.textContent = HINTS[want][1]
  Object.assign(sub.style, { fontWeight: '400', fontSize: '15px', opacity: '0.85', maxWidth: '80%' })
  hint.append(head, sub)
  document.documentElement.appendChild(hint)
})
