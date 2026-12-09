#!/usr/bin/env node
// workspace-ja1oc — "mail in" as a person does it, in the real desktop shell: type a mail
// account into Wire Copy, send mail to that address, and find it kept (and, later stages,
// narrated and readable) with nothing else running by hand.
//
//   --arrive  a wrong password is said on the Mail page and on the home footer; with the right
//             one the mail already in the box is left alone; a forwarded newsletter, a text
//             note and a stranger's mail are sent over SMTP and show up, the last two with no
//             key pressed; the kept text has no forwarding header, no footer, no web address;
//             the mailbox itself is untouched; the password is nowhere on disk or in the log
//   --audio   a newsletter that arrives becomes ONE job at the audio engine with no key pressed,
//             and its tile goes from waiting through "being narrated" to "in your podcast feed";
//             a two-line note is listed as too short and never sent; Shift+P shows the send like
//             any other; p sends a mail again and the engine answers with the same job; quitting
//             mid-narration and starting again still ends with one episode
//   --read    Enter on the SECOND mail shows that mail's own words in the reader; F5, Shift+R, o,
//             a, s and :add there say in one line why they do not apply, and nothing of the
//             mail lands in the bookmarks or a list; p there is the same job as p on its tile;
//             Esc returns to the Mail page with that mail lit; Enter on a mail that was left
//             alone says why; x asks, n keeps, y removes it from the page and from disk while
//             the mailbox keeps it
//   --feed    (its own run, not part of --all) the same with the REAL audio-engine, its stand-in
//             voice and a stand-in bucket: the feed's own RSS file, read as a podcast app reads
//             it, lists the newsletter once and its audio address answers with audio; p on the
//             mail again leaves ONE episode in the feed. Needs scripts/sandbox-audio-engine.sh,
//             'source ~/.local/bin/ae-env.sh' and fake-gcs-server on the PATH.
//
// Stand-ins, all on this machine: smtp4dev (real SMTP in, real IMAP out; installed into
// ~/.local/smtp4dev on first use) behind scripts/mail_fixture.py's TLS front on port 993 with
// a certificate only this run trusts (SSL_CERT_FILE), and scripts/fake_audio_engine.py.
// The messages are sent with real SMTP by scripts/mail_fixture.py.
//
//   source ~/.local/bin/x-env.sh && node shell/gates/probe-mail.mjs --arrive [--no-build]
// Environment: PROBE_DISPLAY, PROBE_CDP, ENGINE_PORT, SMTP_PORT, IMAP_PORT, PLAIN_PORT, STORAGE_PORT, GUARD_PORT, PROBE_DLL.
import fs from 'node:fs'
import http from 'node:http'
import net from 'node:net'
import os from 'node:os'
import path from 'node:path'
import { spawn, execFileSync } from 'node:child_process'
import { Env, Cdp, attach, findTarget, pollTermText, sleep, buildTui, check, summary, ROOT, OUT } from './lib.mjs'

const argv = process.argv.slice(2)
const STAGES = ['arrive', 'audio', 'read']
const want = s => argv.includes('--all') || argv.includes('--' + s)
const FEED = argv.includes('--feed') // the real engine instead of the stand-in: a run of its own
if ((!STAGES.some(want) && !FEED) || (FEED && STAGES.some(want))) {
  console.log(`usage: node shell/gates/probe-mail.mjs ${STAGES.map(s => '--' + s).join(' | ')} | --all  [--no-build]\n       node shell/gates/probe-mail.mjs --feed [--no-build]   (the real audio-engine; a run of its own)`)
  process.exit(2)
}
const AE_HOME = process.env.AUDIO_ENGINE_HOME
if (FEED) {
  if (!AE_HOME || !fs.existsSync(path.join(AE_HOME, 'src', 'AudioEngine.Server'))) {
    console.error('no audio-engine checkout: run scripts/sandbox-audio-engine.sh and source ~/.local/bin/ae-env.sh'); process.exit(2)
  }
  try { execFileSync('fake-gcs-server', ['-h'], { stdio: 'ignore' }) } catch (e) {
    if (e.code === 'ENOENT') { console.error('fake-gcs-server is not on the PATH (github.com/fsouza/fake-gcs-server, one binary)'); process.exit(2) }
  }
}
if (!argv.includes('--no-build') && !process.env.PROBE_DLL) buildTui('Release')

const EPORT = Number(process.env.ENGINE_PORT || 8098)
const SMTP = Number(process.env.SMTP_PORT || 2526)
const IMAP = Number(process.env.IMAP_PORT || 1144)
const TLS = 993 // the port Wire Copy treats as "encrypted from the first byte"; fixed on purpose
const PLAIN = Number(process.env.PLAIN_PORT || 1146) // the same mail server through a door with no encryption, which writes down what it is told
const ADDRESS = 'reader@mail.test'
const PASSWORD = 'correct-horse-9Q7'
const WRONG = 'not-the-password-4X2'
const FIXTURE = path.join(ROOT, 'scripts', 'mail_fixture.py')

const env = new Env({ display: process.env.PROBE_DISPLAY || ':97', cdpPort: Number(process.env.PROBE_CDP || 9317), screen: '1500x950x24' })
const xdg = env.extraEnv.XDG_DATA_HOME
const base = path.dirname(xdg)
const dataDir = path.join(xdg, 'WireCopy')
const mailDir = path.join(dataDir, 'mail')
const appCwd = path.join(base, 'app')
const binDir = path.join(base, 'bin')
const noEngine = path.join(base, 'no-audio-engine-here')
const certDir = path.join(base, 'certs')
for (const d of [dataDir, appCwd, binDir, noEngine]) fs.mkdirSync(d, { recursive: true })
console.log(`[mail] run directory ${base}`)

const started = []
const portOpen = port => new Promise(resolve => {
  const s = net.connect({ host: '127.0.0.1', port }, () => { s.destroy(); resolve(true) })
  s.on('error', () => resolve(false))
  s.setTimeout(800, () => { s.destroy(); resolve(false) })
})
const untilPort = async (port, what) => {
  for (let i = 0; i < 80; i++) { if (await portOpen(port)) return; await sleep(250) }
  throw new Error(`${what} did not start on port ${port}`)
}

// ── the mail server: real SMTP in, real IMAP out
const smtp4dev = path.join(os.homedir(), '.local', 'smtp4dev', 'smtp4dev')
if (!fs.existsSync(smtp4dev)) {
  console.log('[mail] installing smtp4dev into ~/.local/smtp4dev (first use)')
  execFileSync(path.join(ROOT, 'dotnet'), ['tool', 'install', 'Rnwood.Smtp4dev', '--version', '3.15.0', '--tool-path', path.dirname(smtp4dev)], { stdio: 'inherit' })
}
if (await portOpen(TLS)) { console.log(`PROBE ERROR: port ${TLS} is already in use (a stand-in left over from another run? end it by PID)`); process.exit(1) }
const dotnetRoot = path.join(ROOT, '.dotnet', `${process.platform === 'darwin' ? 'osx' : 'linux'}-${process.arch}`)
const mailServer = spawn(smtp4dev, [
  '--urls=http://127.0.0.1:0', `--smtpport=${SMTP}`, `--imapport=${IMAP}`, '--pop3port=', '--db=', '--nousersettings',
  '--authenticationrequired', `--user=${ADDRESS}=${PASSWORD}`, '--smtpallowanycredentials'
], { stdio: 'ignore', env: { ...process.env, DOTNET_ROOT: dotnetRoot, DOTNET_ROLL_FORWARD: 'Major', XDG_CONFIG_HOME: path.join(base, 'smtp4dev') } })
started.push(mailServer)
execFileSync('python3', [FIXTURE, 'certs', '--dir', certDir])
const front = spawn('python3', [FIXTURE, 'tls-front', '--listen', String(TLS), '--to', String(IMAP), '--cert', path.join(certDir, 'cert.pem'), '--key', path.join(certDir, 'key.pem')], { stdio: 'ignore' })
started.push(front)
const plainLog = path.join(base, 'said-in-the-clear.log')
const plainFront = spawn('python3', [FIXTURE, 'tls-front', '--plain', '--listen', String(PLAIN), '--to', String(IMAP), '--log', plainLog], { stdio: 'ignore' })
started.push(plainFront)
const plainSeen = () => { try { return fs.readFileSync(plainLog, 'utf8') } catch { return '' } }
await untilPort(SMTP, 'the mail server (SMTP)')
await untilPort(IMAP, 'the mail server (IMAP)')
await untilPort(TLS, 'the TLS front')
await untilPort(PLAIN, 'the door with no encryption')

