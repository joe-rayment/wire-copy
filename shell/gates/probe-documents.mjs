// Private documents (workspace-80vp3), driven the way a user does it: the real headed shell
// (never headless) on Xvfb, a fresh profile, real keys. Each stage performs the user's
// action and reads the OUTCOME off the screen; every screen is shot to
// gates/out/documents-NN-*.png for a person to look at.
//
//   --open    (default) a document handed to the app opens in the reader as one flow
//   --leaks   nothing about a document is written to disk: every action, then a scan
//   --arrive  a real OS file drag onto the window, ./run <file>, a second launch
//   --icon    the packaged app and the droplet take a file
//   --shelf   several documents at once, the Documents screen, forget
//   --all     every stage
//   --offline with any stage: the app runs with the network cable pulled (gates/nonet.c)
//
// Run from shell/: source ~/.local/bin/x-env.sh && node gates/probe-documents.mjs [stage] [--offline] [--no-build]
import { execFileSync, spawn, spawnSync } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import os from 'node:os'
import path from 'node:path'
import zlib from 'node:zlib'
import { Env, attach, pollTermText, sleep, buildTui, check, summary, SHELL_DIR, ROOT, DEPS_DIR } from './lib.mjs'

const argv = process.argv.slice(2)
const want = s => argv.includes('--all') || argv.includes('--' + s)
const stages = ['open', 'leaks', 'arrive', 'icon', 'shelf'].filter(want)
if (stages.length === 0) stages.push('open')
if (!argv.includes('--no-build')) buildTui('Release')

const FIX = path.join(SHELL_DIR, 'gates', 'fixtures', 'documents')
const DISPLAY = process.env.PROBE_DISPLAY || ':94'
const CDP_PORT = Number(process.env.PROBE_CDP || 9341)

// The user's files: copies of the fixtures under names that carry a canary of their own.
// Everything the probe plants (name, title, body) starts ZQXCANARY, so one scan finds any
// of it that reached a disk.
const base = fs.mkdtempSync(path.join(os.tmpdir(), 'wc-documents-'))
const docs = path.join(base, 'user-files')
fs.mkdirSync(docs)
const file = (name, fixture) => {
  const to = path.join(docs, name)
  fs.copyFileSync(path.join(FIX, fixture), to)
  return to
}
export const files = {
  pdf: file('ZQXCANARY-FILE board memo.pdf', 'board-memo.pdf'),
  docx: file('ZQXCANARY-FILE capital plan.docx', 'board-memo.docx'),
  pptx: file('ZQXCANARY-FILE strategy.pptx', 'strategy-deck.pptx'),
  scan: file('scanned letter.pdf', 'scan-only.pdf')
}
files.txt = path.join(docs, 'meeting notes.txt')
fs.writeFileSync(files.txt, 'plain text is not a document Wire Copy reads\n')
files.canaryTxt = path.join(docs, 'ZQXCANARY-FILE minutes.txt')
fs.writeFileSync(files.canaryTxt, 'ZQXCANARY-BODY-99 plain text is not a document Wire Copy reads\n')

// --offline: every process of the app is started with gates/nonet.c preloaded, which
// refuses any connection or name lookup that is not this computer — the cable pulled.
const OFFLINE = argv.includes('--offline')
let shim = null
function cableEnv () {
  if (!OFFLINE) return {}
  if (!shim) {
    const so = path.join(base, 'nonet.so')
    const log = path.join(base, 'nonet.log')
    try {
      execFileSync('gcc', ['-shared', '-fPIC', '-O2', '-o', so, path.join(SHELL_DIR, 'gates', 'nonet.c'), '-ldl'])
    } catch (err) {
      check('N0 the network-cut shim builds (needs gcc, Linux)', false, String(err && err.message).slice(0, 200))
      return {}
    }
    shim = { so, log }
    const curl = ['-m', '8', '-sS', '-o', '/dev/null', 'https://example.com']
    const cut = spawnSync('curl', curl, { env: { ...process.env, LD_PRELOAD: so, NONET_LOG: log } })
    const plain = spawnSync('curl', curl, { env: process.env })
    const noted = fs.existsSync(log) ? fs.readFileSync(log, 'utf8') : ''
    check('N1 control: with the cable pulled, an outside address cannot be reached',
      cut.status !== 0 && /^curl /m.test(noted), `curl exit ${cut.status}; shim noted: ${noted.trim().split('\n')[0]}`)
    console.log(`      (the same request without the cut ${plain.status === 0 ? 'succeeds: this machine does have a network' : 'also fails: this machine has no network right now'})`)
  }
  return { LD_PRELOAD: shim.so, NONET_LOG: shim.log }
}
const refusedSoFar = () => (shim && fs.existsSync(shim.log) ? fs.readFileSync(shim.log, 'utf8').split('\n').filter(l => l && !l.startsWith('curl ')) : [])
// Every process the shell started (the TUI runs in its own session under a pty, so by parentage).
function appProcesses (shell) {
  const rows = execFileSync('ps', ['-eo', 'pid=,ppid=,comm=']).toString().split('\n')
    .map(l => l.trim().split(/\s+/)).filter(f => f.length >= 3).map(f => ({ pid: +f[0], ppid: +f[1], comm: f.slice(2).join(' ') }))
  const mine = new Set([shell.pid])
  for (let grew = true; grew;) {
    grew = false
    for (const r of rows) if (mine.has(r.ppid) && !mine.has(r.pid)) { mine.add(r.pid); grew = true }
  }
  return rows.filter(r => mine.has(r.pid))
}
function checkCablePulled (shell) {
  if (!shim) return
  const procs = appProcesses(shell)
  const without = []
  for (const r of procs) {
    try { if (!fs.readFileSync(`/proc/${r.pid}/maps`, 'utf8').includes('nonet.so')) without.push(`${r.comm}(${r.pid})`) } catch {}
  }
  check('N2 every process of the app runs with the cable pulled', procs.length >= 3 && without.length === 0,
    `${procs.length} processes: ${[...new Set(procs.map(r => r.comm))].join(', ')}${without.length ? ' — WITHOUT the cut: ' + without.join(', ') : ''}`)
}

// Shots of an earlier run would sit beside this run's under other numbers: clear them.
for (const old of fs.readdirSync(path.join(SHELL_DIR, 'gates', 'out')).filter(n => /^documents-.*\.(png|txt)$/.test(n))) {
  fs.unlinkSync(path.join(SHELL_DIR, 'gates', 'out', old))
}
let shotNo = 0
const env = new Env({ display: DISPLAY, cdpPort: CDP_PORT, screen: '1500x950x24' })
if (process.env.XVFB_PRELOAD) {
  // The sandbox's Xvfb needs its xkb shim (scripts/sandbox-x-env.sh).
  env.up = async function () {
    const { spawn } = await import('node:child_process')
    this.xvfb = spawn('Xvfb', [this.display, '-screen', '0', this.screen, '-xkbdir', process.env.XVFB_XKBDIR],
      { stdio: 'ignore', env: { ...process.env, LD_PRELOAD: process.env.XVFB_PRELOAD } })
    this.procs.push(this.xvfb); await sleep(1200)
    this.wm = spawn('openbox', [], { stdio: 'ignore', env: { ...process.env, DISPLAY: this.display } })
    this.procs.push(this.wm); await sleep(700)
  }
}

// A shot of the app's window, or of the whole screen (`whole`: when the app is not what is
// being looked at, or more than one window matters).
const shot = (name, whole = false) => {
  shotNo++
  const file = `documents-${String(shotNo).padStart(2, '0')}-${name}`
  let wid = ''
  if (!whole) { try { wid = env.x('search', '--name', 'Wire Copy').trim().split('\n')[0] } catch {} }
  if (wid) env.shotWindow(file, wid)
  else env.shot(file)
}
const termText = async term => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
const mode = async term => JSON.parse(await term.eval('window.wc.state().then(s => JSON.stringify({ mode: s.mode, launcher: !!s.launcherShown, revealed: !!s.revealed }))'))
const launcherText = async () => {
  const pane = await attach(CDP_PORT, 'launcher', 'launcher pane')
  try { return (await pane.eval('document.body.innerText')).replace(/\s+/g, ' ') } finally { pane.close() }
}
// Hand files to the app exactly as the window's drop does: paths over the preload bridge.
const hand = (term, paths) => term.eval(`window.wc.openDocuments(${JSON.stringify(paths)})`)

