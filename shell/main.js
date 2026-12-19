// WireCopy Desktop — single-window shell.
// One real headful Chromium window (Electron) hosting:
//   - the UNMODIFIED WireCopy TUI (node-pty → xterm pane)  → PRIMARY, boots full-window
//   - live pages as WebContentsViews (real engine)          → SECONDARY, revealed on demand
// NEVER headless: this process IS a headful browser; on displayless Linux the launcher
// wraps it in Xvfb (see ../run), it does not degrade.
//
// Focus doctrine (three layers — see docs/qa/electron-shell-spike/ for the
// empirical history; electron#42578 focus-steal-after-load is real):
//   1. bounce: page-side focus gain in reader mode → refocus terminal
//   2. enforcement loop: renderer-internal focus() emits no event — cheap poll restores
//   3. forwarding: keys that still land on a page are re-sent to the terminal, never lost
// 'browser' mode is an explicit user gesture (click into the pane); Esc returns to reader.
const { app, BaseWindow, WebContentsView, clipboard, dialog, ipcMain, Menu, screen, session, webContents, webFrameMain } = require('electron')
const { buildAppMenuTemplate } = require('./menu')
const path = require('path')
const os = require('os')
const fs = require('fs')
const channel = require('./channel')
const linkFile = require('./link-file')

// Shell deps are PER-PLATFORM (this repo dir is shared across machines; Electron and
// node-pty binaries are platform-specific). Prefer deps/<platform>-<arch>/node_modules;
// fall back to a plain ./node_modules for legacy/dev setups.
const DEPS = (() => {
  const scoped = path.join(__dirname, 'deps', `${process.platform}-${process.arch}`, 'node_modules')
  return fs.existsSync(scoped) ? scoped : path.join(__dirname, 'node_modules')
})()
const pty = require(path.join(DEPS, 'node-pty'))

const ROOT = path.resolve(__dirname, '..')

// Boot timeline (workspace-ygzk3): stamp the shell's phases against the SAME origin
// ../run exported, so build → electron → first frame → pty spawn → the TUI's own first
// log line add up to the wall clock the user waits through. Off unless
// WIRECOPY_BOOT_TIMELINE=1; the marks go to stderr, which ../run tees to a log.
const BOOT_T0 = Number(process.env.WIRECOPY_BOOT_T0) * 1000 || Date.now()
const BOOT_TIMELINE = process.env.WIRECOPY_BOOT_TIMELINE === '1'
function bootMark (label) {
  if (!BOOT_TIMELINE) return
  process.stderr.write(`wirecopy: [boot] ${label.padEnd(18)} ${((Date.now() - BOOT_T0) / 1000).toFixed(3).padStart(7)}s\n`)
}
bootMark('electron-main')

const CDP_PORT = process.env.WIRECOPY_SHELL_CDP_PORT || '9223'
const PAGE_FRACTION = 0.42 // page pane is a feature, not the focus — never dominant

// Live page zoom (workspace-sez21). The pane is far narrower than a desktop page, and at
// its own width every responsive site turns into its phone layout: one tall column, a
// story or two per screen. So the page is laid out at the width the app reads it at (the
// hidden fetch pages' 1280px) and zoomed out until that fits the pane — the same page,
// seen from further away, with a whole run of stories in view. Chromium does not zoom
// below 25%, so a pane under a quarter of the layout width gets the smallest zoom there
// is and a correspondingly narrower layout. Applied by lens-preload.js.
// LENS_LAYOUT_W is the width, in the page's own pixels, of the area the page lays out in.
const LENS_LAYOUT_W = 1280
const LENS_ZOOM_MIN = 0.25

// Drawer handle (workspace-2dmuu) — the browser sidecar's FRONT EDGE. Shut, it runs the
// full height of the window down the dock edge; open, the full width of the browser
// panel across its top. One rail, swung through ninety degrees. It is thick enough to
// carry a label, so it OWNS its strip rather than floating: the terminal insets by
// RAIL_THICK while the rail is up (a bar this wide laid over the terminal would clip
// the rightmost glyph columns — term.html reserves only 8px of right padding). Over the
// live page it still floats, so the page keeps its full height.
const RAIL_THICK = 30
const RAIL_STROKE = 2

// Packaged app (workspace-mwer): the self-contained .NET API ships under resources/api
// (its own apphost — no dotnet on the machine needed), and writable state (logs, the
// TUI's working dir) moves to userData; the repo layout only exists in dev.
const PACKAGED = app.isPackaged
const API_DIR = PACKAGED ? path.join(process.resourcesPath, 'api') : null
function logDir () {
  const dir = PACKAGED ? path.join(app.getPath('userData'), 'logs') : path.join(ROOT, 'logs')
  fs.mkdirSync(dir, { recursive: true })
  return dir
}
// A log that gets a NEW file on every launch needs something to take the old ones away,
// or the folder only ever grows. Keeps the newest `keep` files whose names start with
// `prefix`; the names carry a sortable timestamp, so name order is age order.
function pruneLaunchLogs (dir, prefix, keep) {
  try {
    const old = fs.readdirSync(dir)
      .filter(name => name.startsWith(prefix) && name.endsWith('.log'))
      .sort()
      .slice(0, -keep)
    for (const name of old) { try { fs.unlinkSync(path.join(dir, name)) } catch {} }
  } catch { /* housekeeping must never take the shell down */ }
}
const CHILD_STDERR_LOGS_KEPT = 10

// Page-load noise. Electron core prints a process warning —
//   (node:PID) electron: Failed to load URL: <url> with error: ERR_…
// — for EVERY frame navigation that fails, in every webContents: the page pane, the
// prefetch pages and the background pages a routine run loads. On a news site nearly
// all of them are third-party ad / user-sync iframes whose hosts reset or time out.
// They are not app errors and never decide a routine's outcome (a routine step fails
// only when its OWN page fails to load, and that reason is recorded on the run). Keep
// them out of the terminal that launched the app; they go to logs/page-load-failures.log.
const PAGE_FAIL_PREFIX = 'Failed to load URL: '
const PAGE_FAIL_LOG_MAX = 1024 * 1024
let pageFailWrites = 0
function logPageLoadFailure (text) {
  try {
    const file = path.join(logDir(), 'page-load-failures.log')
    if (pageFailWrites++ % 200 === 0 && fs.existsSync(file) && fs.statSync(file).size > PAGE_FAIL_LOG_MAX) {
      fs.renameSync(file, file + '.1')
    }
    // workspace-80vp3: a local file's address is a path, and a path may name a private
    // document — it is never written to a log.
    const line = /file:/i.test(text) ? `${PAGE_FAIL_PREFIX}[a local file — address withheld]` : text
    fs.appendFileSync(file, `${new Date().toISOString()} ${line}\n`)
  } catch { /* a log that cannot be written must never take the shell down */ }
}
const emitProcessWarning = process.emitWarning
process.emitWarning = function (warning, ...rest) {
  const type = typeof rest[0] === 'string' ? rest[0] : rest[0] && rest[0].type
  const text = typeof warning === 'string' ? warning : warning && warning.message
  if (type === 'electron' && typeof text === 'string' && text.startsWith(PAGE_FAIL_PREFIX)) {
    // Our own onBeforeRequest cancel of a background-page iframe (workspace-grgrs): not a failure.
    if (!text.includes('ERR_BLOCKED_BY_CLIENT')) logPageLoadFailure(text)
    return
  }
  return emitProcessWarning.call(process, warning, ...rest)
}

app.commandLine.appendSwitch('remote-debugging-port', CDP_PORT)

// workspace-39bia: where names are looked up while this computer's own lookup is not answering.
// Addresses, not names, so reaching them needs no lookup: Cloudflare, then Google.
// WIRECOPY_OTHER_LOOKUP=off never uses one; any other value is a list of such services to use instead.
const OTHER_LOOKUP = (() => {
  const v = (process.env.WIRECOPY_OTHER_LOOKUP || '').trim()
  if (/^(off|0|no|false|none)$/i.test(v)) return []
  return v ? v.split(/[\s,]+/).filter(Boolean) : ['https://1.1.1.1/dns-query', 'https://8.8.8.8/dns-query']
})()
let otherLookupOn = false
// NOTE (Linux): sandbox flags cannot be set here — Electron initializes the zygote/sandbox
// BEFORE this script runs. Containers without a setuid sandbox must pass --no-sandbox
// --disable-dev-shm-usage on the CLI (../run does this when WIRECOPY_SHELL_NO_SANDBOX=1).
// Packaged and normal desktop runs keep the Chromium sandbox ON.

// Present as plain Chrome: same engine, honest version, no Electron token — required
// for Google sign-in and consistent with how the app's sites see a normal browser.
const UA_PLATFORM = process.platform === 'darwin'
  ? 'Macintosh; Intel Mac OS X 10_15_7'
  : process.platform === 'win32' ? 'Windows NT 10.0; Win64; x64' : 'X11; Linux x86_64'
const CHROME_UA = `Mozilla/5.0 (${UA_PLATFORM}) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/${process.versions.chrome} Safari/537.36`
app.userAgentFallback = CHROME_UA

// Gates isolate their state: a throwaway userData keeps partitions/cookies per run.
if (process.env.WIRECOPY_SHELL_USERDATA) app.setPath('userData', process.env.WIRECOPY_SHELL_USERDATA)

// ── Documents (workspace-80vp3) ────────────────────────────────────────────────────────
// A PDF, Word or PowerPoint file handed to the app is read by the TUI where it lies and
// held in memory only. EVERY way a file can arrive — dropped on the window, named on the
// command line, sent by a second launch, macOS open-file from the Dock or Finder — ends
// in openDocuments(), which passes the PATH down the control channel. The shell never
// copies the file, never logs a path, and never lets a pane navigate to it.
const documents = { waiting: [], tuiReady: false, handed: new Map() }

// Files named on a command line: every argument that is an existing regular file. (The
// app directory `electron shell` is launched with is a directory, flags are not files.)
// A desktop launcher may hand a file over as a file:// address instead of a path.
function documentsInArgv (argv, cwd) {
  const found = []
  for (const arg of (argv || []).slice(1)) {
    if (typeof arg !== 'string' || !arg || arg.startsWith('-')) continue
    try {
      const named = /^file:/i.test(arg) ? require('url').fileURLToPath(arg) : arg
      const full = path.resolve(cwd || process.cwd(), named)
      if (fs.statSync(full).isFile()) found.push(full)
    } catch {}
  }
  return found
}

function flushDocuments () {
  if (!documents.tuiReady || !state.channelServer || !documents.waiting.length) return
  state.channelServer.broadcast('openDocument', { paths: documents.waiting.splice(0) })
}

function openDocuments (paths) {
  const existing = []
  for (const p of paths || []) {
    try {
      if (typeof p !== 'string' || !p || !fs.existsSync(p)) continue
      // A saved web address (a .webloc, as a browser makes when its address is dragged to
      // the desktop) is not a document: its page is read aloud.
      if (linkFile.isLinkFile(p)) { readPageAloud(linkFile.webAddressIn(p)); continue }
      existing.push(path.resolve(p))
    } catch {}
  }
  if (!existing.length) return
  if (state.win && !state.win.isDestroyed()) {
    if (state.win.isMinimized()) state.win.restore()
    state.win.show()
    state.win.focus()
  }
  // The document opens in the reader: hand the keyboard back to it if the page had it.
  if (state.termView && state.mode === 'browser') setMode('reader')
  // One drop can be reported twice (the pane's own drop handler and the navigation the
  // drop would have caused): a path handed over a moment ago is not handed over again.
  const now = Date.now()
  const fresh = existing.filter(p => !(now - (documents.handed.get(p) || 0) < 1500))
  for (const p of fresh) documents.handed.set(p, now)
  if (!fresh.length) return
  documents.waiting.push(...fresh)
  flushDocuments()
}

