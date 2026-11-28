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
//
// Run from shell/: source ~/.local/bin/x-env.sh && node gates/probe-documents.mjs [stage] [--no-build]
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { Env, attach, pollTermText, sleep, buildTui, check, summary, SHELL_DIR, ROOT } from './lib.mjs'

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

const shot = name => {
  shotNo++
  const wid = env.x('search', '--name', 'Wire Copy').trim().split('\n')[0]
  env.shotWindow(`documents-${String(shotNo).padStart(2, '0')}-${name}`, wid)
}
const termText = async term => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
const mode = async term => JSON.parse(await term.eval('window.wc.state().then(s => JSON.stringify({ mode: s.mode, launcher: !!s.launcherShown, revealed: !!s.revealed }))'))
const launcherText = async () => {
  const pane = await attach(CDP_PORT, 'launcher', 'launcher pane')
  try { return (await pane.eval('document.body.innerText')).replace(/\s+/g, ' ') } finally { pane.close() }
}
// Hand files to the app exactly as the window's drop does: paths over the preload bridge.
const hand = (term, paths) => term.eval(`window.wc.openDocuments(${JSON.stringify(paths)})`)

async function boot (extraArgv = []) {
  await env.up()
  const shell = env.launchShell({}, extraArgv)
  const term = await attach(CDP_PORT, 'term.html', 'terminal pane')
  await sleep(5000)
  env.activate()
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

const run = { open: stageOpen }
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