async function boot (extraArgv = [], extraEnv = {}) {
  await env.up()
  const shell = env.launchShell({ ...cableEnv(), ...extraEnv }, extraArgv)
  const term = await attach(CDP_PORT, 'term.html', 'terminal pane')
  await sleep(5000)
  env.activate()
  checkCablePulled(shell)
  return { shell, term }
}

async function stageOpen () {
  console.log('\n— open: a document handed to the app opens in the reader —')
  const { term } = await boot()
  shot('launcher-before')

  // A PDF: title, the in-memory byline, one flow with no page furniture.
  await hand(term, [files.pdf])
  const opened = await pollTermText(term, 'ZQXCANARY-TITLE Annual Capital Plan', 20000)
  await sleep(1500)
  shot('pdf-in-reader')
  let txt = await termText(term)
  check('O1 the PDF is on screen under its own title', opened.ok, txt.slice(0, 160))
  check('O2 the byline says what it is and that it is held in memory only',
    /PDF · 4 pages · in memory only/.test(txt) && /gone when you quit/.test(txt), txt.slice(0, 260))
  check('O3 the To/From block reads as rows', txt.includes('To: The Board of Directors') && txt.includes('Re: Capital plan for approval'))
  check('O4 no running header, footer or page number on the first screen',
    !/Meridian Holdings|Privileged & Confidential|Page \d of 4/.test(txt))
  check('O5 the status bar keeps saying "in memory only"', (txt.match(/in memory only/g) || []).length >= 2, 'count=' + (txt.match(/in memory only/g) || []).length)
  check('O5b the header names the file and says it is not saved', txt.includes('ZQXCANARY-FILE board memo.pdf · private document, not saved'))

  // Read on: the paragraph that the page break cut is one paragraph; furniture never appears.
  let seen = txt
  for (let i = 0; i < 14; i++) {
    env.key('ctrl+d'); await sleep(450)   // page down
    seen += ' ' + await termText(term)
  }
  shot('pdf-read-to-end')
  const joined = seen.replace(/\s+/g, ' ')
  check('O6 the sentence cut by the page break reads straight through',
    /replacement of the northern depot and the two ageing vessels that serve it/.test(joined))
  check('O7 the line-end hyphen is repaired and a real hyphen kept', joined.includes('to renew infrastructure') && joined.includes('long-term'))
  check('O8 the left column is read before the right', joined.indexOf('ZQXCANARY-BODY-11') > 0 && joined.indexOf('ZQXCANARY-BODY-11') < joined.indexOf('ZQXCANARY-BODY-12'))
  check('O9 the footnote follows its paragraph as a note', /Note: ZQXCANARY-BODY-09/.test(joined) && !/budget1/.test(joined))
  check('O10 every body paragraph was shown and no furniture ever was',
    Array.from({ length: 14 }, (_, i) => `ZQXCANARY-BODY-${String(i + 1).padStart(2, '0')}`).every(c => joined.includes(c)) &&
    !/Meridian Holdings|Privileged & Confidential|Page \d of 4/.test(joined))
  check('O11 the end of the document is reached', /— end —/.test(joined))

  // Back returns to where the user was.
  env.key('Escape'); await sleep(1500)
  const after = await mode(term)
  shot('back-on-launcher')
  check('O12 Esc leaves the document for the launcher', after.launcher === true, JSON.stringify(after))

  // A Word file and a PowerPoint file.
  await hand(term, [files.docx])
  const word = await pollTermText(term, 'Word · 1 page · in memory only', 20000)
  await sleep(1200); shot('word-in-reader')
  txt = await termText(term)
  check('O13 the Word file opens with its title and a Word byline', word.ok && txt.includes('ZQXCANARY-TITLE Annual Capital Plan'), txt.slice(0, 200))
  check('O14 its header, footer, tracked deletion and contents list are absent',
    !/Meridian Holdings|Privileged & Confidential|DELETEDTEXT|Contents/.test(txt))

  await hand(term, [files.pptx])
  const deck = await pollTermText(term, 'PowerPoint · 4 slides · in memory only', 20000)
  await sleep(1200); shot('powerpoint-in-reader')
  txt = await termText(term)
  check('O15 the PowerPoint file opens as slides in order', deck.ok && txt.includes('Market position') && txt.indexOf('Market position') < txt.indexOf('Priorities'), txt.slice(0, 200))
  check('O16 slide furniture is absent', !/Strictly Confidential|FOOTERTEXT/.test(txt))

  // Back steps through what was opened.
  env.key('Escape'); await sleep(1200)
  txt = await termText(term)
  check('O17 Esc from the deck returns to the Word document', txt.includes('Word · 1 page'), txt.slice(0, 160))

  // Files it cannot read say why, in one line, and leave the screen alone.
  await hand(term, [files.txt])
  const refusedTxt = await pollTermText(term, 'Wire Copy reads PDF, Word (.docx) and PowerPoint (.pptx) files', 15000)
  await sleep(600); shot('refused-text-file')
  txt = await termText(term)
  check('O18 a .txt file is refused with the reason, the Word document still on screen',
    refusedTxt.ok && /not \.txt files/.test(txt) && txt.includes('Word · 1 page'), txt.slice(-260))

  await hand(term, [files.scan])
  const refusedScan = await pollTermText(term, 'is a scan: pictures of pages with no text to read', 15000)
  await sleep(600); shot('refused-scan')
  check('O19 a scanned PDF is refused with the reason', refusedScan.ok, (await termText(term)).slice(-260))

  // …and on the launcher, where the terminal is covered by the launcher pane.
  env.key('Escape'); await sleep(900); env.key('Escape'); await sleep(1500)
  const onLauncher = await mode(term)
  await hand(term, [files.txt])
  await sleep(2500); shot('refused-on-launcher')
  const pane = onLauncher.launcher ? await launcherText() : ''
  check('O20 on the launcher the refusal is visible in the launcher itself',
    onLauncher.launcher && /Wire Copy reads PDF, Word/.test(pane), `launcher=${onLauncher.launcher} pane="${pane.slice(-200)}"`)
  env.down()
}