// No pane ever shows a local file. A file dropped on a pane that does not take the drop
// itself makes Chromium NAVIGATE that pane to file://… — the live page would become the
// document, its path the page address (logged, cached, adopted by the TUI). Every such
// navigation is stopped here, in every webContents, and the file goes to openDocuments().
const SHELL_PAGES = require('url').pathToFileURL(__dirname).href
const isForeignFileUrl = u => typeof u === 'string' && /^file:/i.test(u) && !u.startsWith(SHELL_PAGES)
function divertFileNavigation (e, target) {
  const u = (e && e.url) || target
  if (!isForeignFileUrl(u)) return
  e.preventDefault()
  try { openDocuments([require('url').fileURLToPath(u)]) } catch {}
}
// A file dropped on the window: drop.js runs in every page of every session and takes the
// drop before the page can (see drop.js). A frame EMBEDDED in a page gets no preload, so
// it is told plainly to refuse files: a drop zone inside an embedded frame never receives one.
const DROP_PRELOAD = path.join(__dirname, 'drop.js')
function takeDropsIn (ses) {
  try {
    if (!ses.getPreloadScripts().some(s => s.filePath === DROP_PRELOAD)) {
      // A fixed id: left out, Electron makes up a new one each launch, and the compiled copy
      // it keeps of this script is filed under the id, so every launch left another behind.
      ses.registerPreloadScript({ type: 'frame', id: 'wirecopy-drop', filePath: DROP_PRELOAD })
    }
  } catch (err) {
    console.error('[shell] documents cannot be dropped on the window in this session: ' + (err && err.message))
  }
}
app.on('session-created', takeDropsIn)
const FRAME_REFUSES_FILES = `(() => {
  if (window.__wcRefusesFiles) return
  window.__wcRefusesFiles = true
  const refuse = e => {
    if (!e.isTrusted || !e.dataTransfer || !Array.from(e.dataTransfer.types || []).includes('Files')) return
    e.preventDefault(); e.stopImmediatePropagation()
    if (e.type !== 'dragleave') e.dataTransfer.dropEffect = 'none'
  }
  for (const type of ['dragenter', 'dragover', 'dragleave', 'drop']) window.addEventListener(type, refuse, true)
})()`
app.on('web-contents-created', (_e, wc) => {
  wc.on('will-navigate', divertFileNavigation)
  wc.on('will-frame-navigate', divertFileNavigation)
  wc.on('will-redirect', divertFileNavigation)
  wc.on('did-frame-navigate', (_ev, _url, _code, _status, isMainFrame, processId, routingId) => {
    if (isMainFrame) return
    try {
      const frame = webFrameMain.fromId(processId, routingId)
      if (frame) frame.executeJavaScript(FRAME_REFUSES_FILES).catch(() => {})
    } catch {}
  })
})

