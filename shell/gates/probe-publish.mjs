// "My runs save but never reach the podcast feed, nothing says so, and I can't find where to
// set it" (workspace-hkwv4). One session in the real desktop shell (headful, under Xvfb) with
// the REAL audio-engine - its narrator is the engine's own stand-in, so a run takes seconds -
// a local stand-in for Google Cloud Storage, and the fixture news site. The engine is walked
// through every state it can be in, the way a person would set it up, and after each step the
// probe reads what Wire Copy says and presses what a person would press:
//
//   A  nothing set up        Settings row, routine page, a run from start to finish, the
//                            launcher badge, the routine's card, the run page and its fix;
//                            the podcast made by hand with p on a reading list (sent to
//                            audio, ends "saved, not published", the audio page and its fix)
//   B  a bucket strangers can list   (audio-engine refuses it)
//   C  a good bucket, no feed yet
//   D  a feed, not chosen as the default
//   E  the default feed chosen       the same routine run again is published; the feed's own
//                            XML lists the episode; every warning is gone
//
// "Opens audio-engine's page" is checked through a stand-in for the program that opens the
// computer's browser (xdg-open here, open on a Mac): it records the address it was given.
//
//   bash scripts/sandbox-x-env.sh && bash scripts/sandbox-audio-engine.sh     (once per container)
//   source ~/.local/bin/x-env.sh && source ~/.local/bin/ae-env.sh
//   node shell/gates/probe-publish.mjs [--no-build] [--skip-podcast] [--only-podcast]
//
// Needs fake-gcs-server on the PATH (github.com/fsouza/fake-gcs-server, one binary).
// Environment: PROBE_DISPLAY, PROBE_CDP, FIXTURE_PORT, ENGINE_PORT, STORAGE_PORT, GUARD_PORT, PROBE_DLL.
import fs from 'node:fs'
import path from 'node:path'
import http from 'node:http'
import { spawn, execFileSync } from 'node:child_process'
import { Env, Cdp, attach, findTarget, pollTermText, sleep, buildTui, check, summary, ROOT } from './lib.mjs'

const argv = process.argv.slice(2)
const ONLY_PODCAST = argv.includes('--only-podcast')
const AE_HOME = process.env.AUDIO_ENGINE_HOME
if (!AE_HOME || !fs.existsSync(path.join(AE_HOME, 'src', 'AudioEngine.Server'))) {
  console.error('no audio-engine checkout: run scripts/sandbox-audio-engine.sh and source ~/.local/bin/ae-env.sh'); process.exit(2)
}
try { execFileSync('fake-gcs-server', ['-h'], { stdio: 'ignore' }) } catch (e) {
  if (e.code === 'ENOENT') { console.error('fake-gcs-server is not on the PATH'); process.exit(2) }
}
if (!argv.includes('--no-build') && !process.env.PROBE_DLL) buildTui('Release')

const FPORT = Number(process.env.FIXTURE_PORT || 8126)
const EPORT = Number(process.env.ENGINE_PORT || 8098)
const GPORT = Number(process.env.STORAGE_PORT || 4453)
const LPORT = Number(process.env.GUARD_PORT || 4454)
const EURL = `http://127.0.0.1:${EPORT}`
const BUCKET = 'wc-feeds'
const env = new Env({ display: process.env.PROBE_DISPLAY || ':96', cdpPort: Number(process.env.PROBE_CDP || 9316), screen: '1500x950x24' })
const xdg = env.extraEnv.XDG_DATA_HOME
const base = path.dirname(xdg)
const dataDir = path.join(xdg, 'WireCopy')
const appCwd = path.join(base, 'app')
const engineData = path.join(base, 'engine-data')
const engineVoices = path.join(base, 'engine-voices')
const binDir = path.join(base, 'bin')
for (const d of [dataDir, appCwd, engineData, engineVoices, binDir]) fs.mkdirSync(d, { recursive: true })
console.log(`[publish] run directory ${base}`)

// ── the program that opens the computer's browser: a stand-in that writes down what it was given
const OPENED = path.join(base, 'opened.log')
fs.writeFileSync(path.join(binDir, 'xdg-open'), `#!/bin/sh\necho "$@" >> "${OPENED}"\n`, { mode: 0o755 })
const opened = () => { try { return fs.readFileSync(OPENED, 'utf8').trim().split('\n').filter(Boolean) } catch { return [] } }

