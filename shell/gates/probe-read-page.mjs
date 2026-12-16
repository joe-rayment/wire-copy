// Pages read aloud, driven the way a person does it: the real headed shell (never
// headless) on Xvfb, a fresh profile, a REAL operating-system drag from another app, and a
// stand-in for the speech program that writes down each passage it is asked to say
// (fixtures/read-page/say-recorder.sh), so what was said can be compared, in order, with
// the page's body (fixtures/layout-body/expect.json, the body probe-layout-body.mjs checks).
// Every screen is shot to gates/out/readpage-NN-*.png for a person to look at.
//
//   --drop     (default) a link dragged from another app onto the window: the hint says
//              "Drop to read aloud"; the page opens in the reader; the headline and then
//              the body are said, in order, headings included, nothing from the navigation,
//              sidebar, adverts or comments; the live page stays hidden
//   --fragment an address with a #fragment: reading starts at the section it names
//   --webloc   a saved address (.webloc, binary and XML) dragged onto the window as a file,
//              and handed to the running app by a second launch (as the Dock icon does)
//   --gate     the page first shows a "checking your browser" challenge: the gate box and
//              the cued live-page key show, and reading starts by itself once it clears
//   --all      every stage
//
// Run from shell/: source ~/.local/bin/x-env.sh && node gates/probe-read-page.mjs [stage] [--no-build]
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import os from 'node:os'
import path from 'node:path'
import { Env, attach, sleep, buildTui, check, summary, SHELL_DIR, DEPS_DIR } from './lib.mjs'

const argv = process.argv.slice(2)
const want = s => argv.includes('--all') || argv.includes('--' + s)
const stages = ['drop', 'fragment', 'webloc', 'gate'].filter(want)
if (stages.length === 0) stages.push('drop')
if (!argv.includes('--no-build')) buildTui('Release')

const DISPLAY = process.env.PROBE_DISPLAY || ':95'
const CDP_PORT = Number(process.env.PROBE_CDP || 9351)
const PAGES = path.join(SHELL_DIR, 'gates', 'fixtures', 'layout-body')
const FIX = path.join(SHELL_DIR, 'gates', 'fixtures', 'read-page')
const EXPECT = JSON.parse(fs.readFileSync(path.join(PAGES, 'expect.json'), 'utf8'))
const base = fs.mkdtempSync(path.join(os.tmpdir(), 'wc-readpage-'))
const ELECTRON = path.join(DEPS_DIR, 'node_modules', '.bin', 'electron')

// The pages, served from this computer. /gated answers with a challenge until a few
// seconds after it was first asked for (the challenge page reloads itself, as Cloudflare's
// does once it is satisfied), then with the docs page.
let gatedSince = 0
const server = http.createServer((req, res) => {
  const name = decodeURIComponent(new URL(req.url, 'http://x').pathname.slice(1))
  let file = path.join(PAGES, name)
  if (name === 'gated') {
    gatedSince ||= Date.now()
    file = Date.now() - gatedSince < 6000 ? path.join(FIX, 'challenge.html') : path.join(PAGES, 'docs.html')
  }
  if (!file.startsWith(PAGES) && !file.startsWith(FIX)) { res.writeHead(404); return res.end() }
  fs.readFile(file, (err, body) => {
    if (err) { res.writeHead(404); return res.end() }
    res.writeHead(200, { 'content-type': file.endsWith('.css') ? 'text/css' : 'text/html; charset=utf-8' })
    res.end(body)
  })
})
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
const SITE = `http://127.0.0.1:${server.address().port}`

const env = new Env({ display: DISPLAY, cdpPort: CDP_PORT, screen: '1600x1000x24' })
let shotNo = 0
const shot = name => {
  const file = `readpage-${String(++shotNo).padStart(2, '0')}-${name}`
  let wid = ''
  try { wid = env.x('search', '--name', '^Wire Copy$').trim().split('\n')[0] } catch {}
  if (wid) env.shotWindow(file, wid)
  else env.shot(file)
}
const termText = async term => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
const shellState = async term => term.eval('window.__wc.state()').catch(() => null)