// The hint shown in the app's own panes while a file is over the window. drop.js sends a
// heartbeat while the drag is over any page; the hint goes when the beats stop.
let dropHintTimer = null
let dropHintOn = null
function showDropHint (on, kind) {
  const want = on ? (kind === 'link' ? 'link' : 'file') : null
  if (want === dropHintOn) return
  dropHintOn = want
  for (const v of [state.termView, state.launcherView, state.linkView]) {
    try { if (v && !v.webContents.isDestroyed()) v.webContents.send('doc:hint', !!want, want) } catch {}
  }
}
// ── Pages read aloud ────────────────────────────────────────────────────────────────
// A web address dropped on the window or on the icon, or a .webloc dropped on either:
// the reader loads the page and reads it aloud from where its text starts. The live
// pane stays as it was: the person follows along in their own browser. Only the newest
// address waits for the TUI; the address is never logged.
//
// EVERY way an address can arrive ends in readPageAloud(): dropped on the window
// (drop.js), dropped on the Dock icon of the running or the starting app (macOS open-url;
// the bundle claims http and https, see scripts/claim-web-addresses.js), named on the
// command line (`./run <address>`, which is what the droplet and a desktop launcher run
// when an address is dropped on them), or sent by a second launch (workspace-johgm).
const pagesToRead = { waiting: null, handedAt: 0, handed: '' }
// Web addresses named on a command line: every argument that is an http(s) address.
function pagesInArgv (argv) {
  const found = []
  for (const arg of (argv || []).slice(1)) {
    if (typeof arg !== 'string' || !/^https?:\/\//i.test(arg)) continue
    const href = webAddress(arg)
    if (href) found.push(href)
  }
  return found
}
function webAddress (url) {
  try {
    const u = new URL(String(url || ''))
    return u.protocol === 'http:' || u.protocol === 'https:' ? u.href : null
  } catch { return null }
}
function readPageAloud (url) {
  const href = webAddress(url)
  if (!href) return
  // The same address handed over twice in a moment (a drop and a .webloc of it, a double
  // report) is read once.
  const now = Date.now()
  if (href === pagesToRead.handed && now - pagesToRead.handedAt < 1500) return
  pagesToRead.handed = href
  pagesToRead.handedAt = now
  // The reader takes the keyboard back if the page had it, so stop/skip/speed keys work.
  if (state.termView && state.mode === 'browser') setMode('reader')
  pagesToRead.waiting = href
  flushPagesToRead()
}
function flushPagesToRead () {
  if (!documents.tuiReady || !state.channelServer || !pagesToRead.waiting) return
  const url = pagesToRead.waiting
  pagesToRead.waiting = null
  state.channelServer.broadcast('readPage', { url })
}

ipcMain.on('doc:drag', (_e, kind) => {
  showDropHint(true, kind)
  clearTimeout(dropHintTimer)
  dropHintTimer = setTimeout(() => showDropHint(false), 900)
})
ipcMain.on('doc:drop', (_e, paths) => {
  clearTimeout(dropHintTimer)
  showDropHint(false)
  if (Array.isArray(paths)) openDocuments(paths)
})
// A web address dropped on the window from outside the app: the page is read aloud.
ipcMain.on('page:drop', (_e, url) => {
  clearTimeout(dropHintTimer)
  showDropHint(false)
  readPageAloud(url)
})
// drop.js in every pane says when a drag starts or ends in it; every pane is told, so a
// link dragged out of a site in the live pane is never taken as one dropped from outside.
// A drag whose end was never reported (its page went away mid-drag) stops counting after
// a few minutes.
let dragInsideTimer = null
function tellDragInside (on) {
  clearTimeout(dragInsideTimer)
  if (on) dragInsideTimer = setTimeout(() => tellDragInside(false), 5 * 60 * 1000)
  for (const wc of webContents.getAllWebContents()) {
    try { if (!wc.isDestroyed()) wc.send('drag:inside', !!on) } catch {}
  }
}
ipcMain.on('drag:inside', (_e, on) => tellDragInside(on))

// One instance only: the TUI owns a shared browser profile + wirecopy.db.
// app.exit (not quit): quit() is async and pre-ready it can leave the process lingering.
// A second launch that names files or web addresses hands them to the running app and leaves.
if (!app.requestSingleInstanceLock({ documents: documentsInArgv(process.argv, process.cwd()), pages: pagesInArgv(process.argv) })) {
  app.exit(0)
} else {
  app.on('second-instance', (_e, _argv, _cwd, extra) => {
    if (state.win && !state.win.isDestroyed()) {
      if (state.win.isMinimized()) state.win.restore()
      state.win.focus()
    }
    if (extra && Array.isArray(extra.documents)) openDocuments(extra.documents)
    if (extra && Array.isArray(extra.pages)) for (const url of extra.pages) readPageAloud(url)
  })
  // macOS: a web address dropped on the Dock icon (a browser's address, a link, a tab the
  // browser hands over as its address). Registered before 'ready' for the same reason as
  // open-file: the address that starts the app arrives during start-up.
  app.on('open-url', (e, url) => {
    e.preventDefault()
    readPageAloud(url)
  })
  // macOS: a file dropped on the Dock or Finder icon, or opened with the app. Registered
  // before 'ready' because the launching file arrives during start-up.
  app.on('open-file', (e, file) => {
    e.preventDefault()
    openDocuments([file])
    // Keep the system's recent-documents list for this app empty: a private document
    // leaves no trace of having been opened here.
    try { app.clearRecentDocuments() } catch {}
  })
  // Files named at launch wait here until the TUI says hello (the window does not exist yet).
  documents.waiting.push(...documentsInArgv(process.argv, process.cwd()))
  // So does a web address named at launch; one voice, so the last one named is read.
  pagesToRead.waiting = pagesInArgv(process.argv).pop() || null
}

const state = {
  win: null,
  termView: null,
  pageView: null,     // the visible "lens" pane
  launcherView: null, // display-only launcher pane (workspace-wak1s) — never focused, mirrors the TUI launcher screen
  uiMode: { mode: 'normal', modeVariant: 'amber' }, // last uiMode from the TUI (routine colour mode); replayed to late-loading views
  palette: null, // the theme's colours by token name (Ctrl+P), or null for the stylesheet's own; replayed like uiMode
  launcherMsg: null,  // last launcherState params from the TUI (visibility + opaque state), forwarded verbatim
  linkView: null,     // display-only link-tree pane (workspace-vingi) — same doctrine, tracks the terminal region
  linkTreeMsg: null,  // last linkTreeState params from the TUI, forwarded verbatim
  handleView: null,   // drawer handle (workspace-2dmuu) — the sidecar's pull; clicks become a '|' byte
  handleShown: false,
  handleReady: false, // its page has painted — never show an empty strip
  handleOrient: 'vertical',
  // What the TUI last said about the rail (railState): `summonable` — '|' can bring a page out
  // although the pane has never held one — and `cue`, the key cue to draw on it (or null).
  rail: { summonable: false, cue: null },
  overlayView: null,  // transition overlay (workspace-tj1z) — inert, shown only mid-transition
  overlayShown: false,
  popupView: null,    // SSO/auth popup pane (workspace-y0bi) — at most one, over the page pane
  pages: new Map(),   // tag → WebContentsView ("lens" + hidden fetch/prefetch pages)
  channelServer: null,
  ptyProc: null,
  mode: 'reader',     // 'reader' | 'browser'
  revealed: false,
  paneShown: false,   // physical visibility (lags `revealed` during the collapse slide)
  ptyDims: { cols: 0, rows: 0 },
  termReady: false,   // term.html has loaded xterm and is listening for pty:data
  ptyBacklog: []      // bytes the TUI wrote before that (workspace-ak0kq)
}

// ---- persisted user prefs (window bounds, terminal type scale) ----
const prefsFile = name => path.join(app.getPath('userData'), name)
function readJson (file) {
  try { return JSON.parse(fs.readFileSync(file, 'utf8')) } catch { return null }
}
function writeJson (file, obj) {
  try { fs.writeFileSync(file, JSON.stringify(obj)) } catch {}
}

// Window bounds: default = 85% of the work area, centered; a remembered size/position
// is restored clamped to a display that still exists (external monitor unplugged, etc).
function initialBounds () {
  const saved = readJson(prefsFile('window-bounds.json'))
  if (saved && [saved.x, saved.y, saved.width, saved.height].every(Number.isFinite)) {
    const wa = screen.getDisplayMatching(saved).workArea
    const width = Math.min(saved.width, wa.width)
    const height = Math.min(saved.height, wa.height)
    return {
      x: Math.min(Math.max(saved.x, wa.x), wa.x + wa.width - width),
      y: Math.min(Math.max(saved.y, wa.y), wa.y + wa.height - height),
      width,
      height
    }
  }
  const wa = screen.getPrimaryDisplay().workArea
  const width = Math.round(wa.width * 0.85)
  const height = Math.round(wa.height * 0.85)
  return { x: wa.x + Math.round((wa.width - width) / 2), y: wa.y + Math.round((wa.height - height) / 2), width, height }
}

let saveBoundsTimer = null
function rememberBounds () {
  const { win } = state
  if (!win || win.isDestroyed() || win.isMinimized() || win.isFullScreen()) return
  clearTimeout(saveBoundsTimer)
  saveBoundsTimer = setTimeout(() => {
    if (win.isDestroyed()) return
    writeJson(prefsFile('window-bounds.json'), win.getBounds())
  }, 400)
}

// Terminal type scale (field: "everything is a little smaller"): Cmd/Ctrl +/-/0 zoom,
// persisted; the initial value rides term.html's query string so the first fit is right.
// 18px is Launcher.dc.html's body size — the design's whole "calm" read depends on it
// (at 16px the same layout renders visibly smaller and denser than the mock).
const FONT_DEFAULT = 18
const FONT_MIN = 8
const FONT_MAX = 32
// Remembered terminal GRID (workspace-ak0kq). The pty is spawned before the renderer
// has measured itself, so it needs a size up front; last session's is far closer than
// 80x24 and usually exact, which makes the corrective resize a no-op.
let termGrid = (() => {
  const saved = readJson(prefsFile('term-prefs.json'))
  const c = saved && Number(saved.cols)
  const r = saved && Number(saved.rows)
  return (c > 0 && r > 0) ? { cols: c, rows: r } : { cols: 120, rows: 40 }
})()

let termFontSize = (() => {
  const saved = readJson(prefsFile('term-prefs.json'))
  const px = saved ? Number(saved.fontSize) : NaN
  // Anything outside the legal zoom range (including the Number(null)===0 trap on a
  // fresh profile) means "no valid preference" — take the default, don't clamp.
  return px >= FONT_MIN && px <= FONT_MAX ? px : FONT_DEFAULT
})()
function setTermFont (px) {
  const next = Math.min(FONT_MAX, Math.max(FONT_MIN, px))
  if (next === termFontSize) return
  termFontSize = next
  writeJson(prefsFile('term-prefs.json'), { fontSize: termFontSize, ...termGrid })
  if (!state.termView.webContents.isDestroyed()) state.termView.webContents.send('wc:font', termFontSize)
  // The launcher pane self-scales (zoom = px/18); push live zoom the same way (L5,
  // workspace-e2qz3). The initial value rides its ?font= query param at load.
  if (state.launcherView && !state.launcherView.webContents.isDestroyed()) {
    state.launcherView.webContents.send('wc:font', termFontSize)
  }
  if (state.linkView && !state.linkView.webContents.isDestroyed()) {
    state.linkView.webContents.send('wc:font', termFontSize)
  }
}
function handleZoomKey (input) {
  if (input.type !== 'keyDown') return false
  const mod = process.platform === 'darwin' ? input.meta : input.control
  if (!mod || input.alt || input.shift) return false
  if (input.key === '=' || input.key === '+') { setTermFont(termFontSize + 1); return true }
  if (input.key === '-') { setTermFont(termFontSize - 1); return true }
  if (input.key === '0') { setTermFont(FONT_DEFAULT); return true }
  return false
}

// INSTANT placement of the REAL views. Both branches keep the page pane a live,
// paintable surface: collapsed means PARKED at {x:w} — zero visible pixels at final
// size — never setVisible(false) (workspace-tj1z.1), so capturePage always has a real
// frame (first-ever reveal included). Parked bounds equal the old post-collapse
// numbers, so wcdev:state.pageBounds consumers are unaffected; paneShown keeps
// meaning "visually docked".
function place () {
  const { win, termView, pageView } = state
  if (!win || win.isDestroyed()) return
  const [w, h] = win.getContentSize()
  const pageW = Math.round(w * PAGE_FRACTION)
  pageView.setVisible(true)
  // The launcher pane always spans the full content area (it only ever SHOWS in the
  // non-revealed reader-launcher state, where termView is full-width too); keep it laid
  // out on every resize so a persisted-zoom pane is correctly sized before it appears.
  if (state.launcherView) state.launcherView.setBounds({ x: 0, y: 0, width: w, height: h })
  if (state.revealed) {
    termView.setBounds({ x: 0, y: 0, width: w - pageW, height: h })
    pageView.setBounds({ x: w - pageW, y: 0, width: pageW, height: h })
    state.paneShown = true
  } else {
    // The shut drawer's rail owns a strip of the dock edge, so the terminal stops
    // short of it — laid OVER the terminal a rail this wide would clip the rightmost
    // glyph columns (term.html reserves only 8px of right padding). With no rail up
    // (the launcher, or before any page exists) the terminal is full width as before.
    termView.setBounds({ x: 0, y: 0, width: w - (handleActionable() ? RAIL_THICK : 0), height: h })
    pageView.setBounds({ x: w, y: 0, width: pageW, height: h })
    state.paneShown = false
  }
  // The link-tree pane (workspace-vingi) tracks the TERMINAL region, not the full
  // window: with the browser sidecar docked it keeps the left split ("Sidecar out"
  // case of Link Tree.dc.html), full width otherwise.
  if (state.linkView) state.linkView.setBounds(termView.getBounds())
  syncLensZoom() // the pane's width may have changed with the window
  placeHandle(w, h, pageW)
  // Re-evaluated on every snap, so the flag the overlay reads at arm time is fresh:
  // availability can change asynchronously (a navigation completing, the launcher
  // coming up) in the middle of a transition.
  applyHandleVisibility()
}

// The zoom that fits LENS_LAYOUT_W into the page pane as it is sized right now. The pane
// is the same width parked and revealed, so the zoom does not change when it slides.
// What has to fit is the room the page really gets: the pane less a scrollbar drawn
// beside the page (lensScrollbarPx — reported by lens-preload.js; 0 where scrollbars
// float over the page). Fitting the whole pane instead leaves the page a scrollbar's
// width too wide, and it grows a sideways scrollbar of its own.
let lensScrollbarPx = 0
function lensZoom () {
  const v = state.pageView
  const w = v ? v.getBounds().width : 0
  return w > 0 ? Math.min(1, Math.max(LENS_ZOOM_MIN, Math.max(1, w - lensScrollbarPx) / LENS_LAYOUT_W)) : 1
}

// Tell the page already in the pane about a new zoom. A page that loads later asks for
// it itself (lens-preload.js), so this only has to cover resizes.
let lensZoomSent = 0
function syncLensZoom () {
  const v = state.pageView
  if (!v || v.webContents.isDestroyed()) return
  const factor = lensZoom()
  if (factor === lensZoomSent) return
  lensZoomSent = factor
  v.webContents.send('wclens:zoom', factor)
}

// The handle's RESTING geometry (workspace-2dmuu). Everything that can end a
// transition — the capture-failure snap, the overlay-never-armed bail, a window resize
// mid-flight, the 1200ms dropCap, WIRECOPY_SHELL_NO_ANIM=1 — routes through place(),
// so computing the handle here (and only here) means it is already correct in its final
// orientation the instant the overlay stops covering the window. The REAL view never
// animates, exactly like every other view (workspace-tj1z); the overlay plays a proxy.
function placeHandle (w, h, pageW) {
  const v = state.handleView
  if (!v) return
  const orient = state.revealed ? 'horizontal' : 'vertical'
  if (state.revealed) {
    // The panel's top edge, full width, floating over the live page.
    v.setBounds({ x: w - pageW, y: 0, width: pageW, height: RAIL_THICK })
  } else {
    // The window's dock edge, full height. The terminal has already been inset by the
    // same width in place(), so the rail sits beside the text, never over it.
    v.setBounds({ x: w - RAIL_THICK, y: 0, width: RAIL_THICK, height: h })
  }
  if (orient !== state.handleOrient) {
    state.handleOrient = orient
    sendRailState()
  }
}

// The rail's two resting states, as the overlay proxy needs them: the RECT it fills
// plus where its label sits and which way that label runs. Both rects meet at the
// window's top-right corner, which is the hinge the fold turns around.
// Collapsed, the label names the THING behind the rail ("Live page"); revealed, the
// rail is no longer the only way to see it, so the label just names the ACTION
// ("Toggle"). Both carry the keyboard shortcut for the same thing — so the rail
// teaches '|' while being used with the mouse.
const RAIL_KEY = '|'
const railAction = revealed => (revealed ? 'Toggle' : 'Live page')

// The key cue on the rail (theme/cue.css), or null. The TUI raises one when the live page
// is probably needed — a site wants a login or a robot check — and drops it once the page is
// out; an open drawer never shows one whatever the last message said, so the two cannot
// disagree for even a frame. Only a cue for the rail's own key is the rail's to draw.
function railCue () {
  const cue = state.rail.cue
  return !state.revealed && cue && cue.key === RAIL_KEY ? cue : null
}

// Everything the resting rail draws, in one message, so no sender can leave a field stale.
function sendRailState () {
  const v = state.handleView
  if (!v || v.webContents.isDestroyed()) return
  v.webContents.send('wch:state',
    { orient: state.handleOrient, action: railAction(state.revealed), key: RAIL_KEY, cue: railCue() })
}

const railShut = (w, h) => ({
  rect: { x: w - RAIL_THICK, y: 0, w: RAIL_THICK, h },
  cx: w - (RAIL_THICK / 2), cy: h / 2, deg: 90, vertical: true,
  action: railAction(false), key: RAIL_KEY
})
const railOpen = (w, pageW) => ({
  rect: { x: w - pageW, y: 0, w: pageW, h: RAIL_THICK },
  cx: w - (pageW / 2), cy: RAIL_THICK / 2, deg: 0, vertical: false,
  action: railAction(true), key: RAIL_KEY
})

// The handle shows only when pulling the drawer would actually reveal something, and
// never over the launcher screen. Two independent reasons for the launcher rule:
// the drawer has no page to show there, and '|' is not bound in launcher mode — with
// the URL bar selected the TUI would type it INTO the URL input.
function lensHasPage () {
  const wc = state.pageView && state.pageView.webContents
  if (!wc || wc.isDestroyed()) return false
  const url = wc.getURL() || ''
  return !!url && !url.startsWith('about:')
}

// ONE predicate for "the pull is live", used by both the visibility rule and the click
// guard. Two expressions that only mostly agree would eventually show a lit, hovering
// control that silently does nothing.
// The pane starts hidden and stays hidden until asked for, so "the lens holds a page" is no
// longer true by the time the first list is up: the TUI says when '|' would SUMMON one
// (rail.summonable), and a cue for the rail's key means the same. Either makes the pull live.
function handleActionable () {
  return state.handleReady &&
    (lensHasPage() || state.rail.summonable || !!railCue()) &&
    !(state.launcherMsg && state.launcherMsg.visible)
}

// The rail's availability may just have changed. Shut, the rail owns a strip of the dock
// edge that place() takes out of the terminal, so a change there re-lays the views; open,
// or mid-transition (whose own place() calls pick the change up), only visibility moves.
function refreshHandle () {
  if (handleActionable() !== state.handleShown && !state.revealed && !trans) place()
  else applyHandleVisibility()
}

// Routine colour mode (workspace-wyvga.2): push the cached uiMode into the terminal
// (xterm foreground) and the overlay / handle panes (data-mode / data-variant on <html>,
// which tokens.css reacts to). The launcher / link-tree panes recolour from their own
// payload's mode/modeVariant. Safe to call at any time; views still loading are skipped
// and get it from their did-finish-load.
function applyUiMode (only) {
  const m = state.uiMode.mode === 'routine' ? 'routine' : 'normal'
  const v = state.uiMode.modeVariant === 'cyan' ? 'cyan' : 'amber'
  const run = (view, js) => {
    if (!view || view.webContents.isDestroyed() || view.webContents.isLoading()) return
    view.webContents.executeJavaScript(js).catch(() => {})
  }
  // The theme's colours are the stylesheet's variables set on <html> (theme/tokens.css), the
  // same way in every view; with no palette they are taken off and the stylesheet's own show.
  const pal = JSON.stringify(state.palette)
  const paint = `(()=>{const s=document.documentElement.style,p=${pal};for(const k of ${JSON.stringify(PALETTE_KEYS)}){if(p&&p[k])s.setProperty('--tr-'+k,p[k]);else s.removeProperty('--tr-'+k)}})()`
  const set = `document.documentElement.dataset.mode=${JSON.stringify(m)};document.documentElement.dataset.variant=${JSON.stringify(v)};${paint}`
  if (!only || only === 'term') run(state.termView, `${paint};window.__uiMode&&window.__uiMode(${JSON.stringify(m)},${JSON.stringify(v)},${pal})`)
  if (!only || only === 'overlay') run(state.overlayView, set)
  if (!only || only === 'handle') run(state.handleView, set)
  // The two panes take the mode from their own state; the theme's colours come this way.
  if (!only || only === 'launcher') run(state.launcherView, paint)
  if (!only || only === 'linktree') run(state.linkView, paint)
}

// The colours a theme may set, by their names in theme/tokens.css, and what a value may
// look like: anything else in a palette is dropped before it reaches a page.
const PALETTE_KEYS = ['green', 'med', 'bright', 'muted', 'dim', 'cyan', 'white', 'sel-bg', 'success', 'amber', 'red',
  'hi-bg', 'hi-fg', 'bg', 'bg-pure', 'glow-rgb']
function cleanPalette (p) {
  if (!p || typeof p !== 'object') return null
  const out = {}
  for (const k of PALETTE_KEYS) {
    if (typeof p[k] === 'string' && /^(#[0-9a-f]{6}|\d{1,3}, \d{1,3}, \d{1,3})$/i.test(p[k])) out[k] = p[k]
  }
  return Object.keys(out).length ? out : null
}

function applyHandleVisibility () {
  const v = state.handleView
  if (!v || v.webContents.isDestroyed()) return
  const show = handleActionable()
  v.setVisible(show)
  state.handleShown = show
}

function layout () {
  // Boot and window resizes: a resize in ANY transition phase aborts to an instant
  // snap (workspace-tj1z.3) — the overlay's snapshots are the wrong size the moment
  // the window changes.
  abortTransition()
  place()
  positionPopup()
}

// ---- Pane reveal/collapse transitions (workspace-tj1z) --------------------------
// The REAL WebContentsViews never animate — they snap via place() while a full-window
// OVERLAY (overlay.html) plays the whole transition as compositor-driven WAAPI
// transforms over capturePage snapshots: the page card slides with shadow + spring,
// the reader backdrop crossfades wide<->narrow to mask the single pty reflow, and a
// subtle scrim dips the reader. State machine: idle -> prep -> slide <-> reverse ->
// drop, with a gen counter discarding stale async work.
const PANE_ANIM_DISABLED = process.env.WIRECOPY_SHELL_NO_ANIM === '1'
const REVEAL_MS = 340
const COLLAPSE_MS = 300
const XFADE_MS = 140
const REVEAL_EASE = 'cubic-bezier(0.32, 0.72, 0, 1)'
const COLLAPSE_EASE = 'cubic-bezier(0.5, 0, 0.75, 0.4)'
// Measured on the dev container (gate probe): the reflow frame lands ~380-440ms after
// the snap — renderer ResizeObserver->IPC (~40ms) + the detector's 100ms TIOCGWINSZ
// poll + a ~300ms full-width render — as ONE atomic DEC-2026-framed burst.
const SETTLE_BURST_MS = 550 // reflow frame must start within this after the PTY RESIZE
const SETTLE_FALLBACK_QUIET_MS = 250 // ack-less fallback: long byte-quiet = reflow done
// Quiet required on the reader face's own update stream after the TUI's rewrap ack
// (workspace-l8td0). The terminal's stream is BYTES — a frame arrives as one burst, so
// 50ms of silence means the frame is complete. A pane's is discrete STATE PUSHES, and a
// reveal produces two: the re-page for the new width, then the one carrying the "⇉ docked"
// badge, far enough apart that 50ms captures between them and leaves the crossfade one
// push stale (gate-anim A.8 read seamDirty=1). 200ms covers the pair and still lands
// inside the 300-340ms slide, so nothing waits on it.
const SETTLE_CAP_MS = 800 // ...never wait longer than this after the snap
const SETTLE_NO_RESIZE_MS = 300 // no pty resize at all (cols unchanged): settle early
const PAINT_GRACE_MS = 40 // xterm paint catches up before the settle capture
// If the reader face changes AFTER the settle capture, re-snapshot it this soon and
// crossfade the newer frame. Bounded so a pane that keeps pushing cannot loop
// (workspace-l8td0).
const RECAPTURE_DELAY_MS = 60
const MAX_RECAPTURES = 2
let trans = null // live transition; null = idle
let transGen = 0
let lastSeamDirty = 0 // pty bytes between the settle capture and the drop (gate seam)
let lastSeamMarks = []

function overlayWc () {
  const v = state.overlayView
  return v && !v.webContents.isDestroyed() ? v.webContents : null
}


function showOverlay () {
  // Re-add on EVERY show: tops the z-order above a possible SSO popup (same pattern
  // as openPopupPane's addChildView).
  const [w, h] = state.win.getContentSize()
  state.win.contentView.addChildView(state.overlayView)
  state.overlayView.setBounds({ x: 0, y: 0, width: w, height: h })
  state.overlayView.setVisible(true)
  state.overlayShown = true
}

function hideOverlay () {
  if (!state.overlayView) return
  state.overlayView.setVisible(false)
  state.overlayShown = false
}

function clearTransTimers (t) {
  clearTimeout(t.armedTimer)
  clearInterval(t.settlePoll)
  clearTimeout(t.settleTimer)
  clearTimeout(t.recapTimer)
  clearTimeout(t.dropCap)
}

function abortTransition () {
  if (!trans) return
  const t = trans
  trans = null
  clearTransTimers(t)
  hideOverlay()
  const wc = overlayWc()
  if (wc) wc.send('wcov:abort', { gen: t.gen })
}

// Which view IS the reader half right now (workspace-l8td0). The launcher and
// link-tree panes are SIBLING views laid OVER termView, so on a story list or at the
// launcher the thing the user is looking at is the styled pane, not the terminal
// underneath it. capturePage is per-view, so snapshotting termView animated the bare TUI
// grid for the whole 300-340ms slide and then popped back to the pane — a flash on every
// dock toggle. Both the backdrop and the settle capture take the FACE, and the settle
// heuristic below is anchored on that same surface's own freshness.
function readerFaceView () {
  if (state.linkTreeShown && state.linkView && !state.linkView.webContents.isDestroyed()) {
    return { view: state.linkView, kind: 'linktree' }
  }
  if (state.launcherShown && state.launcherView && !state.launcherView.webContents.isDestroyed()) {
    return { view: state.launcherView, kind: 'launcher' }
  }
  return { view: state.termView, kind: 'term' }
}

// A surface the transition is animating has changed. For the terminal that signal is pty
// bytes; for a projected pane it is a state push from the TUI — the pane is painted from
// pushed state and does not read the pty at all, so pty quiet says nothing about whether
// the pane is up to date. Feeding the SAME slots from whichever surface is in play is
// what lets one settle heuristic serve both (workspace-l8td0).
function noteFaceUpdate (kind, bytes) {
  if (!trans || trans.faceKind !== kind) return
  const now = Date.now()
  trans.faceLast = now
  if (trans.resizeSeen) trans.postResizeBurst = true
  if (trans.captured) {
    trans.seamBytes += bytes
    // When, relative to the settle capture, the face changed under us. A seam metric
    // that only says "dirty" cannot tell a 20ms straggler from a second render, and
    // those need opposite fixes.
    if (trans.seamMarks.length < 8) trans.seamMarks.push(now - trans.captureAt)
    // …and if the face DID change, snapshot it again rather than crossfading a stale
    // image (workspace-l8td0). Waiting longer before the first capture cannot fix this:
    // a reveal produces a SECOND render ~330ms after the first (the "⇉ docked" badge
    // arriving once the pane is actually docked), measured at 87ms past a capture that
    // already waited 240ms. Any quiet window long enough to span it would push the
    // crossfade past the end of the slide. Re-capturing costs one more capturePage and
    // is payload-agnostic — the shell never has to know WHY the surface changed.
    const t = trans
    if (t.recaptures < MAX_RECAPTURES && !t.recapTimer) {
      t.recaptures++
      t.recapTimer = setTimeout(async () => {
        if (trans !== t) return
        // Hold the drop across the WHOLE re-capture, not just the wait for it: clearing
        // the timer first and awaiting afterwards let the crossfade finish mid-capture,
        // drop, and freeze the stale seam count on a coin-toss.
        t.recapturing = true
        t.recapTimer = null
        try {
          await settleCapture(t)
        } finally {
          t.recapturing = false
        }
        if (trans === t) maybeDrop(t)
      }, RECAPTURE_DELAY_MS)
    }
  }
}

async function beginTransition (show) {
  const { win, termView, pageView } = state
  if (!win || win.isDestroyed()) return
  const gen = ++transGen
  const [w, h] = win.getContentSize()
  const pageW = Math.round(w * PAGE_FRACTION)
  const dockedX = w - pageW
  const t = {
    gen,
    target: show ? 'revealed' : 'collapsed',
    phase: 'prep',
    w,
    h,
    pageW,
    dockedX,
    slideDone: false,
    xfadeDone: false,
    xfadeSkipped: false,
    captured: false,
    captureAt: 0,
    recaptures: 0,
    recapTimer: null,
    recapturing: false,
    faceKind: readerFaceView().kind,
    seamBytes: 0,
    seamMarks: [],
    resizeSeen: false,
    resizeAt: 0,
    postResizeBurst: false,
    reflowRendered: false,
    faceLast: 0,
    armedTimer: null,
    settlePoll: null,
    settleTimer: null,
    dropCap: null
  }
  trans = t
  // (1) Capture BOTH panes FIRST — before anything is covered (occlusion defense).
  // The parked pane paints thanks to park-not-hide + backgroundThrottling:false.
  let termImg = null
  let pageImg = null
  try {
    ;[termImg, pageImg] = await Promise.all([
      readerFaceView().view.webContents.capturePage(),
      pageView.webContents.capturePage()
    ])
  } catch {}
  if (trans !== t || gen !== transGen) return // superseded/aborted mid-capture
  const wc = overlayWc()
  if (!termImg || !pageImg || termImg.isEmpty() || pageImg.isEmpty() || !wc) {
    // No material to animate with (capture failed/empty, overlay dead): snap instantly
    // rather than glide a black card.
    trans = null
    place()
    positionPopup()
    return
  }
  // (2) Arm the overlay: it decodes the snapshots off-screen and acks, so showing it
  // never flashes an empty stage (~2 frames).
  wc.send('wcov:begin', {
    gen,
    h,
    pageW,
    backW: show ? w : w - pageW, // the reader as it looks BEFORE the snap
    backImg: termImg.toDataURL(),
    cardImg: pageImg.toDataURL(),
    cardX0: show ? w : dockedX,
    cardX1: show ? dockedX : w,
    durMs: show ? REVEAL_MS : COLLAPSE_MS,
    easing: show ? REVEAL_EASE : COLLAPSE_EASE,
    cornerFrom: show ? 8 : 0,
    cornerTo: show ? 0 : 8,
    scrimFrom: show ? 0 : 0.10,
    scrimTo: show ? 0.10 : 0,
    // Drawer handle (workspace-2dmuu). The REAL rail is already snapped to its
    // destination and invisible under this opaque stage; what the user sees swing is
    // the overlay's proxy of the same rail (same handle.css). Sent as CENTRE + LENGTH +
    // ANGLE, not a rect: the rail's length changes with its orientation (the window's
    // height shut, the panel's width open), so the proxy scales along its own long axis
    // while the label rides the same arc unscaled. Whether to DRAW it is decided later,
    // at wcov:go — availability is re-evaluated on every snap and this payload is built
    // before the snap happens.
    handleFrom: show ? railShut(w, h) : railOpen(w, pageW),
    handleTo: show ? railOpen(w, pageW) : railShut(w, h),
    railThick: RAIL_THICK,
    railStroke: RAIL_STROKE
  })
  t.armedTimer = setTimeout(() => {
    // Overlay never armed (wedged renderer): bail to an instant snap.
    if (trans === t) { abortTransition(); place(); positionPopup() }
  }, 600)
}

function onOverlayArmed (t) {
  clearTimeout(t.armedTimer)
  // (3) Cover the window, then snap the REAL layout underneath — exactly one
  // ResizeObserver fire -> one term:resize -> one pty reflow, all hidden.
  showOverlay()
  place()
  positionPopup()
  t.phase = 'slide'
  // (4) Card slide + scrim run in the overlay's compositor.
  const wc = overlayWc()
  // handleOn is read HERE, after place() has re-evaluated availability, so the proxy
  // can never animate a bar the resting pane is about to hide (or skip one it shows).
  if (wc) wc.send('wcov:go', { gen: t.gen, handleOn: !!state.handleShown })
  startSettle(t)
  // Absolute backstop: the overlay must never be left covering the window.
  t.dropCap = setTimeout(() => { if (trans === t) finishDrop(t) }, 1200)
}

// (5) Settle heuristic, anchored on the REAL pty resize (measured empirically: the
// snap's renderer ResizeObserver -> term:resize IPC -> the .NET detector's 100ms
// TIOCGWINSZ poll -> a full rewrap render puts the reflow frame ~150ms after the
// snap, as ONE atomic DEC-2026-framed burst — workspace-7htl fixed the input loop
// eating the resize event after a prompt, which used to push this to the 600ms
// byte-quiet fallback). So: wait for the term:resize that the snap provoked, then
// for the first burst AFTER it, then a short quiet, then a paint grace. Absent a
// resize (cols unchanged) or a burst, settle on the early timeouts; SETTLE_CAP_MS
// bounds the whole wait.
function startSettle (t) {
  t.settleStart = Date.now()
  t.resizeSeen = false
  t.resizeAt = 0
  t.postResizeBurst = false
  t.reflowRendered = false
  t.faceLast = 0
  clearInterval(t.settlePoll)
  clearTimeout(t.settleTimer)
  t.settlePoll = setInterval(() => {
    if (trans !== t) { clearInterval(t.settlePoll); return }
    const now = Date.now()
    const elapsed = now - t.settleStart
    // Primary: the TUI's deterministic 'resized' ack + a short byte-quiet (the ack can
    // outrun the tail of the frame through the pty relay).
    const rendered = t.reflowRendered && now - t.faceLast >= (t.faceKind === 'term' ? 50 : 200)
    // Fallbacks for a TUI without the ack: a LONG quiet after the first post-resize
    // burst (an unrelated repaint mid-transition would otherwise be mistaken for the
    // rewrap — observed empirically with the dock-toggle's own render).
    const quietDone = !t.reflowRendered && t.postResizeBurst && now - t.faceLast >= SETTLE_FALLBACK_QUIET_MS
    const noBurst = t.resizeSeen && !t.postResizeBurst && now - t.resizeAt >= SETTLE_BURST_MS
    const noResize = !t.resizeSeen && elapsed >= SETTLE_NO_RESIZE_MS
    if (rendered || quietDone || noBurst || noResize || elapsed >= SETTLE_CAP_MS) {
      clearInterval(t.settlePoll)
      t.settlePoll = null
      t.settleTimer = setTimeout(() => { if (trans === t) settleCapture(t) }, PAINT_GRACE_MS)
    }
  }, 20)
}

// (6) Capture the post-reflow reader and crossfade it in over the stale backdrop.
async function settleCapture (t) {
  // The seam is measured against the image we are about to SHOW, so a re-capture resets
  // it: what matters is whether the face changed after the frame the user is looking at.
  // Reset BEFORE the capture, or a change that lands while capturePage is still running
  // would be counted and then wiped by a reset that happens after it.
  t.captureAt = Date.now()
  t.seamBytes = 0
  t.seamMarks = []
  let img = null
  try { img = await readerFaceView().view.webContents.capturePage() } catch {}
  if (trans !== t) return
  t.captured = true
  const wc = overlayWc()
  if (!img || img.isEmpty() || !wc) {
    // Occluded-capture fallback (verified empirically in the gate): skip the
    // crossfade and drop at slide end — the snap is already correct underneath.
    t.xfadeSkipped = true
    maybeDrop(t)
    return
  }
  wc.send('wcov:crossfade', {
    gen: t.gen,
    img: img.toDataURL(),
    backW: t.target === 'revealed' ? t.w - t.pageW : t.w,
    h: t.h,
    durMs: XFADE_MS
  })
}

function maybeDrop (t) {
  // A pending re-capture means we KNOW the crossfaded frame is stale (workspace-l8td0);
  // dropping now would uncover the correct views but would also freeze the stale frame
  // into the seam metric on a coin-toss. dropCap still bounds the whole episode.
  if (t.recapTimer || t.recapturing) return
  if (t.slideDone && (t.xfadeDone || t.xfadeSkipped)) finishDrop(t)
}

// (7) Drop: everything settled — uncover the (already correct) real layout.
function finishDrop (t) {
  clearTransTimers(t)
  lastSeamDirty = t.seamBytes
  lastSeamMarks = t.seamMarks.slice()
  trans = null
  hideOverlay()
  const wc = overlayWc()
  if (wc) wc.send('wcov:abort', { gen: t.gen }) // clear the stage for the next episode
  positionPopup()
}

// Mid-flight reversal (workspace-tj1z.4): | pressed again during the slide. The REAL
// views re-snap to the new target under the overlay; the overlay replays the same
// snapshots backwards (WAAPI reverse); the settle heuristic restarts for the new
// reflow. A reversal during prep (before the overlay armed) just bails to a snap.
function reverseTransition () {
  const t = trans
  t.target = t.target === 'revealed' ? 'collapsed' : 'revealed'
  t.slideDone = false
  t.xfadeDone = false
  t.xfadeSkipped = false
  t.captured = false
  t.seamBytes = 0
  place()
  positionPopup()
  const wc = overlayWc()
  if (wc) wc.send('wcov:reverse', { gen: t.gen })
  startSettle(t)
}

// The SSO popup pane sits centered over the PAGE pane (never over the reader) at a
// provider-friendly size, clamped to the pane. Recomputed on every layout change.
function positionPopup () {
  const { popupView, pageView, win } = state
  if (!popupView || !win || win.isDestroyed()) return
  const pb = pageView.getBounds()
  const width = Math.min(500, Math.max(320, Math.round(pb.width * 0.92)))
  const height = Math.min(640, Math.max(400, Math.round(pb.height * 0.85)))
  popupView.setBounds({
    x: pb.x + Math.round((pb.width - width) / 2),
    y: pb.y + Math.round((pb.height - height) / 2),
    width,
    height
  })
}

function closePopupPane () {
  const popup = state.popupView
  if (!popup) return
  state.popupView = null
  try { state.win.contentView.removeChildView(popup) } catch {}
  try { if (!popup.webContents.isDestroyed()) popup.webContents.close() } catch {}
  // The opener page keeps the keyboard — SSO hand-back lands where the user was.
  if (state.mode === 'browser' && !state.pageView.webContents.isDestroyed()) {
    state.pageView.webContents.focus()
  }
}

function focusTerm () {
  const { win, termView } = state
  // NEVER pull OS-level focus. Every reader-refocus path is IN-WINDOW discipline only:
  // if the user switched to another app, the window is unfocused and we stay away —
  // webContents.focus() re-activates the whole app (field-reported focus trap on macOS,
  // reproduced under openbox; gate-focus-os pins this). When the user returns, the
  // window 'focus' handler restores reader focus.
  if (!win || win.isDestroyed() || !win.isFocused()) return
  if (!termView.webContents.isDestroyed()) termView.webContents.focus()
}

// The launcher pane is display-only: it shows exactly when the TUI says its launcher
// screen is up (msg.visible) AND we're in reader mode. Any change to either input
// re-evaluates here — never focus it, just toggle visibility.
function applyLauncherVisibility () {
  const v = state.launcherView
  if (!v || v.webContents.isDestroyed()) return
  const msg = state.launcherMsg
  const show = !!(msg && msg.visible && state.mode === 'reader')
  v.setVisible(show)
  state.launcherShown = show
}

// The link-tree pane mirrors the launcher pane's doctrine: display-only, shows
// exactly when the TUI says the link list is up (msg.visible) AND we're in
// reader mode; never focused.
function applyLinkTreeVisibility () {
  const v = state.linkView
  if (!v || v.webContents.isDestroyed()) return
  const msg = state.linkTreeMsg
  const show = !!(msg && msg.visible && state.mode === 'reader')
  v.setVisible(show)
  state.linkTreeShown = show
}

// The click → the TUI. The shell NEVER flips the drawer itself: .NET owns the dock
// state (_userWantsDock / _isDocked) and reconciles it on every navigation, so a
// shell-local setPaneVisible would make the next '|' a silent no-op, leave the status
// bar and the link-tree pane's "⇉ docked" badge lying, stop the spotlight following the
// selection, and let a background preload slam the drawer shut again. Writing the byte
// straight to the pty is byte-identical to a real keystroke at every layer above it —
// and unlike forwardToTerm it needs no renderer and wins no focus race.
function requestDockToggle () {
  // Re-check the SAME predicate the visibility rule uses — a click that raced a state
  // change must not reach the pty. '|' is unbound in launcher mode and would be typed
  // into the URL bar instead of toggling anything.
  if (!state.ptyProc || !handleActionable()) return
  state.ptyProc.write('|')
}

// Native open dialog for the .NET side (pickPath request). One at a time; focus returns to
// whichever pane owns the keyboard in the current mode, so the next keypress lands there.
let pickPathOpen = false
async function pickPath (p) {
  if (pickPathOpen) return { canceled: true, path: null, busy: true }
  pickPathOpen = true
  try {
    const kind = p.kind === 'file' || p.kind === 'either' ? p.kind : 'folder'
    const properties = kind === 'file' ? ['openFile']
      : kind === 'either' && process.platform === 'darwin' ? ['openFile', 'openDirectory']
        : ['openDirectory']
    properties.push('dontAddToRecent')
    const opts = { properties }
    for (const k of ['title', 'message', 'buttonLabel']) if (typeof p[k] === 'string') opts[k] = p[k]
    if (typeof p.defaultPath === 'string' && p.defaultPath) opts.defaultPath = p.defaultPath
    const r = await dialog.showOpenDialog(state.win, opts)
    return { canceled: !!r.canceled || !r.filePaths.length, path: r.canceled || !r.filePaths.length ? null : r.filePaths[0] }
  } catch (err) {
    return { canceled: true, path: null, error: String(err) }
  } finally {
    pickPathOpen = false
    try {
      if (state.mode === 'browser') state.pageView.webContents.focus()
      else focusTerm()
    } catch {}
  }
}

function setMode (m) {
  if (state.mode === m) return
  console.error(`[shell] mode → ${m}`)
  state.mode = m
  applyLauncherVisibility() // reader↔browser flips the launcher pane's visibility
  applyLinkTreeVisibility() // …and the link-tree pane's (workspace-vingi)
  if (m === 'reader') focusTerm()
  else state.pageView.webContents.focus()
  if (state.channelServer) state.channelServer.broadcast('mode', { mode: m })
  // The terminal pane's focus keeper must stand down in browser mode: inside embedded
  // views document.hasFocus() tracks WINDOW focus, so an un-gated keeper steals
  // webContents focus back from the page every tick.
  if (!state.termView.webContents.isDestroyed()) state.termView.webContents.send('wc:mode', m)
}

// workspace-grgrs: ad / user-sync iframes in fetch, prefetch and routine pages are never
// seen by anyone and the .NET side reads only the main document, so cross-site subframes
// requested by a hidden tagged page are cancelled. Bot-challenge frames are always allowed:
// managed challenges solve themselves through them. The visible pane and popups are untouched.
const TWO_LEVEL_SUFFIXES = new Set([
  'co.uk', 'com.au', 'co.jp', 'co.nz', 'com.br', 'co.in', 'org.uk', 'ac.uk', 'gov.uk',
  'com.mx', 'co.za', 'com.sg', 'com.hk', 'com.tr', 'com.cn', 'ne.jp', 'or.jp'
])
function siteOf (hostname) {
  const host = String(hostname || '').toLowerCase().replace(/\.$/, '')
  if (!host.includes('.') || host.includes(':') || /^\d+(\.\d+){3}$/.test(host)) return host
  const labels = host.split('.')
  const last2 = labels.slice(-2).join('.')
  return TWO_LEVEL_SUFFIXES.has(last2) && labels.length >= 3 ? labels.slice(-3).join('.') : last2
}
function isChallengeFrame (u) {
  const h = u.hostname.toLowerCase()
  const under = d => h === d || h.endsWith('.' + d)
  if (h === 'challenges.cloudflare.com' || h === 'www.recaptcha.net') return true
  if (h === 'www.google.com' && u.pathname.startsWith('/recaptcha')) return true
  return ['hcaptcha.com', 'captcha-delivery.com', 'arkoselabs.com', 'px-cdn.net', 'perimeterx.net'].some(under)
}
function shouldBlockBackgroundFrame ({ url, topUrl }) {
  try {
    const f = new URL(url)
    const t = new URL(topUrl)
    if (!/^https?:$/.test(f.protocol) || !/^https?:$/.test(t.protocol)) return false
    if (isChallengeFrame(f)) return false
    return siteOf(f.hostname) !== siteOf(t.hostname)
  } catch { return false }
}
// Hidden tagged pages only: state.pages also holds the visible pane under 'lens'.
function isBackgroundPage (wc) {
  for (const view of state.pages.values()) {
    if (view !== state.pageView && view.webContents === wc) return true
  }
  return false
}

// Hidden, tagged pages the .NET side adopts over CDP (fetch/prefetch). They are real
// members of a headful browser window — sized like tabs, just not visible. Never headless.
function createTaggedPage (tag) {
  if (state.pages.has(tag)) return { existed: true }
  const view = new WebContentsView({
    webPreferences: { partition: 'persist:wirecopy', backgroundThrottling: false }
  })
  view.setVisible(false)
  state.win.contentView.addChildView(view, 0) // bottom of the z-order, under the panes
  view.setBounds({ x: 0, y: 0, width: 1280, height: 720 })
  view.webContents.loadURL('about:blank#wc-' + tag).catch(() => {})
  state.pages.set(tag, view)
  return { existed: false }
}

function setPaneVisible (on) {
  const next = !!on
  // The .NET side reconciles pane state on every navigation — a repeated same-state
  // call must NOT retrigger (or snap) an animation in flight.
  if (state.revealed === next) return
  state.revealed = next
  if (!next) closePopupPane() // a popup must never float orphaned over the full reader
  if (PANE_ANIM_DISABLED) {
    layout()
  } else if (trans) {
    if (trans.phase === 'prep') {
      // Flipped again before the overlay armed: nothing is covering the window yet —
      // snap instantly to the (new) target.
      abortTransition()
      place()
      positionPopup()
    } else {
      reverseTransition()
    }
  } else {
    beginTransition(next)
  }
  if (!next) focusTerm()
}

// Reroute a key that landed on a page (reader mode) into the terminal — the user's
// keystroke is NEVER lost, no matter who won a focus race at that instant.
const KEYCODE_MAP = { ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left', ArrowRight: 'Right', ' ': 'Space' }
function forwardToTerm (input) {
  const wc = state.termView.webContents
  if (wc.isDestroyed()) return
  const keyCode = KEYCODE_MAP[input.key] || input.key
  const modifiers = []
  if (input.shift) modifiers.push('shift')
  if (input.control) modifiers.push('control')
  if (input.alt) modifiers.push('alt')
  if (input.meta) modifiers.push('meta')
  if (input.type === 'keyUp') {
    wc.sendInputEvent({ type: 'keyUp', keyCode, modifiers })
    return
  }
  wc.sendInputEvent({ type: 'keyDown', keyCode, modifiers })
  if (input.key.length === 1) wc.sendInputEvent({ type: 'char', keyCode: input.key, modifiers })
}

function attachFocusDoctrine (pageView) {
  const wc = pageView.webContents
  // Deferred bounce: a click into the pane emits page-focus BEFORE the mouseDown handler
  // flips the mode — an instant bounce would yank focus back and undo the user's
  // deliberate entry (the electron#42922 event-storm trap).
  wc.on('focus', () => setTimeout(() => { if (state.mode === 'reader') focusTerm() }, 30))
  const refocus = () => { if (state.mode === 'reader') focusTerm() }
  wc.on('did-finish-load', refocus)
  wc.on('did-finish-load', () => applyUiMode('term'))
  wc.on('did-navigate', refocus)
  wc.on('did-frame-navigate', refocus)
  wc.on('before-input-event', (e, input) => {
    if (state.mode === 'reader') { e.preventDefault(); forwardToTerm(input); return }
    // Esc can arrive as keyDown OR rawKeyDown depending on the renderer's dispatch path.
    // It peels one layer at a time: an open SSO popup closes first; reader mode second.
    if ((input.type === 'keyDown' || input.type === 'rawKeyDown') && input.key === 'Escape') {
      e.preventDefault()
      if (state.popupView) closePopupPane()
      else setMode('reader')
    }
  })
  // A CLICK into the pane is a deliberate user gesture → browser mode. (Keyboard-side
  // stealing never carries a real mouseDown, so this cannot be triggered by page JS.)
  wc.on('input-event', (_e, input) => {
    if (state.mode === 'reader' && state.revealed && input.type === 'mouseDown') setMode('browser')
  })
  // window.open routing (workspace-y0bi): a REAL popup (window.open with features —
  // the SSO shape: Google/Apple sign-in) gets an owned TEMP PANE over the page pane;
  // popup-preload.js shims window.opener.postMessage/window.close over IPC (relayed
  // into this opener page with the popup's real origin). Everything else (_blank
  // links) stays same-pane. NOTE: the createWindow-override route is a dead end here —
  // returning a WebContentsView's contents from it WEDGES Electron 43's main loop
  // (spike-proven: setImmediate/timers stop right after the callback returns).
  wc.setWindowOpenHandler(details => {
    if (isForeignFileUrl(details.url)) return { action: 'deny' } // workspace-80vp3: no pane shows a local file
    if (details.disposition === 'new-window') {
      openPopupPane(details.url)
      return { action: 'deny' }
    }

    wc.loadURL(details.url).catch(() => {})
    return { action: 'deny' }
  })
}

function openPopupPane (url) {
  closePopupPane() // one at a time — a fresh SSO popup replaces a stale one
  const popup = new WebContentsView({
    webPreferences: {
      partition: 'persist:wirecopy',
      preload: path.join(__dirname, 'popup-preload.js'),
      contextIsolation: false,
      sandbox: false,
      nodeIntegration: false
    }
  })
  state.popupView = popup
  state.win.contentView.addChildView(popup) // topmost
  positionPopup()
  popup.webContents.loadURL(url).catch(() => {})
  setTimeout(() => { try { popup.webContents.focus() } catch {} }, 80)
  popup.webContents.once('destroyed', () => {
    if (state.popupView === popup) closePopupPane()
  })
  popup.webContents.on('before-input-event', (e, input) => {
    if ((input.type === 'keyDown' || input.type === 'rawKeyDown') && input.key === 'Escape') {
      e.preventDefault()
      closePopupPane()
    }
  })
  // The popup itself never spawns further windows — nested opens stay in place.
  popup.webContents.setWindowOpenHandler(({ url: nested }) => {
    popup.webContents.loadURL(nested).catch(() => {})
    return { action: 'deny' }
  })
  console.error('[shell] SSO popup pane opened: ' + url)
}

function spawnTui () {
  // Dev: the repo's ./dotnet wrapper + Release dll. Packaged: the bundled self-contained
  // apphost under resources/api — no SDK/runtime on the machine, no repo layout.
  let file
  let baseArgs
  if (PACKAGED) {
    file = path.join(API_DIR, process.platform === 'win32' ? 'WireCopy.API.exe' : 'WireCopy.API')
    baseArgs = []
  } else {
    file = process.env.WIRECOPY_SHELL_DOTNET || path.join(ROOT, 'dotnet')
    baseArgs = ['exec', process.env.WIRECOPY_SHELL_TUI_DLL ||
      path.join(ROOT, 'src/WireCopy.API/bin/Release/net10.0/WireCopy.API.dll')]
  }
  // Spawned before the renderer has measured itself (workspace-ak0kq): fall back to the
  // remembered grid, then to a sane default. term:ready corrects it if it differs.
  const cols = state.ptyDims.cols || termGrid.cols
  const rows = state.ptyDims.rows || termGrid.rows
  const env = {
    ...process.env,
    TERM: 'xterm-256color',
    COLORTERM: 'truecolor',
    WIRECOPY_SHELL: '1',
    WIRECOPY_SHELL_CHANNEL: state.channelServer ? state.channelServer.socketPath : '',
    // The page driver runs on this executable started as plain Node (driver-node.sh), not
    // on the 116 MB copy of Node the driver package ships, which the package leaves out.
    WIRECOPY_SHELL_NODE: process.execPath
  }
  // In the package the script already sits where the driver looks for its Node
  // (build-desktop.sh). In dev the build output still has the shipped copy, so point the
  // driver at the script here: dev runs on the same Node the package does.
  if (!PACKAGED && process.platform !== 'win32') {
    env.PLAYWRIGHT_NODEJS_PATH = path.join(__dirname, 'driver-node.sh')
  }
  // The pty is ONE stream: node-pty hands the child the slave for stdout AND stderr,
  // so any stderr from the TUI's process tree (a node-driver DeprecationWarning, dotnet
  // diagnostics) would paint INTO the terminal over the TUI's frames — field bug: DEP0169
  // overwrote the status bar. Route fd2 to a log file before exec, the desktop twin of
  // ./run's stderr tee. The path travels by env var so no shell-quoting of the path exists.
  let spawnFile = file
  let spawnArgs = baseArgs
  if (process.platform !== 'win32') {
    const ts = new Date().toISOString().replace(/[:.]/g, '-')
    // This launch's file is the newest, so it is always one of the ones kept.
    pruneLaunchLogs(logDir(), 'shell-child-stderr-', CHILD_STDERR_LOGS_KEPT - 1)
    env.WIRECOPY_SHELL_CHILD_STDERR = path.join(logDir(), `shell-child-stderr-${ts}.log`)
    spawnFile = '/bin/sh'
    spawnArgs = ['-c', 'exec "$0" "$@" 2>>"$WIRECOPY_SHELL_CHILD_STDERR"', file, ...baseArgs]
  }
  bootMark('spawn-tui')
  let firstPtyByte = false
  state.ptyProc = pty.spawn(spawnFile, spawnArgs, {
    name: 'xterm-256color',
    cols: cols || 80,
    rows: rows || 24,
    cwd: PACKAGED ? app.getPath('userData') : ROOT,
    env
  })
  state.ptyProc.onData(d => {
    if (!firstPtyByte) { firstPtyByte = true; bootMark('tui-first-paint') }
    // The TUI can start writing before term.html has finished loading xterm. Its bytes
    // are a cursor-addressed STREAM — dropping any of them corrupts every frame after —
    // so hold them until the renderer says it is listening, then replay in order.
    if (!state.termReady) { state.ptyBacklog.push(d); return }
    // Transition settle heuristic (workspace-tj1z.3): the post-snap reflow is a byte
    // burst on this relay; bytes AFTER the settle capture dirty the seam (gate metric).
    noteFaceUpdate('term', d.length)
    if (!state.termView.webContents.isDestroyed()) state.termView.webContents.send('pty:data', d)
  })
  state.ptyProc.onExit(({ exitCode }) => {
    state.ptyProc = null
    // The TUI is the app: when it exits (user quit / crash), the shell goes with it.
    setTimeout(() => app.quit(), exitCode === 0 ? 0 : 1500)
  })
}

app.whenReady().then(() => {
  bootMark('when-ready')
  // macOS keeps a REAL app menu (About/Quit + Edit clipboard roles + Window) — without
  // an Edit menu Cmd+C/V never reach a page input, and the default menu says "Electron".
  // Linux/Windows shows no menu bar at all. Template built by a pure, in-env-tested
  // helper (workspace-k60z / gate-d8-menu.mjs) rather than confirmed by a Mac eyeball.
  const menuTemplate = buildAppMenuTemplate(process.platform)
  Menu.setApplicationMenu(menuTemplate ? Menu.buildFromTemplate(menuTemplate) : null)

  // App icon (workspace-2o1s3, workspace-0q197): a mac dev run (plain `electron .`) takes
  // build/icon.png on the dock, drawn on the macOS grid — a packaged mac app gets it from
  // icon.icns instead. Linux/Windows take it per window, full-bleed (icons/*.png), so a
  // taskbar's few pixels go to the W rather than to the mac margin.
  if (process.platform === 'darwin' && app.dock && !app.isPackaged) app.dock.setIcon(path.join(__dirname, 'build', 'icon.png'))
  const winIcon = path.join(__dirname, 'build', 'icons', '512x512.png')
  state.win = new BaseWindow({ ...initialBounds(), title: 'Wire Copy', backgroundColor: '#000000', icon: winIcon })

  const wcSession = session.fromPartition('persist:wirecopy')
  wcSession.setUserAgent(CHROME_UA)
  takeDropsIn(session.defaultSession) // workspace-80vp3: both sessions exist by now; idempotent
  takeDropsIn(wcSession)
  wcSession.webRequest.onBeforeRequest((details, callback) => {
    try {
      if (details.resourceType === 'subFrame') {
        const wc = details.webContents || (details.webContentsId != null ? webContents.fromId(details.webContentsId) : null)
        if (wc && isBackgroundPage(wc)) {
          const topUrl = (wc.mainFrame && wc.mainFrame.url) || wc.getURL()
          if (shouldBlockBackgroundFrame({ url: details.url, topUrl })) return callback({ cancel: true })
        }
      }
    } catch { /* never break a request */ }
    callback({})
  })
  // Cert-error parity (workspace-83tf): terminal mode launches its browser with
  // Playwright IgnoreHTTPSErrors=true, so cert-invalid sites/subresources (field log:
  // net_error -201 CERT_DATE_INVALID) load where the shell's strict partition failed.
  // Mirror that tolerance SCOPED to the wirecopy partition — every app pane/page lives
  // there; the default session (and any other partition) stays strict.
  wcSession.setCertificateVerifyProc((_req, cb) => cb(0))
  state.termView = new WebContentsView({
    // backgroundThrottling:false (workspace-1ytix): the launcher and link-tree panes are
    // SIBLING views laid OVER this one, so while either is up Chromium reports
    // visibilityState 'hidden' here and suspends ResizeObserver delivery. term.html's
    // observer is the ONLY thing that tells the pty the window changed size, so a
    // throttled termView froze the pty at its boot dims for as long as a pane was
    // showing: the launcher kept drawing 5 card rows in a 760px window with its footer
    // scrolled off screen, and no amount of resizing ever re-paged it. Measured: with
    // this off, main pushed termBounds 1600x900/1300x760 while the renderer still read
    // inner 1600x1200 and the pty stayed 147x51. This was the only view in the shell
    // without the flag; every other one already sets it.
    webPreferences: { preload: path.join(__dirname, 'preload.js'), backgroundThrottling: false }
  })
  // Every document in the page pane asks for its zoom before it runs anything else
  // (lens-preload.js, a synchronous ask) — so the answer has to be on offer before the
  // pane exists. Anything that is not the pane gets 0, which the preload ignores.
  ipcMain.on('wclens:zoom', e => {
    e.returnValue = state.pageView && e.sender === state.pageView.webContents ? lensZoom() : 0
  })
  ipcMain.on('wclens:scrollbar', (e, px) => {
    if (!state.pageView || e.sender !== state.pageView.webContents) return
    if (!Number.isFinite(px) || px < 0 || px > 64) return
    lensScrollbarPx = Math.round(px)
    syncLensZoom()
  })
  state.pageView = new WebContentsView({
    // backgroundThrottling:false (workspace-tj1z.1): the PARKED pane must keep painting
    // so capturePage returns a real final-size frame at any time — matches the tagged
    // pages below.
    webPreferences: {
      partition: 'persist:wirecopy',
      backgroundThrottling: false,
      preload: path.join(__dirname, 'lens-preload.js')
    }
  })
  // The zoom is applied from inside the page; if that did not happen (the preload did
  // not load) the pane silently falls back to the phone layout. Say so.
  state.pageView.webContents.on('did-finish-load', () => {
    const wc = state.pageView.webContents
    if (!/^https?:/.test(wc.getURL())) return
    // A beat for a zoom sent during the load (a resize, the scrollbar report) to land.
    setTimeout(() => {
      if (wc.isDestroyed()) return
      const want = lensZoom()
      const has = wc.getZoomFactor()
      if (Math.abs(has - want) > 0.02) {
        console.error(`[shell] the live page is not zoomed out to fit its pane (zoom ${has.toFixed(2)}, wanted ${want.toFixed(2)}): it shows the phone layout`)
      }
    }, 400)
  })
  // Tag the lens pane so the .NET driver can adopt it over CDP by URL.
  state.pageView.webContents.loadURL('about:blank#wc-lens').catch(() => {})
  state.pages.set('lens', state.pageView)

  // Transition overlay (workspace-tj1z.2): created ONCE at boot, hidden until a
  // transition shows it (showOverlay re-adds it topmost). Inert by doctrine — it is
  // never focused; its input is forwarded to the terminal below.
  state.overlayView = new WebContentsView({
    webPreferences: {
      preload: path.join(__dirname, 'overlay-preload.js'),
      backgroundThrottling: false
    }
  })
  state.overlayView.setVisible(false)

  // Launcher pane (workspace-wak1s): a display-only WebContentsView mirroring the TUI's
  // launcher screen. Inserted ABOVE termView but BELOW overlayView + popups (both re-add
  // themselves topmost on show), so it covers the terminal's grid launcher while staying
  // under transitions/popups. Strictly display-only — never focused, keys forwarded to
  // the pty (below), so Enter/1-9/o/a/? keep flowing to the TUI underneath.
  state.launcherView = new WebContentsView({
    webPreferences: {
      preload: path.join(__dirname, 'launcher', 'launcher-preload.js'),
      backgroundThrottling: false
    }
  })
  state.launcherView.setVisible(false)

  // Link-tree pane (workspace-vingi): the story list's HTML projection, same
  // display-only doctrine as the launcher pane. Sits above termView (covers the
  // terminal's grid) and below launcherView/overlay/popups.
  state.linkView = new WebContentsView({
    webPreferences: {
      preload: path.join(__dirname, 'linktree', 'linktree-preload.js'),
      backgroundThrottling: false
    }
  })
  state.linkView.setVisible(false)

  // Drawer handle (workspace-2dmuu): the sidecar's pull. Added ABOVE the launcher and
  // link-tree panes (so the bar is never buried by them) and BELOW the overlay — which
  // re-adds itself topmost on every show, and so hides the real handle for the whole
  // transition for free, exactly when the overlay's own proxy is animating in its
  // place. SSO popups also re-add topmost, so they cover it too. That single placement
  // is the entire z-order story; nothing re-orders the handle anywhere.
  state.handleView = new WebContentsView({
    webPreferences: {
      preload: path.join(__dirname, 'handle', 'handle-preload.js'),
      backgroundThrottling: false
    }
  })
  state.handleView.setVisible(false)

  state.win.contentView.addChildView(state.pageView)
  state.win.contentView.addChildView(state.termView)
  state.win.contentView.addChildView(state.linkView)
  state.win.contentView.addChildView(state.launcherView)
  state.win.contentView.addChildView(state.handleView)
  state.win.contentView.addChildView(state.overlayView)
  layout()
  applyHandleVisibility() // false at boot: the lens is still about:blank#wc-lens
  state.win.on('resize', () => { layout(); rememberBounds() })
  state.win.on('move', rememberBounds)
  state.win.on('focus', () => { if (state.mode === 'reader') focusTerm() })
  state.win.on('closed', () => { try { state.ptyProc && state.ptyProc.kill() } catch {} })

  attachFocusDoctrine(state.pageView)

  // Overlay focus doctrine (workspace-tj1z.2): never .focus() it; every key that lands
  // on it mid-transition is forwarded to the pty (keystroke-never-lost); a stolen focus
  // bounces back within 30ms; the enforcement loop below is the third net. Mouse during
  // the ~400ms transition is absorbed (WebContentsView has no setIgnoreMouseEvents).
  state.overlayView.webContents.on('before-input-event', (e, input) => {
    e.preventDefault()
    forwardToTerm(input)
  })
  state.overlayView.webContents.on('did-finish-load', () => applyUiMode('overlay'))
  state.overlayView.webContents.on('focus', () => setTimeout(() => focusTerm(), 30))
  // Launcher pane display-only doctrine (workspace-wak1s): identical treatment to the
  // overlay — it is NEVER .focus()'d; any stray key that lands on it is forwarded to the
  // pty (so Enter/1-9/o/a/? still drive the TUI), and a stolen focus bounces back within
  // 30ms. The enforcement loop below (which only restores termView focus) is untouched.
  state.launcherView.webContents.on('before-input-event', (e, input) => {
    e.preventDefault()
    forwardToTerm(input)
  })
  state.launcherView.webContents.on('focus', () => setTimeout(() => focusTerm(), 30))
  state.launcherView.webContents.on('did-finish-load', () => applyUiMode('launcher'))
  state.linkView.webContents.on('did-finish-load', () => applyUiMode('linktree'))
  // Link-tree pane: identical display-only treatment (workspace-vingi) — every key
  // forwards to the pty so j/k/Enter/s/Tab keep driving the TUI underneath.
  state.linkView.webContents.on('before-input-event', (e, input) => {
    e.preventDefault()
    forwardToTerm(input)
  })
  state.linkView.webContents.on('focus', () => setTimeout(() => focusTerm(), 30))
  // Drawer handle. Display-only in the same sense as the launcher and link-tree panes —
  // no attachFocusDoctrine, no 'input-event' handler, so a click on the bar can never
  // flip the shell into browser mode (that rule lives only on pageView).
  //
  // But NOT the same handlers: launcherView and linkView can only ever be visible in
  // reader mode, so their unguarded bounce is safe. The handle is the first view that
  // stays live in BROWSER mode — where the page rightly owns the keyboard — so both
  // handlers carry pageView's reader-mode guard instead. Unguarded, a stray focus on
  // the bar would yank the keyboard off the page the user is reading, and every key
  // landing here would be re-sent to a terminal that is not listening.
  state.handleView.webContents.on('before-input-event', (e, input) => {
    if (state.mode !== 'reader') return
    e.preventDefault()
    forwardToTerm(input)
  })
  state.handleView.webContents.on('focus', () => setTimeout(() => {
    if (state.mode === 'reader') focusTerm()
  }, 30))
  // Re-assert the orientation whenever the pane (re)loads: placeHandle only pushes on a
  // CHANGE, so a load that lands after the last change would otherwise paint the stale
  // resting state until the next toggle.
  state.handleView.webContents.on('did-finish-load', () => {
    if (state.handleView.webContents.isDestroyed()) return
    sendRailState()
    applyUiMode('handle')
    state.handleReady = true
    refreshHandle()
  })
  // The drawer only exists once there is a page to pull out. did-navigate fires on the
  // lens's own navigations, which is exactly when availability changes.
  state.pageView.webContents.on('did-navigate', () => applyHandleVisibility())
  state.pageView.webContents.on('did-navigate-in-page', () => applyHandleVisibility())
  // Type-scale zoom is a shell concern: intercept Cmd/Ctrl +/-/0 on the terminal pane
  // before xterm sees them (the TUI binds no such chords — Ctrl+D/U/P/L only).
  state.termView.webContents.on('before-input-event', (e, input) => {
    if (handleZoomKey(input)) e.preventDefault()
  })
  try {
    state.termView.webContents.on('blur', () => {
      setTimeout(() => { if (state.mode === 'reader') focusTerm() }, 30)
    })
  } catch {}
  setInterval(() => {
    const { win, termView } = state
    if (state.mode === 'reader' && win && !win.isDestroyed() && win.isFocused() &&
        !termView.webContents.isFocused()) focusTerm()
  }, 150)

  // The default session holds only the app's own panes, and nothing in it can be reused
  // by a later launch (see the no-store note on the loopback server). Empty it: this is
  // what gives back the copies earlier versions left behind on every launch. The live
  // pages' session ('persist:wirecopy' — logins, site data, their cache) is not touched.
  session.defaultSession.clearCache().catch(() => {})
  session.defaultSession.clearCodeCaches({}).catch(() => {})

  // Control channel: up BEFORE the TUI spawns so the child can connect at boot.
  sweepStaleChannelSockets()
  const socketPath = path.join(os.tmpdir(), `wirecopy-shell-${process.pid}.sock`)
  state.channelServer = channel.serve({
    socketPath,
    log: msg => console.error('[shell] ' + msg),
    handlers: {
      hello: () => {
        // The TUI is listening: hand over any document that arrived while it was starting.
        documents.tuiReady = true
        setImmediate(flushDocuments)
        setImmediate(flushPagesToRead)
        return { cdpEndpoint: `http://127.0.0.1:${CDP_PORT}`, caps: { pickPath: true, documents: true, readPage: true } }
      },
      pickPath: p => pickPath(p || {}),
      // workspace-5i3dy: can the browser the pages load in look this name up? The TUI's
      // availability check asks; the answer is this resolver's own (never a cached one),
      // which is what a page load will get. A dead name server takes it 30-60 s to say no.
      // `own` asks this computer's lookup even while the other one is in use (workspace-39bia).
      resolveHost: async p => {
        try {
          const r = await session.fromPartition('persist:wirecopy').resolveHost(String(p.host || ''),
            { cacheUsage: 'disallowed', ...(p.own ? { secureDnsPolicy: 'disable' } : {}) })
          const addresses = ((r && r.endpoints) || []).map(e => e && e.address).filter(Boolean)
          return { resolved: addresses.length > 0, addresses }
        } catch (err) {
          return { resolved: false, addresses: [], error: String((err && err.message) || err) }
        }
      },
      // workspace-39bia: the second way to look a name up. On 11 Dec 2026 this computer's lookup
      // stopped answering while connections by address still worked, and this browser, which
      // asked nothing else, loaded no page for nine hours. `on` moves every lookup to HTTPS at
      // the public services above (reached by address, so no name is needed to find them);
      // off puts this computer's lookup back. The TUI decides when; this only switches.
      otherLookup: p => {
        if (!OTHER_LOOKUP.length) return { on: false, available: false } // switched off: nothing to change
        const on = !!p.on
        try {
          app.configureHostResolver(on ? { secureDnsMode: 'secure', secureDnsServers: OTHER_LOOKUP } : {})
          otherLookupOn = on
          console.error(`[shell] name lookups: ${on ? 'public service over HTTPS (' + OTHER_LOOKUP.join(', ') + ')' : "this computer's own"}`)
        } catch (err) {
          console.error(`[shell] switching name lookups failed: ${(err && err.message) || err}`)
          return { on: otherLookupOn, error: String((err && err.message) || err) }
        }
        return { on: otherLookupOn, available: true }
      },
      setPane: p => { setPaneVisible(!!p.visible); return { visible: state.revealed } },
      // Deterministic settle signal (workspace-tj1z.3): the TUI rendered a frame at
      // these dims. Only the CURRENT pty size counts — an ack for the pre-snap size
      // is not the reflow the transition is waiting for.
      resized: p => {
        // The 'resized' ack says the TERMINAL rewrapped — which is also when the TUI
        // pushes the panes their post-resize state, so it is a valid readiness signal for
        // any face. What differs per face is the SECOND half of the rule: `rendered`
        // additionally requires 50ms of quiet on the face's OWN update stream (pty bytes
        // for the terminal, state pushes for a pane), and that is what faceLast carries
        // (workspace-l8td0).
        if (trans && Number(p.cols) === state.ptyDims.cols) trans.reflowRendered = true
        return {}
      },
      setMode: p => { setMode(p.mode === 'browser' ? 'browser' : 'reader'); return { mode: state.mode } },
      // Launcher pane state (workspace-wak1s): the TUI owns all launcher logic; the shell
      // just mirrors it. Store the whole params object, recompute visibility (visible &&
      // reader mode), and forward the payload verbatim to the pane — the shell never
      // interprets `state`.
      launcherState: p => {
        state.launcherMsg = p
        noteFaceUpdate('launcher', 1)
        applyLauncherVisibility()
        refreshHandle() // the drawer's pull hides while the launcher is up
        if (state.launcherView && !state.launcherView.webContents.isDestroyed()) {
          state.launcherView.webContents.send('wc:launcher', p)
        }
        return {}
      },
      // Routine colour mode (workspace-wyvga.2): {mode:'normal'|'routine', modeVariant:'amber'|'cyan'}.
      // Cached so a view that (re)loads later is coloured on load.
      uiMode: p => {
        state.uiMode = { mode: p.mode === 'routine' ? 'routine' : 'normal', modeVariant: p.modeVariant === 'cyan' ? 'cyan' : 'amber' }
        applyUiMode()
        return {}
      },
      // The theme's colours (workspace-knw9x.6): {palette: {green: '#ffaf00', …} | null}.
      // Cached like uiMode, and painted into every view.
      theme: p => {
        state.palette = cleanPalette(p.palette)
        applyUiMode()
        return {}
      },
      // Link-tree pane state (workspace-vingi): same contract as launcherState —
      // the TUI owns all link-list logic; the shell mirrors visibility and forwards
      // the payload verbatim without interpreting `state`.
      linkTreeState: p => {
        state.linkTreeMsg = p
        noteFaceUpdate('linktree', 1)
        applyLinkTreeVisibility()
        if (state.linkView && !state.linkView.webContents.isDestroyed()) {
          state.linkView.webContents.send('wc:linktree', p)
        }
        return {}
      },
      // The live-page rail (see railCue / handleActionable): whether '|' can summon a page
      // before the pane has held one, and the key cue to draw. Display-only — the pane
      // itself still moves only on setPane.
      railState: p => {
        const c = p && p.cue
        state.rail = {
          summonable: !!(p && p.summonable),
          cue: c && typeof c.key === 'string'
            ? { key: c.key, action: String(c.action || ''), reason: c.reason ? String(c.reason) : null }
            : null
        }
        sendRailState()
        refreshHandle()
        return {}
      },
      createPage: p => createTaggedPage(String(p.tag || ''))
    }
  })

  // Terminal pane UI over a loopback-only static server: term.html's node_modules/*
  // asset URLs resolve against the per-platform DEPS dir (file:// can't parameterize
  // that), and module/wasm loading gets a real origin for future pane variants.
  const http = require('http')
  const MIME = { '.html': 'text/html', '.js': 'text/javascript', '.mjs': 'text/javascript', '.css': 'text/css', '.wasm': 'application/wasm', '.ttf': 'font/ttf', '.woff2': 'font/woff2' }
  const termSrv = http.createServer((req, res) => {
    const rel = decodeURIComponent(new URL(req.url, 'http://x/').pathname)
    const fp = rel.startsWith('/node_modules/')
      ? path.join(DEPS, rel.slice('/node_modules/'.length))
      : path.join(__dirname, rel)
    const rootOk = fp.startsWith(DEPS) || fp.startsWith(__dirname)
    if (!rootOk || !fs.existsSync(fp) || fs.statSync(fp).isDirectory()) { res.writeHead(404); res.end(); return }
    // no-store: these are the app's own files, read off the local disk. The port — and
    // so the address — is new on every launch, so a cached copy can never be used again;
    // without this each launch left another full set (xterm.js alone is half a megabyte)
    // in the browser cache until the cache hit its ceiling.
    res.writeHead(200, {
      'content-type': MIME[path.extname(fp)] || 'application/octet-stream',
      'cache-control': 'no-store'
    })
    fs.createReadStream(fp).pipe(res)
  })
  termSrv.listen(0, '127.0.0.1', () => {
    // Initial type scale + platform ride the query string so the FIRST fit computes at
    // the right cell size (no boot-time double resize); live zoom arrives over wc:font.
    state.termView.webContents.loadURL(
      `http://127.0.0.1:${termSrv.address().port}/term.html?font=${termFontSize}&plat=${process.platform}`)
    // Overlay loads ONCE from the same loopback server — no #wc- fragment, so the CDP
    // driver can never adopt it; a per-transition loadURL would risk the electron#42578
    // focus steal (workspace-tj1z.2).
    state.overlayView.webContents.loadURL(
      `http://127.0.0.1:${termSrv.address().port}/overlay.html`)
    // Launcher pane (workspace-wak1s/e2qz3): same loopback server. The persisted zoom
    // rides ?font= so the pane scales (zoom = px/18, template's job) before first paint.
    // A missing template (authored in parallel) 404s — guard so a load failure logs and
    // never crashes the shell; the pane simply stays blank until the file lands.
    state.launcherView.webContents.loadURL(
      `http://127.0.0.1:${termSrv.address().port}/launcher/launcher.html?font=${termFontSize}`)
      .catch(err => console.error('[shell] launcher pane load failed (template may not exist yet): ' + err))
    // Link-tree pane (workspace-vingi): same loopback server + zoom contract.
    state.linkView.webContents.loadURL(
      `http://127.0.0.1:${termSrv.address().port}/linktree/linktree.html?font=${termFontSize}`)
      .catch(err => console.error('[shell] link-tree pane load failed: ' + err))
    // Drawer handle (workspace-2dmuu): chrome, not content — it does NOT ride the
    // ?font= zoom contract. A window's frame does not grow when you enlarge the type
    // inside it, and the bar has to keep its exact relationship to the 8px dock strip.
    state.handleView.webContents.loadURL(
      `http://127.0.0.1:${termSrv.address().port}/handle/handle.html` +
      `?orient=${state.handleOrient}&action=${encodeURIComponent(railAction(state.revealed))}`)
      .catch(err => console.error('[shell] handle pane load failed: ' + err))

    // workspace-ak0kq: start the .NET child NOW rather than waiting for term:ready.
    // The TUI's ~0.5s boot shares nothing with the terminal renderer's — which has to
    // spawn a renderer process, parse half a megabyte of xterm.js and resolve a webfont
    // gate before it can report a size — so the two belong in parallel. Safe here and
    // not earlier: the control channel above is already listening, so the child can
    // connect the moment it starts. It spawns at the remembered grid; term:ready
    // corrects the size and releases the buffered output.
    if (!state.ptyProc) spawnTui()
  })

  // Drawer-handle click (workspace-2dmuu). Sender-guarded like the overlay acks. This
  // is the ONLY renderer→main message the handle can send, and all it does is put a
  // '|' on the TUI's stdin — the shell never decides the drawer's state.
  // workspace-knw9x.1: a pane measured its grid and rows after painting; pass it to the app,
  // which counts rows from it. Only from the two panes, and only plain numbers and short words.
  ipcMain.on('wc:paneMetrics', (e, m) => {
    const from = [state.launcherView, state.linkView].some(v => v && !v.webContents.isDestroyed() && v.webContents === e.sender)
    if (!from || !m || typeof m !== 'object' || !state.channelServer) return
    const num = v => (Number.isFinite(Number(v)) ? Number(v) : 0)
    state.channelServer.broadcast('paneMetrics', {
      pane: m.pane === 'linktree' ? 'linktree' : 'launcher',
      key: String(m.key || '').slice(0, 80),
      cols: Math.trunc(num(m.cols)),
      rows: Math.trunc(num(m.rows)),
      gridPx: num(m.gridPx),
      markTopPx: num(m.markTopPx),
      markBottomPx: num(m.markBottomPx),
      rowMinPx: num(m.rowMinPx),
      rowMaxPx: num(m.rowMaxPx),
      sectionPx: num(m.sectionPx)
    })
  })
  ipcMain.on('wch:toggle', e => {
    if (!state.handleView || e.sender !== state.handleView.webContents) return
    requestDockToggle()
  })
  // The same click, landing on the overlay's proxy while the stage covers the window.
  // Without it the bar would be a visibly animating control that ignores the mouse for
  // the ~340ms it is most obviously there, while | reverses cleanly the whole time.
  ipcMain.on('wcov:handleClick', e => {
    if (!state.overlayView || e.sender !== state.overlayView.webContents) return
    requestDockToggle()
  })

  // Overlay transition acks (workspace-tj1z.3/.4).
  ipcMain.on('wcov:armed', (e, gen) => {
    if (e.sender !== state.overlayView.webContents) return
    if (trans && trans.gen === gen && trans.phase === 'prep') onOverlayArmed(trans)
  })
  ipcMain.on('wcov:done', (e, p) => {
    if (e.sender !== state.overlayView.webContents) return
    const t = trans
    if (!t || !p || p.gen !== t.gen) return
    if (p.phase === 'slide') t.slideDone = true
    if (p.phase === 'crossfade') t.xfadeDone = true
    maybeDrop(t)
  })

  // SSO popup opener bridge (workspace-y0bi): the popup's shimmed opener.postMessage
  // arrives here and is REPLAYED into the opener page as a real MessageEvent carrying
  // the popup's actual origin; the shimmed window.close() tears the pane down. Both
  // are sender-guarded to the live popup only.
  ipcMain.on('wcpopup:post', (e, json) => {
    if (!state.popupView || e.sender !== state.popupView.webContents) return
    let origin = 'null'
    try { origin = new URL(e.sender.getURL()).origin } catch {}
    state.pageView.webContents.executeJavaScript(
      `window.dispatchEvent(new MessageEvent('message', { data: ${json}, origin: ${JSON.stringify(origin)} }))`
    ).catch(() => {})
  })
  ipcMain.on('wcpopup:close', e => {
    if (state.popupView && e.sender === state.popupView.webContents) closePopupPane()
  })

  ipcMain.on('term:ready', (_e, dims) => {
    bootMark('term-ready')
    state.ptyDims = dims
    // Remember the real grid so the NEXT launch can spawn straight into it.
    if (dims.cols > 0 && dims.rows > 0) {
      termGrid = { cols: dims.cols, rows: dims.rows }
      writeJson(prefsFile('term-prefs.json'), { fontSize: termFontSize, ...termGrid })
    }
    if (state.ptyProc) state.ptyProc.resize(dims.cols, dims.rows)
    else spawnTui()
    // Release everything the TUI wrote while the renderer was still loading, in order,
    // BEFORE any later pty:data can overtake it.
    state.termReady = true
    if (state.ptyBacklog.length) {
      const backlog = state.ptyBacklog.join('')
      state.ptyBacklog = []
      if (!state.termView.webContents.isDestroyed()) state.termView.webContents.send('pty:data', backlog)
    }
  })
  ipcMain.on('pty:input', (_e, d) => { if (state.ptyProc) state.ptyProc.write(d) })
  // workspace-80vp3: files dropped on one of the app's OWN panes. A web page in the live
  // pane has no bridge to this and could not name a local file if it did.
  ipcMain.on('doc:open', (e, paths) => {
    const own = [state.termView, state.launcherView, state.linkView]
      .some(v => v && !v.webContents.isDestroyed() && v.webContents === e.sender)
    if (own && Array.isArray(paths)) openDocuments(paths)
  })
  ipcMain.on('clip:write', (_e, t) => { if (typeof t === 'string') clipboard.writeText(t) })
  ipcMain.on('term:resize', (_e, dims) => {
    state.ptyDims = dims
    if (state.ptyProc) state.ptyProc.resize(dims.cols, dims.rows)
    // Settle anchor (workspace-tj1z.3): the reflow the transition waits for follows
    // THIS resize.
    if (trans) {
      trans.resizeSeen = true
      trans.resizeAt = Date.now()
    }
  })

  // Dev/gate hooks (local IPC via the terminal pane; production control arrives over
  // the WIRECOPY_SHELL_CHANNEL socket in a later phase).
  ipcMain.on('wcdev:reveal', (_e, on) => setPaneVisible(on))
  ipcMain.on('wcdev:mode', (_e, m) => setMode(m === 'browser' ? 'browser' : 'reader'))
  ipcMain.handle('wcdev:state', () => ({
    mode: state.mode,
    revealed: state.revealed,
    rail: state.rail,
    railCue: railCue(),
    ptyDims: state.ptyDims,
    winBounds: state.win.getBounds(),
    termFontSize,
    popupOpen: !!state.popupView,
    popupBounds: state.popupView ? state.popupView.getBounds() : null,
    paneAnimating: !!trans,
    overlayShown: !!state.overlayShown,
    transPhase: trans ? trans.phase : null,
    transTarget: trans ? trans.target : null,
    transGen,
    seamDirty: lastSeamDirty,
    seamMarks: lastSeamMarks,
    paneShown: state.paneShown,
    launcherShown: !!state.launcherShown,
    launcherBounds: state.launcherView ? state.launcherView.getBounds() : null,
    linkTreeShown: !!state.linkTreeShown,
    linkTreeBounds: state.linkView ? state.linkView.getBounds() : null,
    handleShown: !!state.handleShown,
    handleOrient: state.handleOrient,
    handleBounds: state.handleView ? state.handleView.getBounds() : null,
    handleFocused: state.handleView ? state.handleView.webContents.isFocused() : false,
    contentSize: state.win.getContentSize(),
    // Screen coordinates of the content origin — a gate needs these to aim a REAL
    // xdotool click at a view, since xdotool works in root coordinates and every
    // bounds value here is content-relative.
    contentBounds: state.win.getContentBounds(),
    termBounds: state.termView.getBounds(),
    pageBounds: state.pageView.getBounds(),
    pageZoom: state.pageView.webContents.getZoomFactor(),
    pageScrollbarPx: lensScrollbarPx,
    termFocused: state.termView.webContents.isFocused(),
    pageFocused: state.pageView.webContents.isFocused()
  }))
  ipcMain.handle('wcdev:lensEval', async (_e, expr) => {
    try { return await state.pageView.webContents.executeJavaScript(String(expr), true) } catch (err) { return String(err) }
  })
  ipcMain.handle('wcdev:nav', async (_e, url) => {
    try { await state.pageView.webContents.loadURL(url) } catch (err) { return String(err) }
    return 'ok'
  })
  // Gate seam (workspace-83tf): load a URL in a throwaway view on the DEFAULT session —
  // proves cert tolerance stays scoped to the wirecopy partition (control must reject).
  ipcMain.handle('wcdev:probeCertDefaultSession', async (_e, url) => {
    const v = new WebContentsView()
    try { await v.webContents.loadURL(url); return 'loaded' } catch (err) { return String(err) } finally { v.webContents.close() }
  })

  focusTerm()
})

// The socket's name carries this process's id, and it is removed on a normal quit. After
// a crash or a kill nothing removes it, and the next launch — another id — never looks at
// it again. Take away the ones whose process is gone.
function sweepStaleChannelSockets () {
  try {
    for (const name of fs.readdirSync(os.tmpdir())) {
      const m = /^wirecopy-shell-(\d+)\.sock$/.exec(name)
      if (!m || Number(m[1]) === process.pid) continue
      try {
        process.kill(Number(m[1]), 0) // signal 0: only asks whether the process exists
        continue                      // it does — that socket is someone's, leave it
      } catch (err) {
        if (err.code !== 'ESRCH') continue // exists but not ours to signal: leave it
      }
      try { fs.unlinkSync(path.join(os.tmpdir(), name)) } catch {}
    }
  } catch { /* housekeeping must never take the shell down */ }
}

app.on('window-all-closed', () => {
  try { if (state.ptyProc) state.ptyProc.kill() } catch {}
  app.quit()
})

app.on('will-quit', () => {
  try { if (state.channelServer) state.channelServer.close() } catch {}
})