// ── the app starts from the run directory, so its logs never mix with <repo>/logs
const wrapper = path.join(base, 'dotnet-here.sh')
fs.writeFileSync(wrapper, '#!/bin/sh\ncd "$WC_PROBE_CWD" || exit 1\nexec "$WC_PROBE_REAL_DOTNET" "$@"\n', { mode: 0o755 })
const standIn = path.join(AE_HOME, 'tests', 'AudioEngine.Tests', 'Fixtures', 'fake_chatterbox_worker.py')
const engineEnv = {
  AudioEngine__DataDir: engineData,
  AudioEngine__VoicesDir: engineVoices,
  Chatterbox__UvPath: 'python3', Chatterbox__UvArgs: ' ', Chatterbox__WorkerRelativePath: standIn, FAKE_CB_SLOW_MS: '300',
  // the stand-in for Google Cloud Storage, and the address audio-engine asks "can strangers list this bucket?"
  STORAGE_EMULATOR_HOST: `http://127.0.0.1:${GPORT}`,
  AudioEngine__Feeds__PublicBaseUrl: `http://127.0.0.1:${GPORT}`,
  AudioEngine__Feeds__ListGuardBaseUrl: `http://127.0.0.1:${LPORT}`
}
Object.assign(env.extraEnv, {
  WIRECOPY_SHELL_DOTNET: wrapper, WC_PROBE_CWD: appCwd, WC_PROBE_REAL_DOTNET: path.join(ROOT, 'dotnet'),
  ...(process.env.PROBE_DLL ? { WIRECOPY_SHELL_TUI_DLL: process.env.PROBE_DLL } : {}),
  AUDIO_ENGINE_URL: EURL, AUDIO_ENGINE_HOME: AE_HOME, ...engineEnv,
  PATH: `${binDir}:${process.env.PATH}`
})

// ── the routine: the fixture site's World section, first two stories; not due for six hours
fs.writeFileSync(path.join(dataDir, 'bookmarks.json'), JSON.stringify({
  version: 1, bookmarks: [{ name: 'Routine Fixture Gazette', url: `http://127.0.0.1:${FPORT}/` }]
}, null, 2))
const ALL = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday']
const later = new Date(Date.now() + 6 * 3600e3)
fs.writeFileSync(path.join(dataDir, 'schedules.json'), JSON.stringify({
  version: 1,
  recipes: [{
    id: 'b2000000-0000-4000-8000-0000000000f1', name: 'Morning brief', enabled: true, days: ALL,
    localTime: `${String(later.getHours()).padStart(2, '0')}:${String(later.getMinutes()).padStart(2, '0')}`,
    steps: [{
      sourceUrl: `http://127.0.0.1:${FPORT}/`, domain: `127.0.0.1:${FPORT}`,
      configUrlPattern: `^https?://(www\\.)?127\\.0\\.0\\.1:${FPORT}/?`,
      sectionName: 'World', scope: 'PinnedSection', sortOrderFallback: 0, headingAliases: [],
      takeMode: 'TopN', takeCount: 2, positions: [], required: false
    }],
    outputCollectionName: 'Morning brief', version: 1, lastStatus: 'Never', scheduleArmedAtUtc: new Date().toISOString()
  }]
}, null, 2))

// ── the things around the app
const procs = []
const fixture = spawn('python3', [path.join(ROOT, 'scripts', 'routine_fixture_site.py'), '--port', String(FPORT), '--write-config', xdg], { stdio: 'ignore' })
procs.push(fixture)
const storage = spawn('fake-gcs-server', ['-scheme', 'http', '-host', '127.0.0.1', '-port', String(GPORT), '-public-host', `127.0.0.1:${GPORT}`, '-backend', 'memory'], { stdio: 'ignore' })
procs.push(storage)
// "Can strangers list this bucket?" - 403 means no (good), 200 means yes (audio-engine refuses the bucket).
const guard = { status: 403, asked: 0 }
const guardServer = http.createServer((req, res) => { guard.asked++; res.statusCode = guard.status; res.setHeader('content-type', 'application/json'); res.end('{}') })
await new Promise(resolve => guardServer.listen(LPORT, '127.0.0.1', resolve))