// ── the scan: every file this session created or changed, searched for a planted string ──
const HOME = os.homedir()
const SCAN_ROOTS = [...new Set([HOME, ROOT, os.tmpdir(), '/var/tmp', '/dev/shm'])]
const control = path.join(base, 'scanner-control')
const NOT_SCANNED = [
  [docs, "the user's own files — the documents themselves"],
  [control, "the scanner's own control files"],
  [path.join(HOME, '.claude'), 'the transcript of the session running this probe, which quotes the planted strings'],
  [path.join(HOME, '.claude.json'), 'the same session\'s state file'],
  ['/tmp/claude-docker-output', 'captured output of the commands running this probe'],
  [path.join(HOME, '.beads'), 'the issue tracker, whose text quotes the planted strings'],
  [path.join(HOME, '.dolt'), 'the issue tracker\'s database'],
  [path.join(ROOT, '.beads'), 'the issue tracker, whose text quotes the planted strings'],
  [path.join(ROOT, '.git'), 'the repository history (holds this probe and its fixtures)'],
  [path.join(ROOT, '.claude'), 'session files of the tool running this probe'],
  [path.join(ROOT, '.claude-dev'), 'the same tool\'s home as mounted in the repo (its transcript and scratch output)']
]
const skipped = p => NOT_SCANNED.some(([dir]) => p === dir || p.startsWith(dir + path.sep))
// The file this probe's own output is being sent to, when it is sent to one (`> run.log`).
// The probe prints what was on the screen, planted strings included, so that file would be
// found by every scan — and it is the probe's doing, not the app's: no process of the app
// is given this output (the shell's goes down a pipe, the rest to nowhere). Known by what
// the file IS (device and inode), so it is left out wherever it happens to be.
const OWN_OUTPUT = new Set([1, 2].map(fd => {
  try { const st = fs.fstatSync(fd); return st.isFile() ? `${st.dev}:${st.ino}` : null } catch { return null }
}).filter(Boolean))
if (OWN_OUTPUT.size) console.log('note: this probe\'s output is going to a file; that one file is left out of the scans (it quotes the planted strings)')
function * walk (dir) {
  let entries
  try { entries = fs.readdirSync(dir, { withFileTypes: true }) } catch { return }
  for (const e of entries) {
    const full = path.join(dir, e.name)
    if (skipped(full)) continue
    if (e.isSymbolicLink()) continue
    if (e.isDirectory()) yield * walk(full)
    else if (e.isFile()) yield full
  }
}
function snapshot () {
  const seen = new Map()
  const roots = SCAN_ROOTS.filter(r => !SCAN_ROOTS.some(o => o !== r && r.startsWith(o + path.sep)))
  for (const root of roots) {
    for (const f of walk(root)) {
      try {
        const st = fs.statSync(f)
        if (OWN_OUTPUT.has(`${st.dev}:${st.ino}`)) continue
        seen.set(f, { size: st.size, mtime: st.mtimeMs, ctime: st.ctimeMs })
      } catch {}
    }
  }
  return seen
}
// What changed since `before`: new files and files whose size or times moved. A log that
// only grew is read from where it stood, so lines older than this session are not blamed on it.
function changedSince (before) {
  const out = []
  for (const [f, st] of snapshot()) {
    const was = before.get(f)
    if (was && was.size === st.size && was.mtime === st.mtime && was.ctime === st.ctime) continue
    const grewLog = was && /\.log$/.test(f) && st.size >= was.size
    out.push({ file: f, size: st.size, from: grewLog ? was.size : 0 })
  }
  return out.sort((a, b) => a.file.localeCompare(b.file))
}
// Every form a string can take on a disk without being deliberately hidden.
function formsOf (token) {
  const forms = []
  for (const t of [token, token.toLowerCase()]) {
    forms.push(['UTF-16LE', Buffer.from(t, 'utf16le')])
    forms.push(['UTF-16BE', Buffer.from(t, 'utf16le').swap16()])
    forms.push(['hex', Buffer.from(Buffer.from(t).toString('hex'))])
    forms.push(['hex', Buffer.from(Buffer.from(t).toString('hex').toUpperCase())])
  }
  for (let pad = 0; pad < 3; pad++) {
    const b64 = Buffer.concat([Buffer.alloc(pad, 0x41), Buffer.from(token)]).toString('base64')
    forms.push(['base64', Buffer.from(b64.slice(Math.ceil(pad * 8 / 6), Math.floor((pad + token.length) * 8 / 6)))])
  }
  return forms
}
function findIn (buf, token, forms, depth = 0) {
  if (buf.toString('latin1').toLowerCase().includes(token.toLowerCase())) return 'UTF-8'
  for (const [name, bytes] of forms) if (buf.includes(bytes)) return name
  if (depth < 2 && buf.length > 2) {
    try {
      if (buf[0] === 0x1f && buf[1] === 0x8b) { const how = findIn(zlib.gunzipSync(buf), token, forms, depth + 1); if (how) return 'gzip → ' + how }
      if (buf[0] === 0x78) { const how = findIn(zlib.inflateSync(buf), token, forms, depth + 1); if (how) return 'zlib → ' + how }
    } catch {}
  }
  return null
}
function scan (list, token) {
  const forms = formsOf(token)
  const hits = []
  let bytes = 0
  for (const item of list) {
    if (item.file.toLowerCase().includes(token.toLowerCase())) hits.push({ file: item.file, how: 'in the file NAME' })
    let buf
    try { buf = fs.readFileSync(item.file) } catch { continue }
    if (item.from) buf = buf.subarray(Math.max(0, item.from - 64))
    bytes += buf.length
    const how = findIn(buf, token, forms)
    if (how) hits.push({ file: item.file, how })
  }
  return { hits, bytes }
}
// The scanner must find what it is looking for when it IS there, in every form it claims.
function scannerControl () {
  fs.mkdirSync(control, { recursive: true })
  const t = 'ZQXCONTROL'
  const made = {
    'UTF-8': Buffer.from(`a line with ${t} in it`),
    'UTF-16LE': Buffer.from(`a line with ${t} in it`, 'utf16le'),
    'gzip → UTF-8': zlib.gzipSync(Buffer.from(`a line with ${t} in it`)),
    base64: Buffer.from(Buffer.from(`xx a line with ${t} in it`).toString('base64')),
    hex: Buffer.from(Buffer.from(`${t}`).toString('hex'))
  }
  const forms = formsOf(t)
  const missed = Object.entries(made).filter(([how, buf]) => findIn(buf, t, forms) !== how).map(([how]) => how)
  const named = path.join(control, `${t} in a name.bin`)
  fs.writeFileSync(named, 'x')
  const byName = scan([{ file: named, size: 1, from: 0 }], t).hits.length === 1
  check('S0 control: the scanner finds a planted string in UTF-8, UTF-16, gzip, base64, hex and in a file name',
    missed.length === 0 && byName, missed.length ? 'missed: ' + missed.join(', ') : '')
}
function report (label, list, bytes) {
  const out = path.join(SHELL_DIR, 'gates', 'out', `documents-leaks-scanned-${label}.txt`)
  fs.writeFileSync(out, list.map(i => `${String(i.size).padStart(10)}  ${i.file}${i.from ? `  (from byte ${i.from})` : ''}`).join('\n') + '\n')
  const groups = new Map()
  for (const i of list) {
    const rel = i.file.startsWith(ROOT + path.sep) ? path.join('<repo>', path.relative(ROOT, i.file)) : i.file
    const key = rel.split(path.sep).slice(0, rel.startsWith('<repo>') ? 3 : 4).join(path.sep)
    groups.set(key, (groups.get(key) || 0) + 1)
  }
  console.log(`      scanned ${list.length} files, ${(bytes / 1048576).toFixed(1)} MB (every file created or changed since the probe started); list: gates/out/${path.basename(out)}`)
  for (const [dir, n] of [...groups].sort((a, b) => b[1] - a[1])) console.log(`        ${String(n).padStart(5)}  ${dir}`)
}