// What the page's body sounds like: the headline, then each block as SpokenText says it.
const spokenBody = (name, { title = true } = {}) => {
  const want = EXPECT[name]
  const blocks = want.body.map(b => b.replace(/^>> /, '').replace(/^H\d /, '').replace(/^• /, '').replace(/ · /g, ', '))
  return title ? [want.title, ...blocks] : blocks
}
const said = record => (fs.existsSync(record) ? fs.readFileSync(record, 'utf8').split('\n').map(l => l.trim()).filter(Boolean) : [])
// Waits until `count` passages were said; `screens` (when given) collects what the
// reader showed meanwhile, as the marker moved through the page.
async function waitForSaid (record, count, timeoutMs = 60000, term = null, screens = []) {
  const t0 = Date.now()
  while (Date.now() - t0 < timeoutMs && said(record).length < count) {
    if (term) screens.push(await termText(term))
    await sleep(500)
  }
  return said(record)
}
const compare = (got, wanted) => {
  for (let i = 0; i < Math.max(got.length, wanted.length); i++) {
    if (got[i] !== wanted[i]) return `passage ${i}: said ${JSON.stringify(got[i] ?? null)}, wanted ${JSON.stringify(wanted[i] ?? null)}`
  }
  return ''
}

let displayUp = false
async function boot (n, extraArgv = []) {
  if (!displayUp) { await env.up(); displayUp = true }
  const record = path.join(base, `said-${n}.txt`)
  const shell = env.launchShell({
    WIRECOPY_SPEECH_SAY: path.join(FIX, 'say-recorder.sh'),
    SAY_RECORD: record,
    XDG_DATA_HOME: path.join(base, `xdg-${n}`),
    WIRECOPY_SHELL_USERDATA: path.join(base, `electron-${n}`)
  }, extraArgv)
  const term = await attach(CDP_PORT, 'term.html', 'terminal pane')
  await sleep(5000)
  env.activate()
  return { shell, term, record }
}
// Each stage ends with everything it started gone, the display too; the next starts afresh.
const end = () => { env.down(); env.procs = []; displayUp = false }

const geometry = wid => {
  const g = env.x('getwindowgeometry', wid)
  const pos = g.match(/Position: (-?\d+),(-?\d+)/)
  const size = g.match(/Geometry: (\d+)x(\d+)/)
  return { x: +pos[1], y: +pos[2], w: +size[1], h: +size[2] }
}
const appCentre = () => {
  const g = geometry(env.x('search', '--name', '^Wire Copy$').trim().split('\n')[0])
  return { x: g.x + g.w / 2, y: g.y + g.h / 2 }
}
const hintShown = async () => {
  const pane = await attach(CDP_PORT, 'term.html', 'terminal pane')
  try {
    return await pane.eval("[...document.documentElement.children].map(e => e.textContent || '').join(' ')")
  } finally { pane.close() }
}