const sendMail = (kind, title) => execFileSync('python3', [FIXTURE, 'send', '--port', String(SMTP), '--user', ADDRESS, '--password', 'x', '--to', ADDRESS, '--kind', kind, ...(title ? ['--title', title] : [])]).toString().trim()
// What the mailbox itself looks like, asked over the same encrypted door the app uses.
const mailboxFlags = () => JSON.parse(execFileSync('python3', ['-c', `
import imaplib, ssl, json, re
i = imaplib.IMAP4_SSL('localhost', ${TLS}, ssl_context=ssl.create_default_context(cafile=${JSON.stringify(path.join(certDir, 'bundle.pem'))}))
i.login(${JSON.stringify(ADDRESS)}, ${JSON.stringify(PASSWORD)})
n = int(i.select('INBOX', readonly=True)[1][0])
rows = i.uid('fetch', '1:*', '(UID FLAGS)')[1] if n else []
i.logout()
print(json.dumps({'count': n, 'flags': [re.search(rb'FLAGS \\(([^)]*)\\)', r).group(1).decode() for r in rows if r]}))
`]).toString())

// ── the audio engine. Normally a stand-in: a job takes twelve seconds, the same job sent twice is one job
// (as with the real engine), and the log holds what each chapter's text starts with.
const ELOG = path.join(base, 'engine.log')
const engineLog = () => { try { return fs.readFileSync(ELOG, 'utf8') } catch { return '' } }
const EURL = `http://127.0.0.1:${EPORT}`
let engineEnv = { AUDIO_ENGINE_HOME: noEngine }
let stopRealEngine = () => {}
const api = async (method, p, body) => {
  const r = await fetch(EURL + p, { method, headers: body ? { 'content-type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined, signal: AbortSignal.timeout(20000) })
  const t = await r.text()
  try { return { status: r.status, json: JSON.parse(t) } } catch { return { status: r.status, text: t.slice(0, 300) } }
}
const GPORT = Number(process.env.STORAGE_PORT || 4455)
const LPORT = Number(process.env.GUARD_PORT || 4456)
const BUCKET = 'wc-mail-feeds'
if (!FEED) {
  const engine = spawn('python3', [path.join(ROOT, 'scripts', 'fake_audio_engine.py'), '--port', String(EPORT), '--log', ELOG, '--chunk-seconds', '12', '--idempotent', '--log-text'], { stdio: 'ignore' })
  started.push(engine)
  await untilPort(EPORT, 'the audio engine stand-in')
} else {
  // --feed: the REAL audio-engine (read and run from its checkout, never changed), narrating with its own
  // stand-in voice, publishing to a stand-in for Google Cloud Storage that this probe then reads like a podcast app.
  const engineData = path.join(base, 'engine-data')
  const engineVoices = path.join(base, 'engine-voices')
  for (const d of [engineData, engineVoices]) fs.mkdirSync(d, { recursive: true })
  engineEnv = {
    AUDIO_ENGINE_HOME: AE_HOME,
    AudioEngine__DataDir: engineData,
    AudioEngine__VoicesDir: engineVoices,
    Chatterbox__UvPath: 'python3', Chatterbox__UvArgs: ' ', FAKE_CB_SLOW_MS: '300',
    Chatterbox__WorkerRelativePath: path.join(AE_HOME, 'tests', 'AudioEngine.Tests', 'Fixtures', 'fake_chatterbox_worker.py'),
    STORAGE_EMULATOR_HOST: `http://127.0.0.1:${GPORT}`,
    AudioEngine__Feeds__PublicBaseUrl: `http://127.0.0.1:${GPORT}`,
    AudioEngine__Feeds__ListGuardBaseUrl: `http://127.0.0.1:${LPORT}`
  }
  const storage = spawn('fake-gcs-server', ['-scheme', 'http', '-host', '127.0.0.1', '-port', String(GPORT), '-public-host', `127.0.0.1:${GPORT}`, '-backend', 'memory'], { stdio: 'ignore' })
  started.push(storage)
  // "Can strangers list this bucket?" 403 = no, which is what the engine wants to hear before it publishes.
  const guard = http.createServer((req, res) => { res.statusCode = 403; res.setHeader('content-type', 'application/json'); res.end('{}') })
  await new Promise(resolve => guard.listen(LPORT, '127.0.0.1', resolve))
  const engineUp = async () => { try { return (await api('GET', '/healthz')).status === 200 } catch { return false } }
  stopRealEngine = () => { try { return execFileSync(path.join(AE_HOME, 'run'), ['stop', String(EPORT)], { env: process.env }).toString().trim() } catch (e) { return `stop failed: ${String(e.stderr || e.message).split('\n')[0]}` } }
  if (await engineUp()) console.log(`[mail] something already answers on ${EURL}: ${stopRealEngine()}`)
  console.log('[mail] starting the real audio-engine (its first start builds it; a few minutes)')
  spawn(path.join(AE_HOME, 'dotnet'), ['run', '--project', 'src/AudioEngine.Server', '-c', 'Release'],
    { cwd: AE_HOME, stdio: 'ignore', detached: true, env: { ...process.env, ...engineEnv, ASPNETCORE_URLS: EURL, AUTH_DISABLED: '1' } }).unref()
  let up = false
  for (let i = 0; i < 480 && !(up = await engineUp()); i++) await sleep(1000)
  if (!up) { console.error('[mail] the real audio-engine did not come up'); for (const p of started) { try { p.kill('SIGKILL') } catch {} } process.exit(1) }
  await untilPort(GPORT, 'the storage stand-in')
  const commit = (() => { try { return execFileSync('git', ['-C', AE_HOME, 'log', '-1', '--format=%h %ad', '--date=short']).toString().trim() } catch { return '?' } })()
  console.log(`[mail] real audio-engine ${commit} on ${EURL}; storage stand-in on ${GPORT}; list guard on ${LPORT}`)
}

// The app starts from the run directory, so its logs never mix with <repo>/logs.
const wrapper = path.join(base, 'dotnet-here.sh')
fs.writeFileSync(wrapper, '#!/bin/sh\ncd "$WC_PROBE_CWD" || exit 1\nexec "$WC_PROBE_REAL_DOTNET" "$@"\n', { mode: 0o755 })
fs.writeFileSync(path.join(binDir, 'xdg-open'), `#!/bin/sh\necho "$@" >> "${path.join(base, 'opened.log')}"\n`, { mode: 0o755 })
Object.assign(env.extraEnv, {
  WIRECOPY_SHELL_DOTNET: wrapper, WC_PROBE_CWD: appCwd, WC_PROBE_REAL_DOTNET: path.join(ROOT, 'dotnet'),
  ...(process.env.PROBE_DLL ? { WIRECOPY_SHELL_TUI_DLL: process.env.PROBE_DLL } : {}),
  AUDIO_ENGINE_URL: EURL,
  ...engineEnv,
  SSL_CERT_FILE: path.join(certDir, 'bundle.pem'), // this run, and only this run, trusts the stand-in's certificate
  WIRECOPY_MAIL_EVERY_SECONDS: '6', // a person waits five minutes; the probe waits six seconds
  PATH: `${binDir}:${process.env.PATH}`
})
fs.writeFileSync(path.join(dataDir, 'bookmarks.json'), JSON.stringify({ version: 1, bookmarks: [{ name: 'Example', url: 'http://127.0.0.1:9/' }] }, null, 2))

const appLog = () => {
  const dir = path.join(appCwd, 'logs')
  if (!fs.existsSync(dir)) return ''
  return fs.readdirSync(dir).filter(f => /^wirecopy-\d+\.log$/.test(f)).sort().map(f => fs.readFileSync(path.join(dir, f), 'utf8')).join('')
}
const kept = () => { try { return JSON.parse(fs.readFileSync(path.join(mailDir, 'index.json'), 'utf8')) } catch { return { Items: [] } } }
const textOf = id => { try { return fs.readFileSync(path.join(mailDir, `${id}.txt`), 'utf8') } catch { return null } }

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

// This run's pictures only: an earlier run numbered its own differently.
for (const f of fs.existsSync(OUT) ? fs.readdirSync(OUT) : []) if (/^mail-\d+-.*\.png$/.test(f)) fs.rmSync(path.join(OUT, f), { force: true })
let wid = null
let shots = 0
const shot = name => { try { env.shotWindow(`mail-${String(++shots).padStart(2, '0')}-${name}`, wid) } catch (e) { console.log('      shot failed:', String(e.message).split('\n')[0]) } }
await env.up()
let finishing = false
let quitting = false // true while the probe itself quits the app, as a person does with q
const launch = () => {
  const p = env.launchShell()
  p.on('exit', code => {
    if (finishing || quitting) return
    console.log(`PROBE ERROR: the shell exited (code ${code}) before the probe was over`)
    console.log((p.stderrText || '').slice(-1500))
    for (const s of started) { try { s.kill('SIGKILL') } catch {} }
    process.exit(1)
  })
  return p
}
let shell = launch()

try {
  let term = await attach(env.cdpPort, 'term.html', 'terminal')
  const termText = async () => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
  const page = async () => {
    try {
      const t = await findTarget(env.cdpPort, x => (x.url || '').includes('launcher.html'), 4000, 'launcher.html')
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = JSON.parse(await c.eval('JSON.stringify(window.__launcherState())')); c.close(); return (v && v.state) || {}
    } catch (e) { return { err: e.message } }
  }
  // Where things sit in the page pane, measured off the live page: is anything pushed below the window?
  const geom = async () => {
    try {
      const t = await findTarget(env.cdpPort, x => (x.url || '').includes('launcher.html'), 4000, 'launcher.html')
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = JSON.parse(await c.eval(`(() => {
        const r = id => { const e = document.getElementById(id); return e ? e.getBoundingClientRect() : { top: 0, bottom: 0, height: 0 } }
        const cards = [...document.querySelectorAll('#grid .card')].map(e => e.getBoundingClientRect()).filter(b => b.height > 0)
        const stage = document.getElementById('stage')
        // What each card needs for its own lines, measured on a copy that nothing stretches or squeezes.
        const needs = [...document.querySelectorAll('#grid .card')].map(e => {
          const c = e.cloneNode(true); c.style.cssText = 'height:auto;max-height:none;min-height:0;position:absolute;visibility:hidden;width:' + e.offsetWidth + 'px'
          e.parentNode.appendChild(c); const h = c.offsetHeight; c.remove(); return h })
        return JSON.stringify({ window: innerHeight, gridTop: Math.round(r('grid').top), barHeight: Math.round(r('urlbar-wrap').height), cardNeeds: needs,
          pagingTop: Math.round(r('paging-top').height), pagingBottom: Math.round(r('paging-bottom').height), footerTop: Math.round(r('footer').top),
          cards: cards.length, cardHeight: cards.length ? Math.round(cards[0].height) : 0, lastCardBottom: cards.length ? Math.round(Math.max(...cards.map(b => b.bottom))) : 0,
          footerRowBottom: Math.round(r('footer-row').bottom), scrolls: stage ? stage.scrollHeight - stage.clientHeight : -1 })
      })()`)); c.close(); return v
    } catch (e) { return { err: e.message } }
  }
  const k = async (key, wait = 500) => { env.key(key); await sleep(wait) }
  const slots = s => (s.slots || []).filter(x => x.title)
  const tiles = s => slots(s).map(x => [x.title, x.hint, x.detail, x.alert].filter(Boolean).join(' — ')).join(' | ')
  const hints = s => (s.hints || []).map(h => `${h.key} ${h.label}`).join(' · ')
  const badge = s => (s.footer && s.footer.badge) || null
  const says = s => JSON.stringify({ screen: s.screen, title: s.title, tagline: s.tagline, badge: badge(s), count: s.countLabel, note: s.setupHint, err: s.err })
  const show = async label => { const s = await page(); console.log(`      ${label}: ${says(s)}\n      tiles: ${tiles(s)}\n      footer: ${hints(s)}`); return s }
  const untilPage = async (what, pred, ms = 30000) => {
    const t0 = Date.now()
    let s = {}
    while (Date.now() - t0 < ms) { s = await page(); if (pred(s)) return s; await sleep(400) }
    console.log(`      (waited ${ms / 1000}s for: ${what}) page: ${says(s)} tiles: ${tiles(s)} footer: ${hints(s)}`)
    return s
  }
  const openMail = async () => { await k('g', 250); await k('m', 1200); return untilPage('the Mail page', s => s.screen === 'mail', 10000) }
  // The account form, typed as a person types it. A null answer means "press Enter on what is there";
  // CLEAR + text empties the box with Backspace first.
  const CLEAR = '\u0000clear:'
  const fillForm = async ({ address, password, server, folder, onlyFrom, shots = false }) => {
    await k('s', 800)
    const field = async (label, value, name) => {
      const up = await pollTermText(term, label, 10000)
      if (!up.ok) console.log(`      (the form never asked for "${label}") terminal: ${(await termText()).slice(0, 300)}`)
      if (value && value.startsWith(CLEAR)) { env.x('key', '--delay', '20', '--repeat', '60', 'BackSpace'); await sleep(300); value = value.slice(CLEAR.length) }
      if (value) { env.type(value); await sleep(300) }
      if (name) shot(name)
      const before = await termText()
      await k('Return', 700)
      return before
    }
    await field('Mail address', address)
    const typed = await field('Password', password, password ? 'form-password-typed' : null)
    await field('Mail server', server, shots && 'form-server')
    await field('Folder', folder)
    await field('Only from', onlyFrom, shots && 'form-what-to-take')
    return typed
  }

  check('launcher painted', (await pollTermText(term, 'Go to URL', 90000)).ok)
  wid = env.activate()
  await sleep(2500)

  if (want('arrive')) {
    console.log('\n===== ARRIVE 1. One message is in the mailbox before Wire Copy knows the account')
    sendMail('note')
    await sleep(800)
    console.log(`      mailbox before: ${JSON.stringify(mailboxFlags())}`)

    console.log('\n===== ARRIVE 2. g m with no account')
    const home0 = await page()
    check('before anything is set up, the home footer already offers g m mail', (home0.hints || []).some(h => h.key === 'g m' && h.label === 'mail'), hints(home0))
    let s = await openMail()
    await show('page')
    shot('no-account')
    check('g m opens the Mail page, which says what it is for and the first key to press',
      s.screen === 'mail' && /^Forward newsletters to a mail address and hear them in your podcast app · press s to start$/.test(s.tagline || ''), says(s))
    check('below it, the three steps of the whole flow: a mailbox (press s), forward a newsletter, listen in the podcast app (Shift+P then Copy feed URL)',
      /^1 · PRESS S: THE MAILBOX YOU FORWARD TO — its address and password · /.test(tiles(s).split(' | ')[0] || '')
        && /^2 · FORWARD A NEWSLETTER TO IT — Wire Copy looks every \d+ (seconds|minutes) while it is open, and at once when you press c$/.test(tiles(s).split(' | ')[1] || '')
        && /^3 · LISTEN IN YOUR PODCAST APP — each mail becomes an episode by itself · the first time, Shift\+P then Copy feed URL to subscribe$/.test(tiles(s).split(' | ')[2] || ''),
      tiles(s))
    const g0 = await geom()
    console.log(`      geometry: ${JSON.stringify(g0)}`)
    check('the three steps fit the window: nothing scrolls, the key row is inside it, and each card has room for its lines',
      !g0.err && g0.scrolls === 0 && g0.footerRowBottom <= g0.window && g0.cardNeeds.length === 3 && g0.cardNeeds.every(n => n <= g0.cardHeight + 1), JSON.stringify(g0))

    console.log('\n===== ARRIVE 3. The account, with the WRONG password')
    const typed = await fillForm({ address: ADDRESS, password: WRONG, server: 'localhost', folder: null, onlyFrom: 'joe@example.test', shots: true })
    check('the password field shows nothing of what is typed', !typed.includes(WRONG) && typed.includes('Password'), typed.slice(0, 160))
    s = await untilPage('the sign-in to be refused', x => x.screen === 'mail' && /refused the sign-in/.test(x.tagline || ''), 20000)
    await show('page')
    shot('wrong-password')
    check('while sign-in fails, the page says what to press', /^WHAT TO DO — press s to correct the account, then c to try again — the line above says what went wrong$/.test(tiles(s)), tiles(s))
    check('the Mail page says the sign-in was refused, naming the account',
      /refused the sign-in for reader@mail\.test/.test(s.tagline || '') && badge(s) === 'Mail is not being read' && !s.setupHint, says(s))
    await k('Escape', 1500)
    s = await untilPage('the home screen', x => x.screen !== 'mail' && (x.hints || []).some(h => h.key === 'g m'), 10000)
    await show('home')
    console.log(`      home geometry: ${JSON.stringify(await geom())}`)
    shot('home-not-read')
    check('the home footer says mail is not being read, beside g m',
      (s.hints || []).some(h => h.key === 'g m' && /not being read/.test(h.label)), hints(s))

    console.log('\n===== ARRIVE 3b. A refused sign-in is not sent again by the clock')
    await openMail()
    const refusals = () => appLog().split('\n').filter(l => /Mail could not be read \(AuthenticationException\)/.test(l)).length
    const before = refusals()
    await sleep(15000) // two of the probe's six-second marks
    check('fifteen seconds (two marks of the clock) later the wrong password has been tried once, not three times', before === 1 && refusals() === 1, `${before} then ${refusals()} refusals in the app log`)
    await k('c', 300)
    s = await untilPage('a second refusal after c', () => refusals() === 2, 15000)
    check('c tries again at once (and is refused again)', refusals() === 2 && /refused the sign-in/.test(s.tagline || ''), `${refusals()} refusals · ${s.tagline}`)

    console.log('\n===== ARRIVE 3c. Other things that stop mail being read: each is one plain line, and no password leaves without encryption')
    const problem = async (label, form, re, name) => {
      await fillForm(form)
      const p = await untilPage(label, x => x.screen === 'mail' && re.test(x.tagline || ''), 45000)
      console.log(`      ${label}: ${p.tagline}`)
      if (name) shot(name)
      check(label, re.test(p.tagline || '') && badge(p) === 'Mail is not being read', says(p))
    }
    await problem('a certificate that is not the server\'s own (it is for "localhost", the account says 127.0.0.1): refused before any sign-in',
      { address: null, password: null, server: CLEAR + '127.0.0.1', folder: null, onlyFrom: null },
      /^The encrypted connection to 127\.0\.0\.1 could not be trusted, so the password was not sent\.$/, 'not-trusted')
    await problem('a port that offers no encryption (the mail server\'s plain one): no sign-in is attempted',
      { address: null, password: null, server: CLEAR + `localhost:${PLAIN}`, folder: null, onlyFrom: null },
      new RegExp(`^localhost offers no encrypted connection on port ${PLAIN}, so the password was not sent\\. The usual port is 993\\.$`))
    await problem('nothing listening on the port',
      { address: null, password: null, server: CLEAR + 'localhost:9', folder: null, onlyFrom: null },
      /^Could not reach localhost on port 9\. Wire Copy will try again\.$/)
    await problem('a server name that does not exist',
      { address: null, password: null, server: CLEAR + 'no-such-mail-server.invalid', folder: null, onlyFrom: null },
      /^There is no mail server called no-such-mail-server\.invalid\. Check its name\.$/)
    await problem('a folder the mailbox does not have: the page lists the ones it has',
      { address: null, password: PASSWORD, server: CLEAR + 'localhost', folder: CLEAR + 'Newsletters', onlyFrom: null },
      /^There is no folder called "Newsletters" in this mailbox\. It has: .*INBOX/, 'no-such-folder')
    const clear = plainSeen()
    console.log(`      everything Wire Copy said through the door with no encryption: ${JSON.stringify(clear)}`)
    check('through the door with no encryption Wire Copy connected, and sent no sign-in and no password',
      /# connection/.test(clear) && !/LOGIN|AUTHENTICATE/i.test(clear) && !clear.includes(WRONG) && !clear.includes(PASSWORD), JSON.stringify(clear).slice(0, 200))

    console.log('\n===== ARRIVE 4. The right password: what was already there is left alone')
    await fillForm({ address: null, password: null, server: null, folder: CLEAR + 'INBOX', onlyFrom: null })
    s = await untilPage('the mailbox to be read', x => x.screen === 'mail' && /^Reading reader@mail\.test · INBOX/.test(x.tagline || ''), 20000)
    await show('page')
    shot('reading-nothing-yet')
    check('the page says which mailbox is read and that the message already there was left alone',
      /Reading reader@mail\.test · INBOX · looked/.test(s.tagline || '') && !badge(s) && /LEFT ALONE — 1 message was already in INBOX when you set this up; only mail that arrives after that is taken/.test(tiles(s)) && kept().Items.length === 0,
      `${says(s)} tiles: ${tiles(s)}`)
    check('it says where to send the first newsletter and how soon it will show (this run looks every 6 seconds)',
      /^WAITING FOR YOUR FIRST MAIL — forward a newsletter to reader@mail\.test — it shows here within 6 seconds \(c looks now\), then goes to your podcast feed by itself/.test(tiles(s)), tiles(s))

    console.log('\n===== ARRIVE 5. A newsletter is forwarded to the address; c looks now')
    sendMail('forwarded')
    await sleep(500)
    await k('c', 300)
    s = await untilPage('the newsletter on the page', x => slots(x).some(t => /Lighthouses/.test(t.title)), 20000)
    await show('page')
    shot('newsletter-kept')
    const first = slots(s).find(t => /Lighthouses/.test(t.title)) || {}
    check('it is listed under the ORIGINAL subject (no "Fwd:") and the ORIGINAL sender (not the forwarder)',
      first.title === 'The Long Read: Why Lighthouses Still Matter' && /^Harbour Letters · /.test(first.hint || '') && / words$/.test(first.hint || ''),
      `${first.title} — ${first.hint}`)
    const item = kept().Items.find(i => /Lighthouses/.test(i.Title)) || {}
    const text = textOf(item.Id) || ''
    const paragraphs = text.split('\n\n')
    console.log(`      kept text: ${paragraphs.length} paragraphs, ${item.Words} words\n      first: ${paragraphs[0]}\n      second: ${paragraphs[1]}\n      last: ${paragraphs[paragraphs.length - 1]}`)
    check('the kept text starts with the headline and the first sentence, and ends with the last paragraph of the piece',
      paragraphs[0] === 'The Long Read: Why Lighthouses Still Matter' && /^The lamp at Skerry Point was lit/.test(paragraphs[1] || '') && /^The board's papers are public/.test(paragraphs[paragraphs.length - 1] || ''),
      `${paragraphs[0]} / ${(paragraphs[1] || '').slice(0, 40)} / ${paragraphs[paragraphs.length - 1]}`)
    const unwanted = ['Forwarded message', 'joe@example.test', 'Unsubscribe', 'preferences', 'View this email', 'http', 'A town votes to keep', 'All rights reserved', 'You are receiving'].filter(w => text.includes(w))
    check('nothing of the forwarding header, the hidden preview line, the footer or any web address is in it', text.length > 500 && unwanted.length === 0, unwanted.join(', ') || 'clean')

    console.log('\n===== ARRIVE 6. Two more arrive; nothing is pressed')
    sendMail('deep') // HTML nested thirty thousand deep, from a sender on the list: it must not end the app
    sendMail('note')
    sendMail('stranger')
    s = await untilPage('both to show by themselves', x => slots(x).some(t => /harbour meeting/.test(t.title)) && slots(x).some(t => /selected/.test(t.title)), 30000)
    await show('page')
    console.log(`      page geometry: ${JSON.stringify(await geom())}`)
    shot('two-more-unprompted')
    const note = slots(s).find(t => /harbour meeting/.test(t.title)) || {}
    const stranger = slots(s).find(t => /selected/.test(t.title)) || {}
    check('the text-only note showed up with no key pressed', note.title === 'Notes from the harbour meeting' && /^Joe Reader · /.test(note.hint || ''), `${note.title} — ${note.hint}`)
    const noteText = textOf((kept().Items.find(i => /harbour meeting/.test(i.Title)) || {}).Id) || ''
    console.log(`      note, first paragraph: ${noteText.split('\n\n')[0]}`)
    check('its hard-wrapped lines were joined into whole paragraphs', noteText.split('\n\n').length === 4 && /nobody else had to, and these are the things worth remembering from it\.$/.test(noteText.split('\n\n')[0]), `${noteText.split('\n\n').length} paragraphs`)
    const deep = (kept().Items.find(i => /Nested/.test(i.Title)) || {})
    check('the message nested thirty thousand tags deep did not end the app: it is listed as one Wire Copy could not read, and the two after it were taken',
      deep.Audio === 'NotTaken' && deep.AudioDetail === 'Wire Copy could not read it' && textOf(deep.Id) === null, `${deep.Title} [${deep.Audio}] ${deep.AudioDetail}`)
    check('the stranger\'s mail is listed as left alone, and none of its text was kept',
      /^Deals Daily · left alone: its sender is not on your list · /.test(stranger.hint || '') && stranger.disabled === true && textOf((kept().Items.find(i => /selected/.test(i.Title)) || {}).Id) === null,
      `${stranger.title} — ${stranger.hint}`)

    console.log('\n===== ARRIVE 7. Back home; another arrives while the home screen sits idle')
    await k('Escape', 1500)
    s = await untilPage('the home screen', x => x.screen !== 'mail' && (x.hints || []).some(h => h.key === 'g m'), 10000)
    console.log(`      home footer: ${hints(s)}`)
    check('home footer: g m mail (nothing new: the page was just looked at)', (s.hints || []).some(h => h.key === 'g m' && h.label === 'mail'), hints(s))
    // The direct newsletter's sender is not on the "only from" list yet: add it, as a person would.
    await openMail()
    await fillForm({ address: null, password: null, server: null, folder: null, onlyFrom: ', notes@tidenotes.example' })
    await untilPage('the Mail page again', x => x.screen === 'mail' && /^Reading /.test(x.tagline || ''), 15000)
    await k('Escape', 1500)
    await untilPage('the home screen', x => x.screen !== 'mail', 10000)
    sendMail('direct')
    s = await untilPage('the home footer to say there is new mail', x => (x.hints || []).some(h => h.key === 'g m' && /1 new mail/.test(h.label)), 30000)
    console.log(`      home footer: ${hints(s)}`)
    shot('home-new-mail')
    check('with no key pressed the home footer says "1 new mail"', (s.hints || []).some(h => h.key === 'g m' && h.label === '1 new mail'), hints(s))
    s = await openMail()
    s = await untilPage('the second newsletter', x => slots(x).some(t => t.title === 'The Sandbar Moved'), 10000)
    await show('page')
    shot('newest-first')
    const direct = slots(s).find(t => t.title === 'The Sandbar Moved') || {}
    check('the newsletter sent straight from its publisher is listed newest first, under the publisher\'s name',
      (slots(s)[0] || {}).title === 'The Sandbar Moved' && /^Tide Notes · /.test(direct.hint || ''), `${slots(s).map(t => t.title).join(' | ')} — ${direct.hint}`)
    check('the page keeps the same account after the edit (password field left empty kept the saved one)', /^Reading reader@mail\.test · INBOX/.test(s.tagline || '') && !badge(s), says(s))
    let g = await geom()
    console.log(`      page geometry: ${JSON.stringify(g)} paging: ${JSON.stringify(s.paging)}`)
    check('the list fits the window: no row and no footer key is pushed below it, and nothing scrolls',
      g.cards >= 2 && g.lastCardBottom <= g.footerTop && g.footerRowBottom <= g.window && g.scrolls <= 1, JSON.stringify(g))
    // Five mails, fewer rows than that: walk down to the last one, which is on the next page.
    for (let i = 0; i < 4; i++) await k('Down', 350)
    s = await untilPage('the oldest mail, lit', x => slots(x).some(t => /Lighthouses/.test(t.title)), 8000)
    await show('page after four Downs')
    shot('oldest-mail-lit')
    const lit = (s.slots || [])[s.selectedIndex] || {}
    g = await geom()
    check('four Downs from the top reach the fifth (oldest) mail: it is shown and it is the lit one',
      /Lighthouses/.test(lit.title || '') && g.footerRowBottom <= g.window && g.scrolls <= 1, `lit: ${lit.title} · ${JSON.stringify(s.paging)} · ${JSON.stringify(g)}`)
    await k('Escape', 1200)

    console.log('\n===== ARRIVE 8. What is on disk, and what the mailbox looks like afterwards')
    const settingsFile = path.join(dataDir, 'settings.json')
    const settings = fs.existsSync(settingsFile) ? fs.readFileSync(settingsFile, 'utf8') : ''
    const saved = (JSON.parse(settings || '{}').Settings || {}).MailPassword || {}
    console.log(`      settings.json MailPassword: Encrypted=${saved.Encrypted} value starts ${(saved.Value || '').slice(0, 12)}… (${(saved.Value || '').length} chars)`)
    check('the saved password is encrypted, and neither password is readable in the settings file',
      saved.Encrypted === true && !settings.includes(PASSWORD) && !settings.includes(WRONG) && (saved.Value || '').length > 40, `Encrypted=${saved.Encrypted}`)
    const everything = fs.readdirSync(mailDir).map(f => fs.readFileSync(path.join(mailDir, f), 'utf8')).join('\n') + appLog()
    check('the password is in neither the kept mail nor the app log', !everything.includes(PASSWORD) && !everything.includes(WRONG), `${everything.length} characters searched`)
    const log = appLog()
    check('the app log has no sentence of any message', !/Skerry Point|sandbar that pilots|dredging contract|claim|bottom of the pit/.test(log), `${log.length} characters of log`)
    console.log('      log lines about mail:\n' + log.split('\n').filter(l => /Mail/.test(l)).map(l => '        ' + l.replace(/^\S+ \S+ \S+ /, '').slice(0, 170)).join('\n'))
    const box = mailboxFlags()
    console.log(`      mailbox after: ${JSON.stringify(box)}`)
    check('the mailbox is untouched: all six messages still there, none marked read or deleted',
      box.count === 6 && box.flags.every(f => !/Seen|Deleted/.test(f)), JSON.stringify(box))
    check('five are listed on disk and the one that was there before the account is not among them',
      kept().Items.length === 5 && kept().Items.filter(i => /harbour meeting/.test(i.Title)).length === 1, kept().Items.map(i => `${i.Title} [${i.Audio}]`).join(' | '))
  }

  if (want('audio')) {
    const itemBy = re => kept().Items.find(i => re.test(i.Title)) || {}
    const tileBy = async re => slots(await page()).find(x => re.test(x.title)) || {}
    // Watches one tile's line of facts change, pressing nothing; returns the tile once the line matches.
    const said = []
    const watch = async (re, done, ms) => {
      const t0 = Date.now()
      while (Date.now() - t0 < ms) {
        const t = await tileBy(re)
        if (t.hint && said[said.length - 1] !== t.hint) said.push(t.hint)
        if (t.hint && done.test(t.hint)) return t
        await sleep(400)
      }
      return null
    }
    const A = 'Low Water at the Harbour Mouth'
    const B = "The Keeper's Last Winter"

    console.log('\n===== AUDIO 1. A newsletter and a two-line note arrive; nothing is pressed')
    let s = await openMail()
    if (/press s to start/.test(s.tagline || '')) {
      // "Only from" is left empty: mail from anyone who writes to the address is taken.
      await fillForm({ address: ADDRESS, password: PASSWORD, server: 'localhost', folder: null, onlyFrom: null })
      s = await untilPage('the mailbox to be read', x => x.screen === 'mail' && /^Reading reader@mail\.test · INBOX/.test(x.tagline || ''), 25000)
    }
    check('the mailbox is being read', /^Reading reader@mail\.test · INBOX/.test(s.tagline || ''), says(s))
    for (let i = 0; i < 150 && kept().Items.some(x => ['Waiting', 'Narrating'].includes(x.Audio)); i++) await sleep(1000)
    check('nothing from before is still on its way to audio', !kept().Items.some(x => ['Waiting', 'Narrating'].includes(x.Audio)), kept().Items.map(x => `${x.Title} [${x.Audio}]`).join(' | '))
    const mark = engineLog().length
    const since = () => engineLog().slice(mark).split('\n').filter(Boolean)
    sendMail('direct', A)
    sendMail('short')
    let a = await watch(/Low Water/, /in your podcast feed/, 120000)
    console.log('      its tile said, in turn:\n' + said.map(x => '        ' + x).join('\n'))
    await show('page')
    shot('audio-in-feed')
    check('with no key pressed the newsletter\'s tile went through "being narrated" to "in your podcast feed"',
      !!a && said.some(x => /being narrated, \d+%/.test(x)) && /^Tide Notes · in your podcast feed · \S+ · \d+ words$/.test(a.hint), said.join(' | '))
    console.log('      the engine was sent:\n' + since().filter(l => /^(JOB|CHAPTER|TEXT) /.test(l)).map(l => '        ' + l.slice(0, 210)).join('\n'))
    const jobs = () => since().filter(l => /^JOB new /.test(l))
    check('the engine got ONE job, named for the newsletter and who sent it, with one chapter titled as the newsletter',
      jobs().length === 1 && jobs()[0].endsWith(`${A} · Tide Notes`) && since().filter(l => /^CHAPTER /.test(l)).length === 1 && since().some(l => l.startsWith(`CHAPTER ${A} | `)), jobs().join(' | '))
    const text = since().find(l => l.startsWith('TEXT ')) || ''
    check('what is read aloud is the mail itself: its title, "By Tide Notes", then its first sentence (the headline is said once)',
      text.startsWith(`TEXT ${A} | ${A}. By Tide Notes. This week the tide tables did something`), text.slice(0, 170))
    const lunch = await tileBy(/Lunch/)
    check('the two-line note is kept, listed as too short to read aloud, and no job was made for it',
      /^Joe Reader · too short to read aloud · /.test(lunch.hint || '') && itemBy(/Lunch/).Audio === 'TooShort' && !since().some(l => /Lunch/.test(l)), lunch.hint)

    console.log('\n===== AUDIO 2. Shift+P from the Mail page: the audio page lists it like any other send')
    await k('P', 1500)
    s = await untilPage('the audio page with the newsletter\'s episode on it', x => x.screen === 'audio' && slots(x).some(t => /Low Water/.test(t.hint || '')), 10000)
    await show('audio page')
    shot('audio-page')
    const play = slots(s).find(t => /PLAY EPISODE/.test(t.title)) || {}
    check('the audio page shows the mail\'s episode as published, with the episode to play and the feed address to copy',
      s.screen === 'audio' && s.title === 'Published' && play.hint === `${A} · Tide Notes` && slots(s).some(t => /COPY FEED URL/.test(t.title)), `${s.title}: ${tiles(s)}`)
    await k('Escape', 1200)
    s = await untilPage('the Mail page again', x => x.screen === 'mail', 8000)
    check('Esc on the audio page returns to the Mail page', s.screen === 'mail', says(s))

    console.log('\n===== AUDIO 3. p sends a mail again: the too-short one says why, the newsletter is the same job and not a second episode')
    let lit = (s.slots || [])[s.selectedIndex] || {}
    await k('p', 900)
    s = await page()
    console.log(`      lit: ${lit.title} · the page says: ${s.setupHint}`)
    check('p on the two-line note (the newest, lit): the page says it is too short, with the numbers',
      /Lunch/.test(lit.title || '') && /^Too short to read aloud: \d+ words, and the least is 100$/.test(s.setupHint || ''), `${lit.title} — ${s.setupHint}`)
    await k('Down', 600)
    s = await page()
    lit = (s.slots || [])[s.selectedIndex] || {}
    await k('p', 900)
    s = await untilPage('the page to say it was sent', x => /Sent to audio/.test(x.setupHint || ''), 8000)
    console.log(`      lit: ${lit.title} · the page says: ${s.setupHint}`)
    shot('audio-sent-again')
    check('one Down lights the newsletter, and p says it was sent to audio', /Low Water/.test(lit.title || '') && /^♫ Sent to audio · Shift\+P shows it$/.test(s.setupHint || ''), `${lit.title} — ${s.setupHint}`)
    for (let i = 0; i < 60 && !since().some(l => /^JOB same /.test(l)); i++) await sleep(500)
    a = await watch(/Low Water/, /in your podcast feed/, 60000)
    console.log('      the engine: ' + since().filter(l => /^JOB /.test(l)).join(' ; '))
    check('the engine was asked again and answered with the SAME job: still one job for it, and the tile is back at "in your podcast feed"',
      jobs().length === 1 && since().filter(l => /^JOB same /.test(l)).length === 1 && !!a, since().filter(l => /^JOB /.test(l)).join(' ; '))

    console.log('\n===== AUDIO 4. A newsletter is being narrated when Wire Copy is quit; Wire Copy is started again and nothing is pressed')
    sendMail('forwarded', B)
    said.length = 0
    const b = await watch(/Keeper/, /being narrated/, 90000)
    const atQuit = itemBy(/Keeper/).Audio
    console.log(`      its tile: ${b && b.hint} · on disk: ${atQuit}`)
    shot('audio-narrating-before-quit')
    await k('Escape', 1200)
    quitting = true
    term.close()
    env.activate(); env.type('q')
    let gone = false
    for (let i = 0; i < 40; i++) { await sleep(500); if (shell.exitCode !== null) { gone = true; break } }
    check('q quit Wire Copy while that narration was under way', !!b && gone && ['Narrating', 'Waiting'].includes(atQuit), `tile: ${b && b.hint} · on disk: ${atQuit} · exited: ${gone}`)
    const before = since().filter(l => /^JOB /.test(l)).length
    shell = launch()
    quitting = false
    term = await attach(env.cdpPort, 'term.html', 'terminal')
    check('Wire Copy started again', (await pollTermText(term, 'Go to URL', 90000)).ok)
    wid = env.activate()
    for (let i = 0; i < 240 && itemBy(/Keeper/).Audio !== 'InFeed'; i++) await sleep(500)
    console.log(`      on disk, with no key pressed since the start: ${itemBy(/Keeper/).Audio} · the engine after the restart: ${since().filter(l => /^JOB /.test(l)).slice(before).join(' ; ')}`)
    s = await openMail()
    const after = await tileBy(/Keeper/)
    await show('page')
    shot('audio-after-restart')
    check('with no key pressed after the restart it reached the feed, and the Mail page says so',
      itemBy(/Keeper/).Audio === 'InFeed' && /^Harbour Letters · in your podcast feed · /.test(after.hint || ''), `${after.title} — ${after.hint}`)
    const madeB = since().filter(l => /^JOB new .*Keeper/.test(l)).length
    const sameB = since().filter(l => /^JOB (same|again) .*Keeper/.test(l)).length
    check('ONE episode, not two: the engine made one job for it, and the restart was answered with that same job',
      madeB === 1 && sameB >= 1 && jobs().length === 2, since().filter(l => /^JOB /.test(l)).join(' ; '))
    await k('Escape', 1200)
  }

  if (want('read')) {
    const itemBy = re => kept().Items.find(i => re.test(i.Title)) || {}
    const C = 'The Bar That Walked East' // from Tide Notes; its words begin "This week the tide tables…"
    const D = 'What a Town Looks At' // forwarded from Harbour Letters; its words begin "The lamp at Skerry Point…"
    const C1 = 'This week the tide tables did something'
    const D1 = 'The lamp at Skerry Point was lit'
    const lit = s => (s.slots || [])[s.selectedIndex] || {}
    const names = s => slots(s).map((x, i) => `${i === s.selectedIndex ? '>' : ' '}${x.title}`).join(' | ')
    // The line the reader says something on, cut out of the terminal's text.
    const line = (t, re) => { const m = t.match(re); return m ? t.slice(m.index, m.index + 150) : '(not on screen)' }
    const untilTerm = async (re, ms = 10000) => { const t0 = Date.now(); let t = ''; while (Date.now() - t0 < ms) { t = await termText(); if (re.test(t)) return t; await sleep(300) } return t }
    // Every file under Wire Copy's data folder that holds the mail's address or a sentence of its words.
    const holds = (id, sentence) => {
      const out = []
      const walk = d => { for (const f of fs.readdirSync(d, { withFileTypes: true })) { const q = path.join(d, f.name); if (f.isDirectory()) walk(q); else { const b = fs.readFileSync(q); if (b.includes(`mail:${id}`) || b.includes(sentence)) out.push(path.relative(dataDir, q)) } } }
      walk(dataDir)
      return out.sort()
    }

    console.log('\n===== READ 1. Three mails arrive: one Wire Copy cannot read, then two newsletters')
    let s = await openMail()
    if (/press s to start/.test(s.tagline || '')) {
      await fillForm({ address: ADDRESS, password: PASSWORD, server: 'localhost', folder: null, onlyFrom: null })
      s = await untilPage('the mailbox to be read', x => x.screen === 'mail' && /^Reading reader@mail\.test · INBOX/.test(x.tagline || ''), 25000)
    }
    check('the mailbox is being read', /^Reading reader@mail\.test · INBOX/.test(s.tagline || ''), says(s))
    const mark = engineLog().length
    const since = () => engineLog().slice(mark).split('\n').filter(Boolean)
    sendMail('deep'); await sleep(1500)
    sendMail('direct', C); await sleep(1500)
    sendMail('forwarded', D)
    s = await untilPage('all three to be listed', x => [/What a Town/, /Bar That Walked/, /Nested/].every(re => slots(x).some(t => re.test(t.title))), 60000)
    for (let i = 0; i < 180 && !(itemBy(/Bar That Walked/).Audio === 'InFeed' && itemBy(/What a Town/).Audio === 'InFeed'); i++) await sleep(500)
    s = await show('page')
    shot('read-list')
    const idC = itemBy(/Bar That Walked/).Id
    const idD = itemBy(/What a Town/).Id
    console.log(`      on disk: ${C} = ${idC} [${itemBy(/Bar That Walked/).Audio}], ${D} = ${idD} [${itemBy(/What a Town/).Audio}]`)
    check('newest first: the forwarded newsletter is lit at the top, the other newsletter is second, the unreadable one third',
      /What a Town/.test(lit(s).title || '') && s.selectedIndex === 0 && /Bar That Walked/.test((slots(s)[1] || {}).title || '') && /Nested/.test((slots(s)[2] || {}).title || ''), names(s))
    check('the page\'s key row offers Enter to read, p to send to audio and x to remove', /Enter read/.test(hints(s)) && /p send to audio/.test(hints(s)) && /x remove/.test(hints(s)), hints(s))
    await k('question', 1200)
    let help = await untilPage('the Mail page\'s keys', x => x.screen === 'help', 6000)
    console.log(`      ? on the Mail page: ${help.title} · ${tiles(help)}`)
    shot('read-help-mail-page')
    check('? on the Mail page lists its keys in words: Enter reads, p sends to audio, Shift+P has the feed address, x removes (it stays in the mailbox), c looks now',
      help.screen === 'help' && /ENTER — Read the lit mail/.test(tiles(help)) && /P — Send it to audio \(no second episode\)/.test(tiles(help)) && /SHIFT\+P — Audio page, with the feed's address/.test(tiles(help)) && /X — Remove it; your mailbox keeps it/.test(tiles(help)) && /C — Look now \(also every 6 seconds\)/.test(tiles(help)), tiles(help))
    await k('Escape', 1200)
    s = await untilPage('the Mail page again', x => x.screen === 'mail', 6000)

    console.log('\n===== READ 2. Down once, then Enter: the SECOND mail opens in the reader')
    await k('Down', 600)
    s = await page()
    console.log(`      lit before Enter: ${names(s)}`)
    const litBefore = lit(s).title || ''
    await k('Return', 800)
    let t = await untilTerm(/This week the tide tables did something|The lamp at Skerry Point/, 12000)
    console.log(`      the reader shows:\n        ${t.slice(0, 620)}`)
    shot('read-second-in-reader')
    check('the mail that was lit was the second one', /Bar That Walked/.test(litBefore), litBefore)
    check('the reader shows that mail: its title, who wrote it, and its own first paragraph, not the first mail\'s',
      t.includes(C) && t.includes('Tide Notes') && t.includes(C1) && !t.includes(D1), t.slice(0, 300))
    // The title stands in the bar at the top and as the headline; the newsletter's own headline line is not a third.
    const afterByline = (t.match(/Tide Notes · [A-Z][a-z]{2} \d{2}, \d{4}\s+(.{0,40})/) || [])[1] || ''
    check('under the title bar: what the mail is, then the headline, who and when, and straight into the first paragraph (the headline is not repeated)',
      /mail kept by Wire Copy · Esc returns to your mail/.test(t) && t.split(C).length === 3 && afterByline.startsWith(C1), `title shown ${t.split(C).length - 1} times; after the byline: "${afterByline}"`)

    await k('question', 1200)
    t = await untilTerm(/send this mail to audio/, 5000)
    console.log(`      ? in the reader: ${line(t, /Mail /).slice(0, 150)}`)
    shot('read-help-in-reader')
    check('? in the reader on a mail lists the keys that work on a mail (p, Shift+P, Esc back to the Mail page) and not save or reload',
      /send this mail to audio/.test(t) && /back to the Mail page/.test(t) && /A kept mail has no web address/.test(t) && !/save to reading list|refresh/i.test(t), line(t, /send this mail/))
    await k('Escape', 1000)
    console.log('\n===== READ 3. What needs a web address says, in one line, why it does not apply; the page stays')
    const refusals = [
      ['F5', 'F5 (load again)', /This is a kept mail — there is no page to load again; it is shown from what Wire Copy kept/],
      ['R', 'Shift+R (load afresh)', /This is a kept mail — there is no page to load again; it is shown from what Wire Copy kept/],
      ['o', 'o (open in the browser)', /This is a kept mail — it has no web page to show beside it/],
      ['a', 'a (bookmark)', /This is a kept mail — it stays on the Mail page \(g m\) and is not saved as a bookmark or in a list/],
      ['s', 's (save to a list)', /This is a kept mail — it stays on the Mail page \(g m\) and is not saved as a bookmark or in a list/]
    ]
    for (const [key, what, re] of refusals) {
      await k(key, 900)
      t = await untilTerm(re, 5000)
      console.log(`      ${what}: ${line(t, /This is a kept mail/)}`)
      check(`${what}: one line says why, and the mail is still on screen`, re.test(t) && t.includes(C1), line(t, /This is a kept mail/))
      await sleep(6500) // the line goes after six seconds; the next key's line is then its own
    }
    await k('colon', 500); env.type('add'); await sleep(300); await k('Return', 900)
    t = await untilTerm(/This is a kept mail — it has no web address, so that does not apply here/, 5000)
    console.log(`      :add — ${line(t, /This is a kept mail/)}`)
    check(':add on the command line: one line says it does not apply, and the mail is still on screen',
      /This is a kept mail — it has no web address, so that does not apply here/.test(t) && t.includes(C1), line(t, /This is a kept mail/))
    shot('read-refused')
    // "Audio ready" holds the bottom line until the audio page is opened; a one-line refusal shares it with the keys.
    const keyRow = line(t, /\d+% · ~\d+ min left/)
    check('the reader\'s key row offers what works on a mail (p audio, Esc back to mail) and not save or the link list',
      /p:audio/.test(keyRow) && /Esc:mail/.test(keyRow) && !/s:save|v:links/.test(keyRow), keyRow)
    let where = holds(idC, C1)
    console.log(`      files under Wire Copy's data folder that hold this mail's address or words: ${where.join(', ')}`)
    check('the mail is in the Mail folder and in the record of what was sent to audio, and nowhere else: no bookmark, no list, no page cache',
      where.length > 0 && where.every(f => /^mail\//.test(f) || /audio/i.test(f)), where.join(', '))

    console.log('\n===== READ 4. p in the reader: the same job as p on its tile, not a second episode')
    const newC = () => since().filter(l => /^JOB new .*Bar That Walked/.test(l)).length
    const sameC = () => since().filter(l => /^JOB (same|again) .*Bar That Walked/.test(l)).length
    const before = { made: newC(), same: sameC() }
    env.key('p')
    // The stand-in engine answers a job it already has at once, so "sent" may give way to "ready" within a moment: both are written down.
    const saidAfterP = []
    for (let i = 0; i < 60; i++) {
      t = await termText()
      const m = t.match(/♫ (Sent to audio[^?]*|Audio ready: The Bar That Walked East[^?]*)/)
      if (m && saidAfterP[saidAfterP.length - 1] !== m[0].trim()) saidAfterP.push(m[0].trim())
      if (saidAfterP.some(x => /Audio ready/.test(x))) break
      await sleep(100)
    }
    console.log(`      the reader's bottom line said, in turn: ${saidAfterP.join('  →  ') || '(nothing about audio)'}`)
    for (let i = 0; i < 40 && sameC() === before.same; i++) await sleep(500)
    console.log('      the engine: ' + since().filter(l => /^JOB .*Bar That Walked/.test(l)).join(' ; '))
    shot('read-p-in-reader')
    check('p in the reader says the mail was sent to audio or, once the engine has answered, that its audio is ready; the mail is still on screen',
      saidAfterP.length > 0 && t.includes(C1), saidAfterP.join('  →  '))
    check('the engine was asked again and answered with the SAME job: one job made for this mail, before and after',
      before.made === 1 && newC() === 1 && sameC() === before.same + 1, `made ${before.made} → ${newC()}, same ${before.same} → ${sameC()}`)
    for (let i = 0; i < 80 && itemBy(/Bar That Walked/).Audio !== 'InFeed'; i++) await sleep(500)

    console.log('\n===== READ 5. Esc: back on the Mail page, with the second mail lit')
    await k('Escape', 1200)
    s = await untilPage('the Mail page again', x => x.screen === 'mail', 8000)
    await show('page')
    shot('read-back-on-mail-page')
    check('Esc returns to the Mail page and the mail that was being read is the one lit (the second)',
      s.screen === 'mail' && s.selectedIndex === 1 && /Bar That Walked/.test(lit(s).title || ''), names(s))

    console.log('\n===== READ 6. Enter on the mail Wire Copy could not read: it says why, and stays on the Mail page')
    await k('Down', 600)
    s = await page()
    const leftAlone = lit(s)
    await k('Return', 900)
    s = await page()
    console.log(`      lit: ${leftAlone.title} — ${leftAlone.hint} · the page says: ${s.setupHint}`)
    check('Enter on a mail that was left alone says none of its words were kept, and the Mail page stays up',
      /Nested/.test(leftAlone.title || '') && s.screen === 'mail' && /^This mail was left alone: none of its words were kept, so there is nothing to read$/.test(s.setupHint || ''), `${leftAlone.title} — ${s.setupHint}`)
    await k('Up', 600)

    console.log('\n===== READ 7. x on the second mail: it asks; n keeps it; x then y removes it from the page and from disk')
    const boxBefore = mailboxFlags()
    s = await page()
    console.log(`      lit: ${names(s)}`)
    await k('x', 900)
    s = await page()
    const asked = (s.promptLine && s.promptLine.prefix) || ''
    console.log(`      the page asks: ${asked}`)
    shot('read-remove-asked')
    check('x asks before removing, naming the mail and saying it stays in the mailbox',
      /^Remove “The Bar That Walked East” from Wire Copy\? It stays in your mailbox\.\s+\[y\] yes · \[n\] no/.test(asked), asked)
    await k('n', 900)
    s = await page()
    console.log(`      after n: ${names(s)} · the page says: ${s.setupHint} · its words on disk: ${textOf(idC) ? 'still there' : 'GONE'}`)
    check('n keeps it: still listed, still lit, its words still on disk',
      /Bar That Walked/.test(lit(s).title || '') && s.setupHint === 'Not removed' && !!textOf(idC) && !!itemBy(/Bar That Walked/).Id, `${names(s)} — ${s.setupHint}`)
    await k('x', 900)
    await k('y', 1200)
    s = await untilPage('the mail to leave the page', x => x.screen === 'mail' && !slots(x).some(t2 => /Bar That Walked/.test(t2.title)), 8000)
    await show('page')
    shot('read-removed')
    check('x then y: the mail is gone from the page, and the page says the mailbox still has it',
      !slots(s).some(t2 => /Bar That Walked/.test(t2.title)) && slots(s).some(t2 => /What a Town/.test(t2.title)) && /^Removed from Wire Copy\. It is still in your mailbox/.test(s.setupHint || ''), `${names(s)} — ${s.setupHint}`)
    check('its words are gone from disk and it is off the list on disk; the other newsletter\'s words are untouched',
      textOf(idC) === null && !kept().Items.some(i => i.Id === idC) && (textOf(idD) || '').includes(D1), `${idC}.txt: ${textOf(idC) === null ? 'gone' : 'STILL THERE'} · listed: ${kept().Items.some(i => i.Id === idC)} · ${idD}.txt: ${(textOf(idD) || '').length} chars`)
    // Another kept newsletter from the same stand-in sender can carry the same paragraphs: its own text file is its own.
    const others = new Set(kept().Items.map(i => `mail/${i.Id}.txt`))
    where = holds(idC, C1).filter(f => !others.has(f))
    const named = holds(idC, idC)
    console.log(`      files that still hold the removed mail's id, address or words (other kept mail's own text aside): ${[...new Set([...where, ...named])].join(', ') || '(none)'}`)
    check('nothing under Wire Copy\'s data folder still holds the removed mail: not its id, not its address, not its words (other kept mail\'s own text aside)',
      where.length === 0 && named.length === 0, [...new Set([...where, ...named])].join(', ') || '(none)')
    await sleep(14000) // two more looks at the mailbox, six seconds apart
    s = await show('two looks later')
    const boxAfter = mailboxFlags()
    console.log(`      mailbox before: ${JSON.stringify(boxBefore)}\n      mailbox after:  ${JSON.stringify(boxAfter)}`)
    check('the mailbox still has every message, none marked read or deleted, and the removed mail is not taken again',
      boxAfter.count === boxBefore.count && boxAfter.flags.every(f => !/Seen|Deleted/.test(f)) && !slots(s).some(t2 => /Bar That Walked/.test(t2.title)) && !kept().Items.some(i => /Bar That Walked/.test(i.Title)), names(s))
    await k('Escape', 1200)

    const logged = appLog()
    check('the app\'s log has none of either mail\'s words', !logged.includes(C1) && !logged.includes(D1), `${logged.length} chars of log`)
  }
  if (FEED) {
    const T = 'The Long Read: Why Lighthouses Still Matter'
    const tileBy = async re => slots(await page()).find(x => re.test(x.title)) || {}
    const said = []
    const watch = async (re, done, ms) => {
      const t0 = Date.now()
      while (Date.now() - t0 < ms) {
        const t = await tileBy(re)
        if (t.hint && said[said.length - 1] !== t.hint) said.push(t.hint)
        if (t.hint && done.test(t.hint)) return t
        await sleep(400)
      }
      return null
    }
    const preflight = async () => {
      const r = await api('GET', '/v1/preflight?feed=%40default')
      const stop = (r.json?.checks || []).find(c => c.area === 'publishing' && (c.status === 'warn' || c.status === 'fail'))
      return `willPublish=${r.json?.willPublish} ${stop ? `${stop.id}: ${stop.message}` : '(no publishing check failed)'}`
    }
    // The feed as a podcast app sees it: its address from the engine, then plain HTTP to the bucket.
    const readFeed = async () => {
      const feeds = await api('GET', '/v1/feeds')
      const feed = (Array.isArray(feeds.json) ? feeds.json : feeds.json?.items || feeds.json?.feeds || []).find(f => f.name === 'wire-copy') || {}
      if (!feed.subscribeUrl) return { address: null, items: [], raw: JSON.stringify(feeds.json || feeds.text).slice(0, 200) }
      const xml = await (await fetch(feed.subscribeUrl)).text()
      const items = [...xml.matchAll(/<item>[\s\S]*?<\/item>/g)].map(m => ({
        title: (m[0].match(/<title>(?:<!\[CDATA\[)?([\s\S]*?)(?:\]\]>)?<\/title>/) || [])[1] || '',
        url: ((m[0].match(/<enclosure[^>]*url="([^"]+)"/) || [])[1] || '').replace(/&amp;/g, '&'),
        length: Number((m[0].match(/<enclosure[^>]*length="(\d+)"/) || [])[1] || -1),
        type: (m[0].match(/<enclosure[^>]*type="([^"]+)"/) || [])[1] || ''
      }))
      return { address: feed.subscribeUrl, items }
    }

    console.log('\n===== FEED 1. A bucket, a feed and the default feed are set in audio-engine (its own settings, as its page would set them)')
    await fetch(`http://127.0.0.1:${GPORT}/storage/v1/b?project=probe`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ name: BUCKET }) })
    const set1 = (await api('PUT', '/v1/settings', { FeedsBucket: BUCKET })).status
    const made = (await api('POST', '/v1/feeds', { name: 'wire-copy', title: 'Wire Copy' })).status
    const set2 = (await api('PUT', '/v1/settings', { DefaultFeed: 'wire-copy' })).status
    const ready = await preflight()
    console.log(`      bucket HTTP ${set1}, feed HTTP ${made}, default feed HTTP ${set2}; the engine says: ${ready}`)
    check('audio-engine says an episode sent to the default feed will be published', /willPublish=true/.test(ready), ready)

    console.log('\n===== FEED 2. The account is typed in, a newsletter is forwarded to it, and nothing is pressed')
    let s = await openMail()
    await fillForm({ address: ADDRESS, password: PASSWORD, server: 'localhost', folder: null, onlyFrom: null })
    s = await untilPage('the mailbox to be read', x => x.screen === 'mail' && /^Reading reader@mail\.test · INBOX/.test(x.tagline || ''), 25000)
    check('the mailbox is being read', /^Reading reader@mail\.test · INBOX/.test(s.tagline || ''), says(s))
    sendMail('forwarded')
    let t = await watch(/Lighthouses/, /in your podcast feed|not published|no episode/, 240000)
    console.log('      its tile said, in turn:\n' + said.map(x => '        ' + x).join('\n'))
    s = await show('page')
    shot('feed-in-feed')
    check('with no key pressed the forwarded newsletter\'s tile ends at "in your podcast feed"', !!t && /^Harbour Letters · in your podcast feed · /.test(t.hint), `${t && t.hint} ${t && t.alert ? '— ' + t.alert : ''}`)

    console.log('\n===== FEED 3. The feed, read the way a podcast app reads it')
    let feed = await readFeed()
    console.log(`      ${feed.address}\n      ${feed.items.length} item(s): ${feed.items.map(i => `${i.title} [${i.type}, ${i.length} bytes] ${i.url}`).join(' | ') || feed.raw || ''}`)
    check('the feed\'s RSS file lists ONE episode, named for the newsletter and its original sender', feed.items.length === 1 && feed.items[0].title.includes(`${T} · Harbour Letters`), feed.items.map(i => i.title).join(' | '))
    let audio = { status: 0, bytes: 0, type: '', head: '' }
    if (feed.items[0]?.url) {
      const r = await fetch(feed.items[0].url)
      const buf = Buffer.from(await r.arrayBuffer())
      audio = { status: r.status, bytes: buf.length, type: r.headers.get('content-type') || '', head: buf.subarray(4, 12).toString('latin1') }
    }
    console.log(`      its audio address answered HTTP ${audio.status}, ${audio.bytes} bytes, ${audio.type}, file starts "${audio.head}"`)
    check('the episode\'s audio address answers 200 with an audio file of the size the feed states',
      audio.status === 200 && audio.bytes > 1000 && audio.bytes === feed.items[0]?.length && /^ftyp/.test(audio.head), JSON.stringify(audio))

    console.log('\n===== FEED 4. p on the mail sends it again: the real engine answers with the same job, and the feed still has one episode')
    let lit = (s.slots || [])[s.selectedIndex] || {}
    await k('p', 900)
    s = await untilPage('the page to say it was sent', x => /Sent to audio/.test(x.setupHint || ''), 8000)
    console.log(`      lit: ${lit.title} · the page says: ${s.setupHint}`)
    await sleep(3000)
    said.length = 0
    t = await watch(/Lighthouses/, /in your podcast feed|not published|no episode/, 180000)
    await sleep(4000)
    feed = await readFeed()
    console.log(`      its tile: ${said.join(' | ')}\n      the feed now: ${feed.items.length} item(s): ${feed.items.map(i => i.title).join(' | ')}`)
    shot('feed-sent-again')
    check('after p the tile is back at "in your podcast feed" and the feed lists the newsletter ONCE',
      /Lighthouses/.test(lit.title || '') && !!t && /in your podcast feed/.test(t.hint) && feed.items.length === 1, `${t && t.hint} · ${feed.items.length} item(s)`)
    await k('Escape', 1200)
  }
} catch (e) {
  console.log('PROBE ERROR:', e && e.stack ? e.stack : e)
  check('the probe ran to the end', false, String(e && e.message))
} finally {
  finishing = true
  env.down()
  if (FEED) console.log(`[mail] the real audio-engine: ${stopRealEngine()}`)
  for (const p of started) { try { p.kill('SIGKILL') } catch {} }
}
process.exit(summary() ? 1 : 0)