const api = async (method, p, body) => {
  const r = await fetch(EURL + p, { method, headers: body ? { 'content-type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined, signal: AbortSignal.timeout(20000) })
  const t = await r.text()
  try { return { status: r.status, json: JSON.parse(t) } } catch { return { status: r.status, text: t.slice(0, 300) } }
}
const engineUp = async () => { try { return (await api('GET', '/healthz')).status === 200 } catch { return false } }
const stopEngine = () => { try { return execFileSync(path.join(AE_HOME, 'run'), ['stop', String(EPORT)], { env: process.env }).toString().trim() } catch (e) { return `stop failed: ${String(e.stderr || e.message).split('\n')[0]}` } }
if (await engineUp()) console.log(`[publish] something already answers on ${EURL}: ${stopEngine()}`)
spawn(path.join(AE_HOME, 'dotnet'), ['run', '--project', 'src/AudioEngine.Server', '-c', 'Release'],
  { cwd: AE_HOME, stdio: 'ignore', detached: true, env: { ...process.env, ...engineEnv, ASPNETCORE_URLS: EURL, AUTH_DISABLED: '1' } }).unref()
{
  let up = false
  for (let i = 0; i < 400 && !(up = await engineUp()); i++) await sleep(1000)
  if (!up) { console.error('[publish] the engine did not come up'); process.exit(1) }
}
const engineCommit = (() => { try { return execFileSync('git', ['-C', AE_HOME, 'log', '-1', '--format=%h %ad', '--date=short']).toString().trim() } catch { return '?' } })()
console.log(`[publish] real audio-engine ${engineCommit} on ${EURL}; storage stand-in on ${GPORT}; list guard on ${LPORT}`)
const preflight = async () => {
  const r = await api('GET', '/v1/preflight?feed=%40default')
  const stop = (r.json?.checks || []).find(c => c.area === 'publishing' && (c.status === 'warn' || c.status === 'fail'))
  return `willPublish=${r.json?.willPublish} ${stop ? `${stop.id}: ${stop.message}` : '(no publishing check failed)'}`
}

// ── the database, read from outside
const dbPath = path.join(dataDir, 'wirecopy.db')
const runRows = () => {
  if (!fs.existsSync(dbPath)) return []
  try {
    return JSON.parse(execFileSync('python3', ['-I', '-c', `
import sqlite3,sys,json
c=sqlite3.connect('file:'+sys.argv[1]+'?mode=ro',uri=True); c.row_factory=sqlite3.Row
print(json.dumps([dict(r) for r in c.execute('select * from ScheduledRuns order by StartedAtUtc')]))`, dbPath]).toString())
  } catch { return [] }
}
const RUN_STATUS = ['Pending', 'Running', 'Completed', 'PartialSuccess', 'Failed', 'Skipped', 'Interrupted']
const appLog = () => {
  const dir = path.join(appCwd, 'logs')
  if (!fs.existsSync(dir)) return ''
  return fs.readdirSync(dir).filter(f => /^wirecopy-\d+\.log$/.test(f)).sort().map(f => fs.readFileSync(path.join(dir, f), 'utf8')).join('')
}

if (process.env.XVFB_PRELOAD) {
  env.up = async function () {
    this.xvfb = spawn('Xvfb', [this.display, '-screen', '0', this.screen, '-xkbdir', process.env.XVFB_XKBDIR],
      { stdio: 'ignore', env: { ...process.env, LD_PRELOAD: process.env.XVFB_PRELOAD } })
    this.procs.push(this.xvfb)
    await sleep(1200)
    this.wm = spawn('openbox', [], { stdio: 'ignore', env: { ...process.env, DISPLAY: this.display } })
    this.procs.push(this.wm)
    await sleep(700)
  }
}

let wid = null
let shots = 0
const shot = name => { try { env.shotWindow(`publish-${String(++shots).padStart(2, '0')}-${name}`, wid) } catch (e) { console.log('      shot failed:', String(e.message).split('\n')[0]) } }
await env.up()
const shell = env.launchShell()
let finishing = false
shell.on('exit', code => {
  if (finishing) return
  console.log(`PROBE ERROR: the shell exited (code ${code}) before the probe was over`)
  console.log((shell.stderrText || '').slice(-1500))
  process.exit(1)
})

try {
  const term = await attach(env.cdpPort, 'term.html', 'terminal')
  const termText = async () => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
  const pane = async () => {
    try {
      const t = await findTarget(env.cdpPort, x => (x.url || '').includes('launcher.html'), 4000, 'launcher')
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = JSON.parse(await c.eval('JSON.stringify(window.__launcherState())')); c.close(); return (v && v.state) || {}
    } catch (e) { return { err: e.message } }
  }
  const k = async (key, wait = 500) => { env.key(key); await sleep(wait) }
  const slots = s => (s.slots || []).filter(x => x.title)
  const slot = (s, title) => slots(s).find(x => x.title === title)
  const says = s => JSON.stringify({ screen: s.screen, title: s.title, tagline: s.tagline, count: s.countLabel, setupHint: s.setupHint, footerHint: s.footerHint, badge: s.footer?.badge, err: s.err })
  const tiles = s => slots(s).map(x => `${x.title}${x.hint ? ` — ${x.hint}` : ''}${x.alert ? ` !! ${x.alert}` : ''}`).join(' | ')
  const everything = s => JSON.stringify(s)
  // Press the digit of the tile with this title, the way a person jumps to it.
  const jumpTo = async title => {
    const s = await pane()
    const at = slots(s).findIndex(x => x.title === title)
    if (at < 0) return false
    await k(String(at + 1), 700)
    return true
  }
  // Wait until the pane says something (a tile screen is repainted when audio-engine answers).
  const until = async (what, pred, ms = 30000) => {
    const t0 = Date.now()
    let s = {}
    while (Date.now() - t0 < ms) { s = await pane(); if (pred(s)) return s; await sleep(700) }
    console.log(`      (waited ${ms / 1000}s for: ${what}) pane: ${says(s)} tiles: ${tiles(s)}`)
    return s
  }
  const finishedRuns = () => runRows().filter(r => RUN_STATUS[r.Status] !== 'Running' && RUN_STATUS[r.Status] !== 'Pending')
  const waitRuns = async (n, ms = 240000) => {
    const t0 = Date.now()
    while (Date.now() - t0 < ms) { if (finishedRuns().length >= n) return finishedRuns()[n - 1]; await sleep(2000) }
    return null
  }

  // The podcast made by hand: a story saved to the Reading List, then p (stage A6). p sends it
  // to audio and leaves the list on screen (workspace-ifd19); the list says by itself when it has
  // ended (here: saved, NOT published), and Shift+P opens the audio page with the cause and the fix.
  const podcastByHand = async () => {
    await k('o', 800); env.type(`http://127.0.0.1:${FPORT}/`); await k('Return', 9000)
    // s on a section heading offers a routine; on a story it saves the story. Light a story first.
    let saved = false
    for (const keys of [['Down'], ['Right', 'Down'], ['Down']]) {
      for (const key of keys) await k(key, 500)
      await k('s', 2500)
      saved = /Saved to Reading List: /.test(appLog())
      if (saved) break
      await k('Escape', 1200)
    }
    console.log(`[A6 saved a story to the Reading List: ${saved}] ${(appLog().match(/Saved to Reading List: .*/) || [''])[0].slice(0, 120)}`)
    shot('A6-story-saved')
    await k('Escape', 1500); await k('Escape', 1500)
    await k('2', 600); await k('Return', 2500)
    console.log('[A6 reading list] ' + (await termText()).slice(0, 200))
    await k('p', 1800)
    // While it is narrated the list's button says to keep reading, and — once audio-engine has
    // said where the episode goes — that it will NOT be published, and why.
    let t6 = ''
    const strip = x => x.replace(/[─╭╮╰╯│]/g, ' ').replace(/\s+/g, ' ')
    for (const t0 = Date.now(); Date.now() - t0 < 20000; await sleep(500)) { t6 = strip(await termText()); if (/Not published: /.test(t6)) break }
    console.log('[A6 while it is narrated] ' + t6.slice(0, 420))
    check('A6 p on the list leaves the list on screen and says it is narrated behind it (no screen of its own)',
      /Reading List \(1 item\)/.test(t6) && /Keep reading — it is narrated behind the page\. Shift\+P shows it\./.test(t6) && !/Generating Podcast/i.test(t6), t6.slice(0, 300))
    check('A6 and, while it is narrated, that it will NOT be published and why',
      /⚠ Not published: audio-engine has no storage bucket set [^…]/.test(t6), t6.slice(0, 420))
    shot('A6-podcast-under-way')
    // Said in passing ("⚠ Audio saved, not published: Reading List · Shift+P says why"), then the line.
    for (const t0 = Date.now(); Date.now() - t0 < 180000; await sleep(700)) { t6 = strip(await termText()); if (/audio saved, not published/i.test(t6)) break }
    console.log('[A6 when it ended] ' + t6.slice(-260))
    check('A6 when it ends the list says, without being asked, that it was saved and NOT published',
      /⚠ (audio saved, not published · Shift\+P|Audio saved, not published: Reading List · Shift\+P says why)/.test(t6) && !/audio ready/i.test(t6), t6.slice(-300))
    shot('A6-podcast-ended')
    await k('shift+p', 2500)
    let s6 = await pane()
    console.log('[A6 audio page] ' + says(s6) + ' tiles: ' + tiles(s6))
    check('A6 Shift+P opens the audio page: "Saved, not published", the cause (no storage bucket), and SET UP PUBLISHING',
      s6.screen === 'audio' && s6.title === 'Saved, not published' && /not published: audio-engine has no storage bucket set/i.test(s6.tagline || '') && !!slot(s6, 'SET UP PUBLISHING'), says(s6) + ' ' + tiles(s6))
    shot('A6-audio-page')
    const n = opened().length
    await jumpTo('SET UP PUBLISHING'); await k('Return', 500)
    for (let i = 0; i < 40 && opened().length === n; i++) await sleep(500)
    await sleep(1500)
    s6 = await pane()
    console.log('[A6 after SET UP PUBLISHING] ' + says(s6))
    check('A6 Enter on SET UP PUBLISHING opens audio-engine\'s settings page', opened().length === n + 1 && opened().at(-1) === `${EURL}/#/settings`, JSON.stringify(opened().slice(n)))
    check('A6 and the page says, in full, what was opened, what to do there, and how to send it again',
      /Opened audio-engine’s podcast feed settings\. Under Podcast feeds, set the storage bucket and its key, then choose the Default feed\..*Then send it again: r/.test(s6.setupHint || ''), says(s6))
    shot('A6-audio-page-after-set-up')
    await k('Escape', 1500); await k('Escape', 1500); await k('Escape', 1500)
  }

  check('launcher painted', (await pollTermText(term, 'Go to URL', 90000)).ok)
  wid = env.activate()
  await sleep(2500)

  // ═════ A. Nothing is set up in audio-engine
  console.log(`\n===== A. audio-engine has nothing set up for publishing  [engine: ${await preflight()}]`)
  if (ONLY_PODCAST) {
    await podcastByHand()
    throw new Error('--only-podcast: stopping here')
  }

  // A1. Settings
  await k('c', 2500)
  let t = (await pollTermText(term, 'NOT PUBLISHED', 30000)).txt || await termText()
  console.log('[A1 settings] ' + (t.match(/Podcast feed.{0,160}/) || [t.slice(0, 300)])[0])
  check('A1 Settings has a "Podcast feed" row that says episodes are NOT PUBLISHED and why (no storage bucket)',
    /Podcast feed\s+NOT PUBLISHED: audio-engine has no storage bucket set/.test(t), (t.match(/Podcast feed.{0,120}/) || [''])[0])
  for (let i = 0; i < 6; i++) await k('Down', 250)
  t = await termText()
  check('A1 the row says where it is set (audio-engine) and that Enter opens that page',
    /Set in audio-engine \(bucket, key, Default feed\)\. Enter opens that page\./.test(t), (t.match(/Set in audio-engine.{0,100}/) || [t.slice(-300)])[0])
  shot('A1-settings-row')
  let before = opened().length
  await k('Return', 4000)
  t = await termText()
  check('A1 Enter on the row opens audio-engine\'s settings page in the browser', opened().length === before + 1 && opened().at(-1) === `${EURL}/#/settings`, JSON.stringify(opened().slice(before)))
  check('A1 and under the row it then says, in full, what was opened and what to do there',
    /Opened audio-engine’s podcast feed settings\. Under Podcast feeds, set the storage bucket and its key, then choose the Default feed\./.test(t), (t.match(/Opened audio-engine.{0,180}/) || [t.slice(-300)])[0])
  shot('A1-settings-after-enter')
  await k('Escape', 1500)

  // A2. The routine's own page
  env.type(':routines'); await sleep(300); await k('Return', 2500)
  await k('1', 600); await k('Return', 2000)
  let s = await until('the routine page with what audio-engine said', x => x.screen === 'routine' && /NOT published/.test(slot(x, 'PODCAST')?.hint || ''))
  console.log(`[A2 routine page] ${says(s)}\n   tiles: ${tiles(s)}`)
  check('A2 the routine page no longer says "episodes go to this feed": its PODCAST tile says NOT published and why',
    slot(s, 'PODCAST')?.hint === 'NOT published: audio-engine has no storage bucket set', slot(s, 'PODCAST')?.hint)
  await jumpTo('PODCAST')
  s = await pane()
  check('A2 with that tile lit the footer says Enter sets up publishing (and n still renames the podcast)',
    (s.hints || []).some(h => h.key === 'Enter' && h.label === 'set up publishing') && (s.hints || []).some(h => h.key === 'n' && h.label === 'rename podcast'), JSON.stringify(s.hints))
  shot('A2-routine-page')
  before = opened().length
  await k('Return', 4000)
  s = await pane()
  console.log(`[A2 after Enter] ${everything(s).slice(0, 700)}`)
  check('A2 Enter there opens audio-engine\'s settings page', opened().length === before + 1 && opened().at(-1) === `${EURL}/#/settings`, JSON.stringify(opened().slice(before)))
  check('A2 and the page says what was opened and what to do there, and keeps saying it',
    /Opened audio-engine’s podcast feed settings\. Under Podcast feeds, set the storage bucket and its key, then choose the Default feed\./.test(everything(s)), (everything(s).match(/Opened audio-engine.{0,200}/) || [says(s)])[0])
  shot('A2-routine-after-enter')

  // A3. A run, from this page: started, left alone, finished while the launcher is showing
  await k('r', 2500)
  s = await until('the run page', x => x.screen === 'run', 15000)
  let publishTile = null
  for (let i = 0; i < 20 && !publishTile; i++) {
    s = await pane()
    publishTile = slots(s).find(x => /saved here/.test(x.hint || ''))
    if (!publishTile) await sleep(500)
  }
  console.log(`[A3 while running] ${says(s)}\n   tiles: ${tiles(s)}`)
  check('A3 while the run is under way its publish tile already says it will only be saved here, and why',
    /no bucket set: saved here/.test(publishTile?.hint || ''), tiles(s))
  check('A3 and the page says it in a line of its own, not only on the dimmed tile',
    /This episode will NOT be published \(no bucket set\)\. It will be saved on this computer\./.test(everything(s)), (everything(s).match(/This episode.{0,120}/) || [says(s)])[0])
  shot('A3-run-under-way')
  await k('Escape', 1200); await k('Escape', 1200); await k('Escape', 1500) // run page -> routine -> Routines -> launcher
  const run1 = await waitRuns(1)
  await sleep(3000)
  console.log(`[A3 run row] ${JSON.stringify(run1 && { status: RUN_STATUS[run1.Status], items: run1.ItemCount, feed: run1.TargetFeedUrl, file: run1.TargetLocalPath, errorClass: run1.ErrorClass, error: run1.ErrorMessage })}`)
  check('A3 the run finished: narrated and saved (Completed, 2 stories, a file on disk)',
    !!run1 && RUN_STATUS[run1.Status] === 'Completed' && run1.ItemCount === 2 && !!run1.TargetLocalPath && fs.existsSync(run1.TargetLocalPath), JSON.stringify(run1 && [RUN_STATUS[run1.Status], run1.ItemCount, run1.TargetLocalPath]))
  check('A3 its record says it was NOT published and names the cause',
    run1?.ErrorMessage === 'Saved on this computer. Not published: audio-engine has no storage bucket set.' && !run1?.TargetFeedUrl, run1?.ErrorMessage)
  const logA = appLog()
  check('A3 the app log says so as a warning when the run starts, not only at the end',
    /\[WRN\] This run's episode will be saved on this computer and NOT published: audio-engine has no storage bucket set/.test(logA), (logA.match(/.*NOT published.*/) || [''])[0].slice(0, 200))

  // A4. The launcher, where the person is when it finishes
  s = await pane()
  t = await termText()
  console.log(`[A4 launcher] ${says(s)}\n   terminal: ${t.slice(0, 260)}`)
  check('A4 the launcher carries a badge: the routine was saved, not published',
    /Morning brief: saved, not published/.test(everything(s) + t), s.footer?.badge || t.slice(0, 200))
  shot('A4-launcher-badge')

  // A5. Routines: the card, then the run page and its fix
  env.type(':routines'); await sleep(300); await k('Return', 2500)
  s = await until('Routines', x => x.screen === 'routines' || /Routines/.test(x.title || ''), 10000)
  console.log(`[A5 routines] ${says(s)}\n   tiles: ${tiles(s)}`)
  const card = slots(s).find(x => /MORNING BRIEF/i.test(x.title))
  check('A5 the routine\'s card says: not published, why, and Enter to fix',
    card?.alert === '⚠ not published: audio-engine has no storage bucket set · Enter to fix', card?.alert)
  check('A5 and the Routines header counts it', /1 needs attention/.test(everything(s)), says(s))
  shot('A5-routines-card')
  await k('1', 600); await k('Return', 2500)
  s = await until('the finished run page', x => x.screen === 'run' && /not published/i.test(x.title || ''), 10000)
  console.log(`[A5 run page] ${says(s)}\n   tiles: ${tiles(s)}`)
  check('A5 Enter opens the run: its title is "Saved, not published", not a tick', s.title === 'Saved, not published', s.title)
  check('A5 its line says how much was narrated and why it was not published',
    /^2 stories · took .+ · not published: audio-engine has no storage bucket set$/.test(s.tagline || ''), s.tagline)
  check('A5 it offers the fix as a tile, next to the saved file',
    slot(s, 'SET UP PUBLISHING')?.hint === 'the fix · Enter opens audio-engine’s podcast feed settings' && !!slot(s, 'SHOW FILE') && !!slot(s, 'PLAY EPISODE'), tiles(s))
  shot('A5-run-page')
  await jumpTo('SET UP PUBLISHING')
  before = opened().length
  await k('Return', 4000)
  s = await pane()
  check('A5 Enter on the fix opens audio-engine\'s settings page', opened().length === before + 1 && opened().at(-1) === `${EURL}/#/settings`, JSON.stringify(opened().slice(before)))
  check('A5 and the run page says what was opened and what to do there',
    /Opened audio-engine’s podcast feed settings\. Under Podcast feeds, set the storage bucket and its key, then choose the Default feed\. Then run again\./.test(everything(s)), everything(s).slice(0, 400))
  shot('A5-run-page-after-fix')
  await k('Escape', 1500)
  s = await until('Routines again', x => slots(x).some(y => /MORNING BRIEF/i.test(y.title)), 10000)
  const cardSeen = slots(s).find(x => /MORNING BRIEF/i.test(x.title))
  console.log(`[A5 routines, run seen] tiles: ${tiles(s)}`)
  check('A5 once the run has been seen the card keeps the warning, and Enter opens the routine again (the run is on e)',
    cardSeen?.alert === '⚠ not published: audio-engine has no storage bucket set · e to fix', cardSeen?.alert)
  await k('1', 600); await k('Return', 2500)
  s = await until('the routine page', x => x.screen === 'routine', 10000)
  check('A5 Enter on the card opened the routine page', s.screen === 'routine', says(s))
  check('A5 whose LAST RUN tile says not published, in words that fit the tile', /^⚠ not published · today \d\d:\d\d$/.test(slot(s, 'LAST RUN')?.hint || ''), slot(s, 'LAST RUN')?.hint)
  shot('A5-routine-last-run')

  // A6. The podcast made by hand: p on a reading list
  if (!argv.includes('--skip-podcast')) {
    await k('Escape', 1200); await k('Escape', 1500) // -> launcher
    await podcastByHand()
  }

  // back to the routine page for the states that follow
  const toRoutinePage = async () => {
    await k('Escape', 1000); await k('Escape', 1000); await k('Escape', 1200)
    env.type(':routines'); await sleep(300); await k('Return', 2500)
    await k('1', 600); await k('Return', 2000)
    let x = await pane()
    if (x.screen === 'run') { await k('Escape', 1200); await k('1', 600); await k('Return', 2000); x = await pane() }
    return x
  }
  // A key nudges the page into asking audio-engine again (it asks after a key once the answer is 5 s old).
  const podcastTileSays = async (what, re, ms = 60000) => {
    const t0 = Date.now()
    let x = {}
    while (Date.now() - t0 < ms) {
      x = await pane()
      if (re.test(slot(x, 'PODCAST')?.hint || '')) return x
      await sleep(6000)
      await k('Down', 300); await k('Up', 300)
      await sleep(2500)
    }
    console.log(`      (waited ${ms / 1000}s for the PODCAST tile to say: ${what}) it says: ${slot(x, 'PODCAST')?.hint}`)
    return x
  }
  s = await toRoutinePage()
  console.log(`[routine page] ${says(s)}`)

  // ═════ B. A bucket that strangers can list
  guard.status = 200
  await fetch(`http://127.0.0.1:${GPORT}/storage/v1/b?project=probe`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ name: BUCKET }) })
  console.log(`\n===== B. the bucket is set, and strangers can list it  [PUT FeedsBucket: HTTP ${(await api('PUT', '/v1/settings', { FeedsBucket: BUCKET })).status}; engine: ${await preflight()}]`)
  s = await podcastTileSays('the bucket cannot be used', /can't use its storage bucket/)
  check('B the routine page says audio-engine can\'t use its storage bucket',
    slot(s, 'PODCAST')?.hint === 'NOT published: audio-engine can\'t use its storage bucket', slot(s, 'PODCAST')?.hint)
  shot('B-bucket-listable')
  await jumpTo('PODCAST')
  before = opened().length
  await k('Return', 5000)
  s = await pane()
  console.log(`[B after Enter] ${everything(s).slice(0, 600)}`)
  check('B Enter opens the settings page and passes on audio-engine\'s own words about the bucket',
    opened().length === before + 1 && opened().at(-1) === `${EURL}/#/settings` && /The bucket 'wc-feeds' cannot be used: .+ Under Podcast feeds, Test publishing says what is wrong with the bucket\./.test(everything(s)), JSON.stringify(opened().slice(before)) + ' ' + (everything(s).match(/Opened audio-engine.{0,300}/) || [''])[0])
  shot('B-after-enter')

  // ═════ C. A good bucket, no feed yet
  guard.status = 403
  console.log('\n===== C. the bucket is private now; no feed exists yet  (audio-engine keeps a failed bucket test for 30 s)')
  s = await podcastTileSays('no podcast feed yet', /no podcast feed yet/, 90000)
  console.log(`   [engine: ${await preflight()}]`)
  check('C the routine page says audio-engine has no podcast feed yet',
    slot(s, 'PODCAST')?.hint === 'NOT published: audio-engine has no podcast feed yet', slot(s, 'PODCAST')?.hint)
  shot('C-no-feed')
  await jumpTo('PODCAST')
  before = opened().length
  await k('Return', 5000)
  s = await pane()
  check('C Enter opens audio-engine\'s Feeds page (where a feed is created) and says to create one',
    opened().length === before + 1 && opened().at(-1) === `${EURL}/#/feeds` && /Create a feed there, then choose it as Default feed in Settings\./.test(everything(s)), JSON.stringify(opened().slice(before)) + ' ' + (everything(s).match(/Opened audio-engine.{0,200}/) || [''])[0])

  // ═════ D. A feed exists, none chosen as the default
  const made = await api('POST', '/v1/feeds', { name: 'wire-copy', title: 'Wire Copy' })
  console.log(`\n===== D. a feed exists (POST /v1/feeds: HTTP ${made.status}), none is the default  [engine: ${await preflight()}]`)
  s = await podcastTileSays('no default feed is chosen', /no default feed is chosen/)
  check('D the routine page says no default feed is chosen in audio-engine',
    slot(s, 'PODCAST')?.hint === 'NOT published: no default feed is chosen in audio-engine', slot(s, 'PODCAST')?.hint)
  shot('D-no-default-feed')
  await jumpTo('PODCAST')
  before = opened().length
  await k('Return', 5000)
  s = await pane()
  check('D Enter opens the settings page and says to choose the Default feed',
    opened().length === before + 1 && opened().at(-1) === `${EURL}/#/settings` && /Under Podcast feeds, choose the Default feed\./.test(everything(s)), JSON.stringify(opened().slice(before)) + ' ' + (everything(s).match(/Opened audio-engine.{0,200}/) || [''])[0])

  // ═════ E. The default feed is chosen
  console.log(`\n===== E. the default feed is chosen  [PUT DefaultFeed: HTTP ${(await api('PUT', '/v1/settings', { DefaultFeed: 'wire-copy' })).status}; engine: ${await preflight()}]`)
  s = await podcastTileSays('published to Wire Copy', /published to Wire Copy/)
  check('E the routine page says episodes are published to the feed, by its name', slot(s, 'PODCAST')?.hint === 'Morning brief · published to Wire Copy', slot(s, 'PODCAST')?.hint)
  await jumpTo('PODCAST')
  s = await pane()
  check('E and Enter on that tile is "rename podcast" again', (s.hints || []).some(h => h.key === 'Enter' && h.label === 'rename podcast'), JSON.stringify(s.hints))
  shot('E-routine-published-to')
  before = opened().length
  await k('Escape', 1200); await k('Escape', 1500)
  await k('c', 2500)
  t = (await pollTermText(term, 'to Wire Copy', 30000)).txt || await termText()
  check('E Settings says "Podcast feed  to Wire Copy", with no warning', /Podcast feed\s+to Wire Copy/.test(t) && !/NOT PUBLISHED/.test(t), (t.match(/Podcast feed.{0,80}/) || [''])[0])
  shot('E-settings')
  await k('Escape', 1500)

  // the same routine, run again
  env.type(':routines'); await sleep(300); await k('Return', 2500)
  await k('1', 600); await k('r', 2500)
  const run2 = await waitRuns(2)
  await sleep(4000)
  console.log(`[E run row] ${JSON.stringify(run2 && { status: RUN_STATUS[run2.Status], items: run2.ItemCount, feed: run2.TargetFeedUrl, errorClass: run2.ErrorClass, error: run2.ErrorMessage })}`)
  check('E the same routine run again is PUBLISHED: its record carries the feed\'s address and no note',
    !!run2 && RUN_STATUS[run2.Status] === 'Completed' && /^http:\/\/127\.0\.0\.1:\d+\/wc-feeds\/feeds\/[0-9a-f]{32}\/feed\.xml$/.test(run2.TargetFeedUrl || '') && !run2.ErrorMessage, JSON.stringify(run2 && [RUN_STATUS[run2.Status], run2.TargetFeedUrl, run2.ErrorMessage]))
  s = await until('the finished run page', x => x.screen === 'run' && x.title === 'Published', 20000)
  console.log(`[E run page] ${says(s)}\n   tiles: ${tiles(s)}`)
  check('E the run page says Published and offers the feed\'s address to copy', s.title === 'Published' && !!slot(s, 'COPY FEED URL') && !slot(s, 'SET UP PUBLISHING'), tiles(s))
  shot('E-run-published')
  if (run2?.TargetFeedUrl) {
    const xml = await (await fetch(run2.TargetFeedUrl)).text()
    const items = [...xml.matchAll(/<item>[\s\S]*?<\/item>/g)].map(m => m[0])
    const enclosure = (items[0] || '').match(/<enclosure[^>]*length="(\d+)"/)
    const size = run2.TargetLocalPath && fs.existsSync(run2.TargetLocalPath) ? fs.statSync(run2.TargetLocalPath).size : -1
    console.log(`[E feed.xml] ${items.length} item(s); first title ${(items[0] || '').match(/<title>([^<]*)/)?.[1]}; enclosure length ${enclosure?.[1]}; file on disk ${size} bytes`)
    check('E the feed\'s own XML (read from storage, as a podcast app would) lists the episode, the size of the file on disk',
      items.length === 1 && /Morning brief/.test(items[0]) && Number(enclosure?.[1]) === size, `${items.length} item(s), length ${enclosure?.[1]} vs ${size}`)
  }
  await k('Escape', 1500)
  s = await until('Routines', x => slots(x).some(y => /MORNING BRIEF/i.test(y.title)), 10000)
  const cardOk = slots(s).find(x => /MORNING BRIEF/i.test(x.title))
  console.log(`[E routines] ${says(s)}\n   tiles: ${tiles(s)}`)
  check('E the routine\'s card has no warning any more, and nothing "needs attention"', !cardOk?.alert && !/needs attention/.test(everything(s)), cardOk?.alert || says(s))
  shot('E-routines-clean')
  await k('Escape', 1500)
  s = await pane()
  t = await termText()
  check('E the launcher has no badge', !/not published/.test(everything(s) + t), s.footer?.badge || '')
  shot('E-launcher-clean')

  console.log('\n===== what the browser opener was given, in order')
  for (const line of opened()) console.log('   ' + line)
  console.log('===== app log: publishing lines')
  for (const l of appLog().split('\n')) if (/NOT published|Not published|Routine run finished|whether it would publish/i.test(l)) console.log('   ' + l.slice(0, 260))
} catch (e) {
  console.log('PROBE ERROR', e.stack || e)
  console.log((shell.stderrText || '').slice(-2000))
  check('the probe ran to its end', false, String(e.message).split('\n')[0])
} finally {
  finishing = true
  console.log(`[publish] engine: ${stopEngine()}`)
  env.down()
  for (const p of procs) { try { p.kill() } catch {} }
  guardServer.close()
  console.log(`[publish] run directory left in place: ${base}`)
  process.exit(summary() ? 1 : 0)
}