// A REAL operating-system drag from another app (gates/drag-source): a link (--link=) or a
// file (--file=), carried across the screen with real pointer events and let go over
// Wire Copy. `over` looks at the screen while the drag lingers there.
async function dragFrom (sourceArgs, over) {
  const source = spawn(ELECTRON, [path.join(SHELL_DIR, 'gates', 'drag-source', 'main.js'), '--no-sandbox', '--at=1380,24', ...sourceArgs], {
    detached: true,
    stdio: 'ignore',
    env: { ...process.env, DISPLAY, ELECTRON_DISABLE_SECURITY_WARNINGS: '1', DRAG_SOURCE_USERDATA: path.join(base, 'drag-source-data') }
  })
  source.ownGroup = true
  env.procs.push(source)
  let wid = ''
  for (let i = 0; i < 40 && !wid; i++) {
    await sleep(300)
    try { wid = env.x('search', '--name', '^Drag source$').trim().split('\n')[0] } catch {}
  }
  if (!wid) throw new Error('the drag-source window did not appear')
  await sleep(900)
  const g = geometry(wid)
  const from = { x: g.x + g.w / 2, y: g.y + g.h / 2 }
  const to = appCentre()
  env.mouse(from.x, from.y); await sleep(250)
  env.x('mousedown', '1'); await sleep(250)
  for (const d of [6, 14, 24]) { env.mouse(from.x - d, from.y + d); await sleep(150) }
  await sleep(700)
  for (let i = 1; i <= 16; i++) { env.mouse(from.x + (to.x - from.x) * i / 16, from.y + (to.y - from.y) * i / 16); await sleep(45) }
  for (const d of [3, -3, 2]) { env.mouse(to.x + d, to.y + d); await sleep(180) }
  let seen
  try { seen = over ? await over() : undefined } finally {
    env.mouse(to.x, to.y); await sleep(150)
    env.x('mouseup', '1')
  }
  await sleep(700)
  try { process.kill(-source.pid, 'SIGTERM') } catch {}
  return seen
}

// A .webloc as macOS writes it: a property list with one entry, URL.
function webloc (file, url, binary) {
  if (!binary) {
    fs.writeFileSync(file, `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>URL</key><string>${url.replace(/&/g, '&amp;')}</string></dict></plist>
`)
    return file
  }
  // bplist00: { "URL": "<url>" } - a dictionary of one key and one ASCII string.
  const str = s => {
    const b = Buffer.from(s, 'latin1')
    return Buffer.concat([b.length < 15 ? Buffer.from([0x50 | b.length]) : Buffer.from([0x5f, 0x10, b.length]), b])
  }
  const objects = [Buffer.from([0xd1, 0x01, 0x02]), str('URL'), str(url)]
  const offsets = []
  let at = 8
  for (const o of objects) { offsets.push(at); at += o.length }
  const table = Buffer.from(offsets.map(o => [o >> 8, o & 0xff]).flat())
  const trailer = Buffer.alloc(32)
  trailer[6] = 2; trailer[7] = 1
  trailer.writeBigUInt64BE(3n, 8); trailer.writeBigUInt64BE(0n, 16); trailer.writeBigUInt64BE(BigInt(at), 24)
  fs.writeFileSync(file, Buffer.concat([Buffer.from('bplist00', 'latin1'), ...objects, table, trailer]))
  return file
}

async function stageDrop () {
  console.log('\n— drop: a link dragged from another app is read aloud —')
  const { shell, term, record } = await boot(1)
  shot('before')
  const hint = await dragFrom([`--link=${SITE}/article.html`], async () => {
    const text = await hintShown().catch(() => '')
    shot('dragging-over')
    return text
  })
  const at = hint.indexOf('Drop to read')
  check('R1 over the window the hint says the page will be read aloud', /Drop to read aloud/.test(hint), at >= 0 ? hint.slice(at, at + 110).replace(/\s+/g, ' ') : 'no hint')
  const title = EXPECT['article.html'].title
  const words = spokenBody('article.html')
  const screens = []
  const got = await waitForSaid(record, words.length, 60000, term, screens)
  await sleep(1500)
  shot('reading')
  const txt = await termText(term)
  check('R2 the page is in the reader under its headline', txt.includes(title), txt.slice(0, 200))
  const seen = screens.join(' ')
  check('R3 the section headings are in the reader as the voice reaches them', seen.includes('What changed on the water') && seen.includes('What comes next'))
  const differs = compare(got, words)
  check('R4 the headline, then the body, in order, is what was said', !differs, differs || `${got.length} passages`)
  check('R5 nothing from the navigation, sidebar, advert, related stories or comments was said',
    !got.some(l => /Subscribe|cookies|Riverline|Beavers|Lovely to read|Most read|newsletter|Share on/.test(l)))
  const st = await shellState(term)
  check('R6 the live page stayed hidden (the person follows in their own browser)', st && !st.revealed, JSON.stringify(st && { revealed: st.revealed, mode: st.mode }))
  check('R7 the shell said nothing about the address', !shell.stderrText.includes(SITE), shell.stderrText.split('\n').filter(l => l.includes('127.0.0.1')).slice(0, 2).join(' | '))
  end()
}