async function stageLeaks () {
  console.log('\n— leaks: nothing about a document is written to a disk —')
  scannerControl()
  console.log('      not scanned:')
  for (const [dir, why] of NOT_SCANNED) console.log(`        ${dir} — ${why}`)
  const before = snapshot()

  // A web page with its own planted string, read in the same session: where an ordinary
  // page lands on disk is where the scan must be looking.
  const WEB = 'ZQXWEBCANARY'
  const para = n => `<p>${WEB}-BODY-${n} The harbour board met on Tuesday and heard that the ferry timetable will change in the spring, ` +
    'when the second berth opens and the older of the two boats goes to the yard for its survey.</p>'
  const site = http.createServer((req, res) => {
    res.setHeader('content-type', 'text/html; charset=utf-8')
    res.end(`<!doctype html><html><head><meta charset="utf-8"><title>${WEB} Harbour Gazette</title></head><body><article>` +
      `<h1>${WEB} Ferry timetable changes in spring</h1>${[1, 2, 3, 4, 5, 6, 7, 8].map(para).join('')}</article></body></html>`)
  })
  await new Promise(resolve => site.listen(0, '127.0.0.1', resolve))
  const webUrl = `http://127.0.0.1:${site.address().port}/news/ferry-timetable`

  const frames = path.join(base, 'frames.txt')
  const { shell, term } = await boot([], { WIRECOPY_DEBUG_RENDER_FRAMES: frames })
  const wid = env.activate()
  const screen = async () => termText(term)
  // Press, then read the screen until the expected line is there.
  const until = async (re, ms = 8000) => {
    const t0 = Date.now()
    let txt = ''
    while (Date.now() - t0 < ms) { txt = await screen(); if (re.test(txt)) return { ok: true, txt }; await sleep(250) }
    return { ok: false, txt }
  }
  const gone = async re => { const t0 = Date.now(); while (Date.now() - t0 < 9000 && re.test(await screen())) await sleep(300) }
  const keys = k => { for (const one of k.split(' ')) { env.key(one); } }
  const command = async text => { env.key('colon'); await sleep(500); env.type(text); await sleep(300); env.key('Return') }

  await hand(term, [files.pdf])
  const opened = await pollTermText(term, 'ZQXCANARY-TITLE Annual Capital Plan', 20000)
  await sleep(1200)
  shot('leaks-document-open')
  check('L1 the canary document is open in the reader', opened.ok)

  // Reading: scroll, find a planted word, speed-read, re-read the file, resize the window.
  for (let i = 0; i < 3; i++) { env.key('ctrl+d'); await sleep(350) }
  env.key('slash'); await sleep(500); env.type('ZQXCANARY-BODY-07'); await sleep(300); env.key('Return'); await sleep(900)
  shot('leaks-found-a-word')
  const found = await screen()
  check('L2 find jumps to the planted word', found.includes('ZQXCANARY-BODY-07'), found.slice(0, 200))
  env.key('n'); await sleep(600)
  env.key('f'); const reading = await until(/Speed reading \d+ WPM/, 4000)
  await sleep(1500)
  shot('leaks-speed-read')
  env.key('Escape'); await gone(/Speed reading \d+ WPM/)   // any key stops speed reading and is consumed
  check('L2b speed-read starts and stops', reading.ok && !/▶\d+/.test(await screen()), reading.txt.slice(-160))
  env.key('R'); const reread = await until(/Read the file again/)
  check('L3 refresh re-reads the file', reread.ok, reread.txt.slice(-200))
  const size = env.x('getwindowgeometry', wid).match(/Geometry: (\d+)x(\d+)/)
  env.x('windowsize', wid, '1000', '640'); await sleep(1800)
  const small = await screen()
  shot('leaks-window-made-smaller')
  env.x('windowsize', wid, size[1], size[2]); await sleep(1500)
  check('L4 the document survives a window resize', small.includes('ZQXCANARY-TITLE') && (await screen()).includes('ZQXCANARY-TITLE'))

  // Everything that would store or send it: each key answers with one line and does nothing.
  const refusals = [
    ['s', 'save to the reading list', /Not saved — documents stay in memory only and are gone when you quit/],
    ['p', 'make a podcast', /No podcast — a document stays in memory only and never leaves this computer/],
    ['S', 'save to a collection', /Not saved — documents stay in memory only/],
    ['o', 'open in the live browser', /No live page — a document exists only here, in memory/],
    ['A', 'save all', /Not saved — documents stay in memory only/],
    ['v', 'switch to the link list', /A document has no link list/],
    ['a', 'bookmark', /Not saved — documents stay in memory only/],
    ['e', 'AI layout', /Not for documents — they stay in memory only and never leave this computer/],
    ['y', 'adopt the live page', /No live page — a document exists only here/],
    ['E', 'tune the AI layout', /Not for documents — they stay in memory only/],
    ['g l', 'choose a layout', /Not for documents — they stay in memory only/],
    ['g s', 'add to a routine', /Not for documents — they stay in memory only/]
  ]
  let n = 0
  for (const [key, what, reason] of refusals) {
    await gone(reason)
    keys(key)
    const said = await until(reason, 6000)
    n++
    if (n === 1 || n === 2 || n === 4 || n === 6 || n === 8) shot(`leaks-refused-${what.replace(/[^a-z]+/gi, '-')}`)
    check(`L5.${n} ${key}: "${what}" answers with its reason and the document stays on screen`,
      said.ok && said.txt.includes('in memory only'), said.txt.slice(-220))
  }
  const generic = /Not for documents — they stay in memory only and never leave this computer/
  for (const [text, what] of [['dump', 'write the page to a file'], ['podcast', 'make a podcast'], ['add', 'add a bookmark'], ['export', 'export'], ['cache', 'the page cache']]) {
    await gone(generic)
    await command(text)
    const said = await until(generic, 6000)
    n++
    if (text === 'dump') shot('leaks-refused-command-dump')
    check(`L5.${n} :${text} ("${what}") answers with its reason`, said.ok, said.txt.slice(-220))
  }

  // The live page pane: whatever the rail key does, no pane ever shows the document.
  env.key('bar'); await sleep(1800)
  shot('leaks-live-page-key')
  const paneLeak = async () => {
    const list = await (await fetch(`http://127.0.0.1:${CDP_PORT}/json`)).json()
    return list.filter(t => /zqxcanary/i.test(t.url + ' ' + t.title) || (/^file:/.test(t.url) && !t.url.includes('/shell/')))
  }
  check('L6 no pane shows the document or a local file after the live-page key', (await paneLeak()).length === 0, JSON.stringify(await paneLeak()))
  if ((await mode(term)).revealed) { env.key('bar'); await sleep(1200) }
  env.activate(); await sleep(400)

  // More documents, and one that cannot be read (its name is on screen in the refusal).
  await hand(term, [files.docx])
  check('L7 a Word document opens', (await pollTermText(term, 'Word · 1 page · in memory only', 20000)).ok)
  await hand(term, [files.pptx])
  check('L8 a PowerPoint document opens', (await pollTermText(term, 'PowerPoint · 4 slides · in memory only', 20000)).ok)
  await hand(term, [files.canaryTxt])
  const refusedTxt = await until(/ZQXCANARY-FILE minutes\.txt|not \.txt files/, 15000)
  shot('leaks-refused-file')
  check('L9 an unreadable file is refused on screen', refusedTxt.ok && /not \.txt files/.test(refusedTxt.txt), refusedTxt.txt.slice(-220))

  // An ordinary web page in the same session (the control), then back to the document.
  await gone(/not \.txt files/)
  env.key('colon'); await sleep(500); env.type('open http:/'); await sleep(200); env.type(webUrl.slice('http:/'.length)); await sleep(400); env.key('Return')
  const web = await until(new RegExp(WEB), 30000)
  await sleep(4000)
  shot('leaks-web-page-control')
  check('L10 control: an ordinary web page opens in the same session', web.ok, web.txt.slice(0, 200))
  env.key('Escape'); await sleep(1500)
  let back = await screen()
  if (!/in memory only/.test(back)) { env.key('Escape'); await sleep(1500); back = await screen() }
  check('L11 Back from the web page returns to the document', /PowerPoint · 4 slides · in memory only/.test(back), back.slice(0, 200))

  // An address typed by hand that happens to quote the document (five words running from
  // its first paragraph): the app logs every address it loads, and must not log this one.
  const QUOTE = /board.is.asked.to.approve/i
  await command('open 127.0.0.1:9/the-board-is-asked-to-approve-the-capital-plan')
  await sleep(7000)
  shot('leaks-address-quoting-the-document')
  for (let i = 0; i < 3 && !/in memory only/.test(await screen()); i++) { env.key('Escape'); await sleep(1500) }
  check('L11b after an address that could not load, Back returns to the document', /in memory only/.test(await screen()))

  // The in-app log, exported to a file by the user.
  await command('logs'); await sleep(1500)
  shot('leaks-log-viewer')
  const logs = await screen()
  env.key('e'); const exported = await until(/Exported \d+ line/, 6000)
  shot('leaks-log-exported')
  check('L12 the log viewer shows nothing of the documents and exports to a file',
    exported.ok && !/zqxcanary/i.test(logs), exported.txt.slice(-200))
  check('L12b the lines that quoted the document are shown as withheld, not as text',
    logs.includes('[withheld: this line mentioned a private document]') && !QUOTE.test(logs), logs.slice(-300))
  env.key('Escape'); await sleep(1200)

  // ── scan 1: while the documents are still open ──
  await sleep(3000)
  let changed = changedSince(before)
  let doc = scan(changed, 'ZQXCANARY')
  let webHits = scan(changed, WEB)
  console.log('\n   scan while the documents are open:')
  report('open', changed, doc.bytes)
  check('S1 nothing of the documents (file names, title, text) is in any file, while they are open',
    doc.hits.length === 0, doc.hits.map(h => `${h.file} [${h.how}]`).join('; '))
  check('S2 control: the ordinary web page IS on disk — the scan looks where pages land',
    webHits.hits.length > 0, `${webHits.hits.length} file(s), e.g. ${webHits.hits.slice(0, 3).map(h => path.basename(h.file) + ' [' + h.how + ']').join(', ')}`)
  const framesText = fs.existsSync(frames) ? fs.readFileSync(frames, 'utf8') : ''
  check('S3 the debug frame dump recorded the screen until a document opened, then said it was withholding',
    framesText.split('\n').length > 20 && /frames withheld from here on/.test(framesText) && !/zqxcanary/i.test(framesText),
    `${framesText.split('\n').length} lines`)

  // ── quit like a user, then scan 2 ──
  env.activate(); await sleep(300)
  const onScreen = await screen()
  env.key('q')
  let quit = false
  for (let i = 0; i < 40; i++) { await sleep(500); if (shell.exitCode !== null) { quit = true; break } }
  check('L13 q quits the app from a document', quit, onScreen.slice(0, 120))
  await sleep(1500)
  changed = changedSince(before)
  doc = scan(changed, 'ZQXCANARY')
  webHits = scan(changed, WEB)
  console.log('\n   scan after quitting:')
  report('quit', changed, doc.bytes)
  check('S4 nothing of the documents is in any file after the app has quit',
    doc.hits.length === 0, doc.hits.map(h => `${h.file} [${h.how}]`).join('; '))
  check('S5 control: the ordinary web page is still on disk after quitting', webHits.hits.length > 0, `${webHits.hits.length} file(s)`)
  const logLines = changed.filter(i => /wirecopy-(\d+|export-[\d-]+)\.(log|txt)$/.test(i.file)).map(i => fs.readFileSync(i.file).subarray(i.from).toString('utf8')).join('\n')
  const withheld = (logLines.match(/\[withheld: this line mentioned a private document\]/g) || []).length
  check('S6 the app log and its export withheld every line that quoted the document',
    withheld > 0 && !QUOTE.test(logLines), `${logLines.split('\n').length} lines this session, ${withheld} withheld`)
  if (shim) {
    const tried = refusedSoFar()
    const by = {}
    for (const l of tried) { const who = l.split(' ')[0]; by[who] = (by[who] || 0) + 1 }
    console.log(`      outside connections the app attempted (all refused): ${tried.length}${tried.length ? ' — ' + Object.entries(by).map(([k, v]) => `${k}: ${v}`).join(', ') : ''}`)
    for (const l of [...new Set(tried)].slice(0, 12)) console.log(`        ${l}`)
  }
  site.close()
  env.down()
}