async function stageFragment () {
  console.log('\n— fragment: an address with #section starts reading there —')
  const { record } = await boot(2)
  await dragFrom([`--link=${SITE}/docs.html#interval`])
  const words = spokenBody('docs.html#interval', { title: false })
  const from = EXPECT['docs.html#interval'].body.findIndex(b => b.startsWith('>> '))
  const wanted = words.slice(from)
  const got = await waitForSaid(record, wanted.length)
  shot('fragment-reading')
  const differs = compare(got, wanted)
  check('F1 reading starts at "How often it checks" and goes on from there', !differs, differs || `${got.length} passages`)
  check('F2 the table rows are said as rows, their cells apart', got.includes('interval, 30, Seconds between checks'))
  end()
}

async function stageWebloc () {
  console.log('\n— webloc: a saved address, dropped as a file and handed over by a second launch —')
  const { record } = await boot(3)
  const binary = webloc(path.join(base, 'Lighthouse.webloc'), `${SITE}/wiki.html`, true)
  await dragFrom([`--file=${binary}`])
  let wanted = spokenBody('wiki.html')
  let got = await waitForSaid(record, wanted.length)
  shot('webloc-dropped')
  let differs = compare(got, wanted)
  check('W1 a binary .webloc dropped on the window: its page is read aloud', !differs, differs || `${got.length} passages`)

  // A second launch naming a .webloc (what the Dock icon and the droplet do): the running
  // app takes it.
  const xml = webloc(path.join(base, 'Bakers & starters.webloc'), `${SITE}/forum.html`, false)
  fs.writeFileSync(record, '')
  const second = env.launchShell({ XDG_DATA_HOME: path.join(base, 'xdg-3'), WIRECOPY_SHELL_USERDATA: path.join(base, 'electron-3') }, [xml])
  wanted = spokenBody('forum.html')
  got = await waitForSaid(record, wanted.length)
  shot('webloc-second-launch')
  differs = compare(got, wanted)
  check('W2 an XML .webloc handed over by a second launch: its page is read aloud', !differs, differs || `${got.length} passages`)
  check('W3 the second launch left at once', second.exitCode !== null || await new Promise(resolve => { second.on('exit', () => resolve(true)); setTimeout(() => resolve(false), 5000) }))
  end()
}

async function stageGate () {
  console.log('\n— gate: the page is behind a challenge; reading waits for it —')
  const { term, record } = await boot(4)
  await dragFrom([`--link=${SITE}/gated`])
  let cued = null
  for (let i = 0; i < 30 && !cued; i++) {
    await sleep(500)
    const txt = await termText(term)
    if (/browser|CAPTCHA|challenge|verif/i.test(txt)) cued = txt
  }
  shot('gate')
  check('G1 the gate box shows while the challenge is up', !!cued, (cued || '').slice(0, 200))
  check('G2 nothing is said while the page is behind the challenge', said(record).length === 0, said(record).join(' | ').slice(0, 120))
  const wanted = spokenBody('docs.html')
  const got = await waitForSaid(record, wanted.length, 90000)
  shot('gate-cleared-reading')
  const differs = compare(got, wanted)
  check('G3 once it clears, the page is read aloud without a key pressed', !differs, differs || `${got.length} passages`)
  end()
}

try {
  for (const s of stages) {
    if (s === 'drop') await stageDrop()
    if (s === 'fragment') await stageFragment()
    if (s === 'webloc') await stageWebloc()
    if (s === 'gate') await stageGate()
  }
} catch (err) {
  check('the probe ran to the end', false, String(err && err.stack).slice(0, 400))
  end()
} finally {
  server.close()
}
summary()