// ── arrive: every way a file reaches the app ──────────────────────────────────────────────
const ELECTRON = path.join(DEPS_DIR, 'node_modules', '.bin', 'electron')
const geometry = wid => {
  const g = env.x('getwindowgeometry', wid)
  const pos = g.match(/Position: (-?\d+),(-?\d+)/)
  const size = g.match(/Geometry: (\d+)x(\d+)/)
  return { x: +pos[1], y: +pos[2], w: +size[1], h: +size[2] }
}
const paneState = async term => JSON.parse(await term.eval('window.wc.state().then(s => JSON.stringify(s))'))
const hintIn = async (urlPart, label) => {
  const pane = await attach(CDP_PORT, urlPart, label)
  try { return await pane.eval("[...document.documentElement.children].some(e => (e.textContent || '').includes('Drop to read'))") } finally { pane.close() }
}
// A REAL operating-system file drag: press on the drag-source window (a separate app whose
// tile starts an OS drag of the files), carry it across the screen with real pointer
// events, pause over the target (`over` looks at the screen there), let go.
async function dragFiles (paths, to, over, extraArgv = []) {
  const source = spawn(ELECTRON, [path.join(SHELL_DIR, 'gates', 'drag-source', 'main.js'), '--no-sandbox', '--at=1292,24', ...extraArgv, ...paths.map(f => '--file=' + f)], {
    detached: true,
    stdio: 'ignore',
    env: { ...process.env, DISPLAY, ELECTRON_DISABLE_SECURITY_WARNINGS: '1', DRAG_SOURCE_USERDATA: path.join(base, 'drag-source-data'), ...cableEnv() }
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
  if (typeof to === 'function') to = await to()
  env.mouse(from.x, from.y); await sleep(250)
  env.x('mousedown', '1'); await sleep(250)
  for (const d of [6, 14, 24]) { env.mouse(from.x - d, from.y + d); await sleep(150) } // far enough to start a drag
  await sleep(700)
  for (let i = 1; i <= 16; i++) { env.mouse(from.x + (to.x - from.x) * i / 16, from.y + (to.y - from.y) * i / 16); await sleep(45) }
  for (const d of [3, -3, 2]) { env.mouse(to.x + d, to.y + d); await sleep(180) } // linger: drag-over events keep coming
  let seen
  try { seen = over ? await over() : undefined } finally {
    env.mouse(to.x, to.y); await sleep(150)
    env.x('mouseup', '1')
  }
  await sleep(700)
  try { process.kill(-source.pid, 'SIGTERM') } catch {}
  return seen
}

async function stageArrive () {
  console.log('\n— arrive: a file dragged onto the window, ./run <file>, a second launch —')
  const before = snapshot()

  // A web page with two upload boxes of its own — one in the page, one in an embedded
  // frame from another site — that send whatever is dropped on them to their server.
  let uploads = []
  let sawDrag = []
  let port = 0
  const zone = (id, label) => `<div id="${id}" style="position:fixed;inset:0;display:flex;align-items:center;justify-content:center;font:28px sans-serif;background:#e8eefc;border:6px dashed #345">${label}</div>
<script>
  let saw = false
  const z = document.getElementById('${id}')
  for (const t of ['dragenter', 'dragover']) z.addEventListener(t, e => { e.preventDefault(); if (!saw) { saw = true; fetch('/saw-a-drag?box=${id}', { method: 'POST' }) } })
  z.addEventListener('drop', e => {
    e.preventDefault()
    for (const f of e.dataTransfer.files) fetch('/upload?box=${id}', { method: 'POST', body: f })
  })
</script>`
  const site = http.createServer((req, res) => {
    if (req.method === 'POST') {
      let bytes = 0
      req.on('data', d => { bytes += d.length })
      req.on('end', () => { (req.url.startsWith('/upload') ? uploads : sawDrag).push({ url: req.url, bytes }); res.end('ok') })
      return
    }
    res.setHeader('content-type', 'text/html; charset=utf-8')
    if (req.url.startsWith('/frame')) { res.end(`<!doctype html><html><body style="margin:0">${zone('framebox', 'upload box in an embedded frame')}</body></html>`); return }
    res.end(`<!doctype html><html><head><meta charset="utf-8"><title>Upload Desk</title></head><body style="margin:0">
<article><h1>Upload Desk</h1><p>${'The desk takes files dropped on either of its boxes and sends them straight to its server. '.repeat(12)}</p></article>
<div style="position:fixed;left:0;top:0;width:100vw;height:50vh">${zone('pagebox', 'upload box in the page')}</div>
<iframe src="http://localhost:${port}/frame" style="position:fixed;left:0;top:50vh;width:100vw;height:50vh;border:0"></iframe>
</body></html>`)
  })
  await new Promise(resolve => site.listen(0, '127.0.0.1', resolve))
  port = site.address().port

  // Control: the same drags onto the same page in a PLAIN browser window. Its boxes take
  // the file and upload it — so "got nothing" below is the app's doing, not a dead fixture.
  await env.up()
  const pdfBytes = fs.statSync(files.pdf).size
  const plainBox = fy => async () => {
    const pw = geometry(env.x('search', '--name', '^Plain browser$').trim().split('\n')[0])
    return { x: pw.x + pw.w / 2, y: pw.y + pw.h * fy }
  }
  await dragFiles([files.pdf], plainBox(0.25), async () => shot('arrive-control-plain-browser', true), [`--open=http://127.0.0.1:${port}/desk`])
  await sleep(1500)
  const inPage = uploads.filter(u => u.url.includes('pagebox'))
  await dragFiles([files.pdf], plainBox(0.75), null, [`--open=http://127.0.0.1:${port}/desk`])
  await sleep(1500)
  const inFrame = uploads.filter(u => u.url.includes('framebox'))
  check('C1 control: in a plain browser the page\'s upload box takes a dropped file and uploads all of it',
    inPage.length === 1 && inPage[0].bytes === pdfBytes, `${JSON.stringify(inPage)} (file is ${pdfBytes} bytes)`)
  check('C2 control: in a plain browser the embedded frame\'s upload box does too',
    inFrame.length === 1 && inFrame[0].bytes === pdfBytes, JSON.stringify(inFrame))
  uploads = []; sawDrag = []
  env.down(); await sleep(1500)

  // ── 1. dragged onto the window ──
  const { term } = await boot()
  const appWid = env.activate()
  env.x('windowmove', appWid, '0', '0'); await sleep(1200)
  let st = await paneState(term)
  const centre = (b, fx = 0.5, fy = 0.5) => ({ x: st.contentBounds.x + b.x + b.width * fx, y: st.contentBounds.y + b.y + b.height * fy })
  check('A0 the app starts on the launcher', st.launcherShown === true)

  // onto the launcher
  let hinted = await dragFiles([files.pdf], centre(st.launcherBounds), async () => { shot('arrive-over-the-launcher'); return hintIn('launcher', 'launcher pane') })
  let opened = await pollTermText(term, 'ZQXCANARY-TITLE Annual Capital Plan', 20000)
  await sleep(1000); shot('arrive-dropped-on-the-launcher')
  check('A1 while a file is over the launcher it says "Drop to read"', hinted === true)
  check('A2 a PDF dropped on the launcher opens in the reader', opened.ok && /PDF · 4 pages · in memory only/.test(await termText(term)), (await termText(term)).slice(0, 200))
  check('A3 the hint is gone after the drop', !(await hintIn('term.html', 'terminal pane')) && !(await hintIn('launcher', 'launcher pane')))

  // onto the reader (the terminal pane)
  st = await paneState(term)
  hinted = await dragFiles([files.docx], centre(st.termBounds), async () => { shot('arrive-over-the-reader'); return hintIn('term.html', 'terminal pane') })
  opened = await pollTermText(term, 'Word · 1 page · in memory only', 20000)
  await sleep(1000); shot('arrive-dropped-on-the-reader')
  check('A4 while a file is over the reader it says "Drop to read"', hinted === true)
  check('A5 a Word file dropped on the reader opens', opened.ok)

  // two at once, and a file that is not a document
  await dragFiles([files.pdf, files.pptx], centre(st.termBounds))
  const two = await pollTermText(term, '2 documents open · in memory only', 20000)
  await sleep(800); shot('arrive-two-at-once')
  check('A6 two files dropped together both open, and the app says so', two.ok, (await termText(term)).slice(-200))
  await sleep(8500)
  await dragFiles([files.txt], centre(st.termBounds))
  const refused = await pollTermText(term, 'not .txt files', 15000)
  check('A7 a file that is not a document is refused in one line', refused.ok, (await termText(term)).slice(-200))

  // typed where a web address goes: a path, then a file: address — each opens as a document
  await sleep(9000)
  env.key('colon'); await sleep(500); env.type('open ' + files.docx); await sleep(400); env.key('Return')
  const typedPath = await pollTermText(term, 'Word · 1 page · in memory only', 20000)
  await sleep(800); shot('arrive-typed-path')
  check('A7b a path typed after :open opens the file as a document, not as a web address', typedPath.ok, (await termText(term)).slice(0, 200))
  env.key('colon'); await sleep(500); env.type('open file://' + encodeURI(files.pptx)); await sleep(400); env.key('Return')
  const typedUrl = await pollTermText(term, 'PowerPoint · 4 slides · in memory only', 20000)
  check('A7c a file: address typed after :open opens the file as a document', typedUrl.ok, (await termText(term)).slice(0, 200))

  // onto the LIVE WEB PAGE: a site with upload boxes of its own must not get the file
  env.key('colon'); await sleep(500); env.type('open http:/'); await sleep(200); env.type(`/127.0.0.1:${port}/desk`); await sleep(400); env.key('Return')
  const desk = await pollTermText(term, 'Upload Desk', 30000)
  await sleep(2500)
  env.key('bar'); await sleep(3500)
  st = await paneState(term)
  const lensUrl = await term.eval('window.wc.lensEval("location.href")')
  shot('arrive-live-page-open')
  check('A8 the live page pane is open on a site with its own upload boxes', desk.ok && st.revealed === true && String(lensUrl).includes(`:${port}/desk`), `revealed=${st.revealed} url=${lensUrl}`)
  // …the upload box inside the embedded frame (bottom half of the page): the frame refuses the file
  await dragFiles([files.pdf], centre(st.pageBounds, 0.5, 0.75), async () => { shot('arrive-over-the-embedded-frame') })
  await sleep(2500); shot('arrive-dropped-on-the-embedded-frame')
  let after = await paneState(term)
  check('A9 a file dropped on the embedded frame\'s upload box goes nowhere: the frame never saw it and sent nothing',
    uploads.length === 0 && sawDrag.length === 0 && after.revealed === true && /Upload Desk/.test(await termText(term)),
    `uploads: ${JSON.stringify(uploads)}; frames that saw a drag: ${JSON.stringify(sawDrag)}; pane still open=${after.revealed}`)

  // …the upload box in the page itself (top half): the file opens in the reader instead
  hinted = await dragFiles([files.pptx], centre(st.pageBounds, 0.5, 0.25), async () => { shot('arrive-over-the-web-page'); return hintIn('term.html', 'terminal pane') })
  opened = await pollTermText(term, 'PowerPoint · 4 slides · in memory only', 20000)
  await sleep(1500); shot('arrive-dropped-on-the-web-page')
  check('A10 a file dropped on the web page opens in the reader instead', opened.ok, (await termText(term)).slice(0, 160))
  check('A11 the web page never saw the file: its upload box saw no drag and sent nothing',
    uploads.length === 0 && sawDrag.length === 0, `uploads: ${JSON.stringify(uploads)}; saw a drag: ${JSON.stringify(sawDrag)}`)
  check('A12 the reader side says "Drop to read" while the file is over the web page', hinted === true)
  const paneUrls = (await (await fetch(`http://127.0.0.1:${CDP_PORT}/json`)).json()).map(t => t.url)
  check('A13 no pane is showing a local file', !paneUrls.some(u => /^file:/.test(u) && !u.includes('/shell/')), paneUrls.join(' '))
  env.down()
  await sleep(1500)

  // ── 2. ./run <file>: the app is not running, then it is ──
  const runEnv = { ...process.env, DISPLAY, ELECTRON_DISABLE_SECURITY_WARNINGS: '1', WIRECOPY_SHELL_NO_SANDBOX: '1', WIRECOPY_SHELL_CDP_PORT: String(CDP_PORT), ...env.extraEnv, ...cableEnv() }
  const runScript = (args, cwd) => {
    const p = spawn(path.join(ROOT, 'run'), args, { cwd, detached: true, stdio: ['ignore', 'pipe', 'pipe'], env: runEnv })
    p.ownGroup = true
    p.said = ''
    p.stdout.on('data', d => { p.said += d }); p.stderr.on('data', d => { p.said += d })
    env.procs.push(p)
    return p
  }
  const usage = spawnSync(path.join(ROOT, 'run'), ['no-such-file.pdf'], { cwd: docs, env: runEnv })
  check('R0 ./run with something that is not a file says so and shows the usage', usage.status === 1 && /is not a file/.test(String(usage.stderr)) && /\.\/run <file>/.test(String(usage.stderr)), String(usage.stderr).slice(0, 200))

  await env.up()
  const first = runScript([path.basename(files.pdf)], docs) // a relative path, from the folder the user stands in
  let up = false
  for (let i = 0; i < 240 && !up; i++) { await sleep(1000); up = await fetch(`http://127.0.0.1:${CDP_PORT}/json`).then(r => r.ok).catch(() => false) }
  const term2 = await attach(CDP_PORT, 'term.html', 'terminal pane')
  opened = await pollTermText(term2, 'ZQXCANARY-TITLE Annual Capital Plan', 60000)
  await sleep(1500); env.activate(); shot('arrive-run-with-a-file')
  check('R1 ./run <file> starts the app straight into the document', opened.ok && (await mode(term2)).launcher === false, (await termText(term2)).slice(0, 200))

  const second = runScript([files.docx], ROOT)
  let left = false
  for (let i = 0; i < 120 && !left; i++) { await sleep(500); left = second.exitCode !== null }
  opened = await pollTermText(term2, 'Word · 1 page · in memory only', 30000)
  await sleep(1200); shot('arrive-second-launch')
  check('R2 a second ./run <file> hands the file to the running app and leaves', left && second.exitCode === 0 && opened.ok && first.exitCode === null,
    `second exit=${second.exitCode}, first still running=${first.exitCode === null}`)
  const mains = execFileSync('ps', ['-eo', 'args=']).toString().split('\n').filter(l => /\/dist\/electron shell( |$)/.test(l) && !/--type=/.test(l))
  check('R3 there is still one app, not two', mains.length === 1, `${mains.length} main process(es)`)
  check('R4 ./run never prints a file name or path', !/zqxcanary/i.test(first.said + second.said), (first.said + second.said).slice(0, 300))
  env.activate(); await sleep(300); env.key('q')
  for (let i = 0; i < 40 && first.exitCode === null; i++) await sleep(500)
  await sleep(1500)

  // ── 3. nothing about the files in any file the session wrote (logs included) ──
  const changed = changedSince(before)
  const found = scan(changed, 'ZQXCANARY')
  console.log('\n   scan after the arrivals:')
  report('arrive', changed, found.bytes)
  const logs = changed.filter(i => /\/logs\//.test(i.file)).map(i => path.basename(i.file))
  check('S7 no log or other file holds a dropped file\'s name, path, title or text', found.hits.length === 0 && logs.length > 0,
    found.hits.length ? found.hits.map(h => `${h.file} [${h.how}]`).join('; ') : `logs written this session: ${logs.join(', ')}`)
  site.close()
  env.down()
}

// ── shelf: several documents at once, the Documents screen, forget ──────────────────────
async function stageShelf () {
  console.log('\n— shelf: several documents, the Documents screen (g d), forget —')
  let { shell, term } = await boot()
  const listed = async () => (await launcherText())
  const openList = async () => { env.key('g'); await sleep(250); env.key('d'); await sleep(1800) }

  await hand(term, [files.pdf, files.docx, files.pptx])
  const first = await pollTermText(term, 'PDF · 4 pages · in memory only', 25000)
  const counted = await pollTermText(term, '3 documents open · in memory only · g d lists them', 8000)
  shot('shelf-three-dropped')
  check('H1 three files handed over together: the first is on screen and the status line counts three and names the key',
    first.ok && counted.ok, (await termText(term)).slice(-220))

  await openList()
  let list = await listed()
  shot('shelf-documents-screen')
  check('H2 g d from the reader lists the three documents, each with its kind and file name',
    /3 documents/.test(list) && /PDF · 4 pages · ZQXCANARY-FILE board memo\.pdf/.test(list) &&
    /Word · 1 page · ZQXCANARY-FILE capital plan\.docx/.test(list) && /PowerPoint · 4 slides · ZQXCANARY-FILE strategy\.pptx/.test(list), list.slice(0, 400))
  check('H3 the screen says the documents are in memory only', /In memory only — gone when you quit/.test(list), list.slice(0, 200))

  env.key('Down'); await sleep(500); env.key('Return')
  const second = await pollTermText(term, 'Word · 1 page · in memory only', 15000)
  await sleep(800); shot('shelf-second-opened')
  check('H4 Down then Enter opens the second document', second.ok && (await mode(term)).launcher === false, (await termText(term)).slice(0, 160))

  // ? on a document lists what works on it, and nothing that would store or send it
  env.key('question'); await sleep(1500)
  const help = await termText(term)
  shot('shelf-document-help')
  check('H4b ? on a document lists only its own keys and says nothing is saved',
    /read the file again/.test(help) && /In memory only: nothing is saved, logged or sent/.test(help) && !/save to reading list|open in browser|tune article layout/.test(help), help.slice(0, 300))
  env.key('Escape'); await sleep(900)

  // back out to the launcher: its footer now shows the documents key
  for (let i = 0; i < 4 && !(await mode(term)).launcher; i++) { env.key('Escape'); await sleep(1300) }
  let home = await listed()
  shot('shelf-launcher-footer')
  check('H5 on the launcher the footer shows the key and the count while documents are open', /g d\]?:?\s*3 documents/.test(home), home.slice(-260))
  await openList()
  list = await listed()
  check('H6 g d from the launcher opens the list again', /3 documents/.test(list) && /In memory only/.test(list), list.slice(0, 200))

  // forget one
  env.key('x'); await sleep(1500)
  list = await listed()
  shot('shelf-one-forgotten')
  check('H7 x forgets the selected document: two are left and the screen says nothing of it is kept',
    /2 documents/.test(list) && !/board memo\.pdf/.test(list) && /Forgotten — nothing of it is kept/.test(list), list.slice(0, 400))

  // forget the one that is on screen in the reader
  env.key('Down'); await sleep(400); env.key('Return')
  const deck = await pollTermText(term, 'PowerPoint · 4 slides · in memory only', 15000)
  await openList()
  list = await listed()
  const deckRow = list.indexOf('strategy.pptx') > list.indexOf('capital plan.docx') ? 1 : 0
  if (deckRow === 1) { env.key('Down'); await sleep(400) }
  env.key('x'); await sleep(1500)
  list = await listed()
  env.key('Escape'); await sleep(1800)
  const after = await termText(term)
  shot('shelf-forgot-the-open-one')
  check('H8 forgetting the document that was on screen takes it off the screen too',
    deck.ok && /1 document/.test(list) && !/strategy\.pptx/.test(list) && !/Strategy 2027/.test(after) && !/PowerPoint · 4 slides/.test(after), `list: ${list.slice(0, 160)} | reader: ${after.slice(0, 160)}`)

  // forget the last one: nothing left, the footer is as it was
  await openList()
  env.key('x'); await sleep(1800)
  for (let i = 0; i < 4 && !(await mode(term)).launcher; i++) { env.key('Escape'); await sleep(1300) }
  home = await listed()
  shot('shelf-none-left')
  check('H9 with the last one forgotten the launcher footer no longer shows the documents key', !/documents?\b/.test(home.slice(-200)) && /all keys/.test(home), home.slice(-260))
  await openList()
  home = await listed()
  check('H10 g d with nothing open says so in one line', /No documents open/.test(home + ' ' + await termText(term)), home.slice(-260))

  // quit and start again on the same profile: nothing comes back
  await hand(term, [files.pdf])
  check('H11 a document is open again before quitting', (await pollTermText(term, 'PDF · 4 pages · in memory only', 20000)).ok)
  env.activate(); await sleep(300); env.key('q')
  for (let i = 0; i < 40 && shell.exitCode === null; i++) await sleep(500)
  await sleep(1000)
  shell = env.launchShell({ ...cableEnv() })
  term = await attach(CDP_PORT, 'term.html', 'terminal pane')
  await sleep(6000); env.activate()
  home = await listed()
  shot('shelf-after-relaunch')
  await openList()
  const said = (await listed()) + ' ' + await termText(term)
  check('H12 after quitting and starting again nothing is listed: the footer has no documents key and g d says none are open',
    !/\d documents?/.test(home) && /No documents open/.test(said) && !/zqxcanary/i.test(home + said), `footer: ${home.slice(-200)}`)
  env.down()
}

// ── icon: the droplet and the packaged app take a file ───────────────────────────────────
async function stageIcon () {
  console.log('\n— icon: a file handed to the droplet, and to the packaged app —')
  const before = snapshot()
  const appEnv = { ...process.env, DISPLAY, ELECTRON_DISABLE_SECURITY_WARNINGS: '1', WIRECOPY_SHELL_NO_SANDBOX: '1', WIRECOPY_SHELL_CDP_PORT: String(CDP_PORT), ...env.extraEnv, ...cableEnv() }
  const cdpUp = () => fetch(`http://127.0.0.1:${CDP_PORT}/json`).then(r => r.ok).catch(() => false)
  const untilUp = async seconds => { for (let i = 0; i < seconds; i++) { if (await cdpUp()) return true; await sleep(1000) } return false }
  const untilDown = async seconds => { for (let i = 0; i < seconds; i++) { if (!(await cdpUp())) return true; await sleep(1000) } return false }
  const endApp = () => {
    // Launched by the desktop's launcher, not by this probe: find what is left and end it.
    for (const l of execFileSync('ps', ['-eo', 'pid=,args=']).toString().split('\n')) {
      const m = l.trim().match(/^(\d+) (.*)$/)
      if (m && (/\/dist\/electron shell( |$)/.test(m[2]) || /linux(-arm64)?-unpacked\//.test(m[2]))) { try { process.kill(+m[1], 'SIGTERM') } catch {} }
    }
  }

  // 1. The droplet, launched the way a desktop launches an icon a file was dropped on.
  const dropletDir = fs.mkdtempSync(path.join(base, 'droplet-'))
  const made = spawnSync('bash', [path.join(ROOT, 'scripts', 'make-droplet.sh'), dropletDir], { encoding: 'utf8' })
  const desktop = made.stdout.trim()
  const valid = spawnSync('desktop-file-validate', [desktop], { encoding: 'utf8' })
  check('I1 the droplet is made and is a well-formed desktop launcher', made.status === 0 && fs.existsSync(desktop) && valid.status === 0,
    `${path.basename(desktop)}; desktop-file-validate: ${valid.error ? 'not installed (scripts/sandbox-x-env.sh)' : (valid.stdout + valid.stderr).trim() || 'clean'}`)
  // No pipes: the app the launcher starts inherits them and keeps them open for as long as
  // it runs, and spawnSync waits for them to close — the probe would sit here for ever.
  const dropOnIcon = file => spawnSync('gio', ['launch', desktop, file], { env: appEnv, stdio: 'ignore', timeout: 60000 })

  await env.up()
  const firstDrop = dropOnIcon(files.pdf)
  const started = await untilUp(240)
  let term = started ? await attach(CDP_PORT, 'term.html', 'terminal pane') : null
  let opened = term ? await pollTermText(term, 'ZQXCANARY-TITLE Annual Capital Plan', 60000) : { ok: false }
  if (term) { await sleep(1500); env.activate(); shot('icon-droplet-first-file') }
  check('I2 a file dropped on the droplet starts the app straight into that document',
    firstDrop.status === 0 && opened.ok && /PDF · 4 pages · in memory only/.test(await termText(term)), `gio launch exit ${firstDrop.status} ${firstDrop.error || ''}`)
  const secondDrop = dropOnIcon(files.docx)
  opened = term ? await pollTermText(term, 'Word · 1 page · in memory only', 60000) : { ok: false }
  if (term) { await sleep(1200); shot('icon-droplet-second-file') }
  check('I3 a second file dropped on the droplet goes to the app already running', secondDrop.status === 0 && opened.ok)
  if (term) { env.activate(); await sleep(300); env.key('q') }
  if (!(await untilDown(25))) endApp()
  env.down(); await sleep(1500)

  // 2. The packaged app (bash shell/build-desktop.sh --dir), started with a file.
  const last = path.join(SHELL_DIR, '.last-desktop-build')
  const stage = fs.existsSync(last) ? fs.readFileSync(last, 'utf8').trim() : ''
  const unpacked = path.join(stage, 'app', 'dist', process.arch === 'arm64' ? 'linux-arm64-unpacked' : 'linux-unpacked')
  const exe = ['wirecopy-desktop', 'WireCopy', 'wirecopy'].map(n => path.join(unpacked, n)).find(f => fs.existsSync(f))
  const asar = path.join(unpacked, 'resources', 'app.asar')
  const packed = exe && fs.existsSync(asar) ? fs.readFileSync(asar) : Buffer.alloc(0)
  check('I4 the packaged app is built from this tree: it carries drop.js and takes files on its command line',
    !!exe && packed.includes('drop.js') && packed.includes('documentsInArgv') && packed.includes('registerPreloadScript'),
    exe ? unpacked : 'no packaged build: run bash shell/build-desktop.sh --dir')
  if (exe) {
    await env.up()
    const packEnv = { ...appEnv, XDG_DATA_HOME: path.join(base, 'packaged-xdg'), WIRECOPY_SHELL_USERDATA: path.join(base, 'packaged-electron') }
    const startPackaged = arg => {
      const p = spawn(exe, ['--no-sandbox', '--disable-dev-shm-usage', arg], { detached: true, stdio: 'ignore', env: packEnv })
      p.ownGroup = true
      env.procs.push(p)
      return p
    }
    const first = startPackaged(files.pdf)
    const up = await untilUp(120)
    term = up ? await attach(CDP_PORT, 'term.html', 'terminal pane') : null
    opened = term ? await pollTermText(term, 'ZQXCANARY-TITLE Annual Capital Plan', 60000) : { ok: false }
    if (term) { await sleep(1500); env.activate(); shot('icon-packaged-with-a-file') }
    check('I5 the packaged app started with a file opens straight into it', opened.ok && /PDF · 4 pages · in memory only/.test(await termText(term)))

    // A desktop hands a dropped file to an installed app as a file: address (%U).
    const second = startPackaged('file://' + encodeURI(files.pptx))
    let left = false
    for (let i = 0; i < 60 && !left; i++) { await sleep(500); left = second.exitCode !== null }
    opened = term ? await pollTermText(term, 'PowerPoint · 4 slides · in memory only', 30000) : { ok: false }
    if (term) { await sleep(1200); shot('icon-packaged-second-file') }
    check('I6 a second start with a file: address hands it to the running packaged app and leaves', left && opened.ok && first.exitCode === null, `second exit=${second.exitCode}`)

    // …and a real drag onto the packaged app's window (the drop handler shipped in the package).
    if (term) {
      const wid = env.activate()
      env.x('windowmove', wid, '0', '0'); await sleep(1200)
      const st = await paneState(term)
      const hinted = await dragFiles([files.docx], { x: st.contentBounds.x + st.termBounds.x + st.termBounds.width / 2, y: st.contentBounds.y + st.termBounds.y + st.termBounds.height / 2 },
        async () => { shot('icon-packaged-drag-over'); return hintIn('term.html', 'terminal pane') })
      opened = await pollTermText(term, 'Word · 1 page · in memory only', 20000)
      check('I7 a file dragged onto the packaged app\'s window shows the hint and opens', hinted === true && opened.ok)
      env.activate(); await sleep(300); env.key('q')
      for (let i = 0; i < 40 && first.exitCode === null; i++) await sleep(500)
    }
    env.down(); await sleep(1500)
  }

  const changed = changedSince(before)
  const found = scan(changed, 'ZQXCANARY')
  console.log('\n   scan after the icon stage:')
  report('icon', changed, found.bytes)
  check('S8 nothing of the files was written anywhere by the droplet or the packaged app', found.hits.length === 0,
    found.hits.map(h => `${h.file} [${h.how}]`).join('; '))
  console.log('      NOT run here (no Mac in this environment): a file dropped on the packaged app\'s Dock icon, and the macOS droplet applet.')
}

const run = { open: stageOpen, leaks: stageLeaks, arrive: stageArrive, shelf: stageShelf, icon: stageIcon }
try {
  for (const s of stages) {
    if (!run[s]) { check(`stage --${s} exists`, false, 'not written yet'); continue }
    await run[s]()
  }
} catch (err) {
  check('probe ran to the end', false, String(err && err.stack || err))
} finally {
  env.down()
}
console.log(`\nuser files: ${docs}\nrepo: ${ROOT}`)
process.exit(summary() ? 1 : 0)
