#!/usr/bin/env node
// workspace-ifd19 — "send to audio" as a person does it, in the real desktop shell:
// browse a site, mark two stories, press p, and KEEP BROWSING while it is narrated behind
// the page. Nothing may take the screen away; the page says, by itself, how far it is and
// when it is ready; the audio page (Shift+P) is opened on purpose and is drawn with the same
// tiles as a routine's run page.
//
//   A  p on two marked stories: the page stays, the marks clear, one line says it was sent,
//      the line about audio counts up while the selection moves and an article is opened;
//      p in the reader lines a second send up behind the first; both end "ready" unprompted
//   B  Shift+P: the audio page of a finished episode (Published · PLAY EPISODE · COPY FEED URL
//      · SHOW FILE · other sends); Enter plays; Esc returns to the page being browsed
//   C  the audio page of a send under way (stages, "keeps going", x stops it)
//   D  audio-engine has no feed: the send ends as a warning, with the cause and the fix
//   E  audio-engine is not running: the send fails, in place, with the cause and the fix
//   F  p on an open list (the old way in): the list stays on screen
//
// Stand-ins: scripts/fake_audio_engine.py (narration, paced), scripts/routine_fixture_site.py
// (the site), and a program that writes down what the app asked the computer to open.
//
//   source ~/.local/bin/x-env.sh && node shell/gates/probe-send-to-audio.mjs [--no-build]
// Stage G turns Setup's "Always confirm cost" on in this run's own settings file (never the user's).
// Environment: PROBE_DISPLAY, PROBE_CDP, FIXTURE_PORT, ENGINE_PORT, PROBE_DLL.
import fs from 'node:fs'
import path from 'node:path'
import { spawn } from 'node:child_process'
import { Env, Cdp, attach, findTarget, pollTermText, sleep, buildTui, check, summary, ROOT } from './lib.mjs'

const argv = process.argv.slice(2)
if (!argv.includes('--no-build') && !process.env.PROBE_DLL) buildTui('Release')

const FPORT = Number(process.env.FIXTURE_PORT || 8127)
const EPORT = Number(process.env.ENGINE_PORT || 8099)
const env = new Env({ display: process.env.PROBE_DISPLAY || ':96', cdpPort: Number(process.env.PROBE_CDP || 9316), screen: '1500x950x24' })
const xdg = env.extraEnv.XDG_DATA_HOME
const base = path.dirname(xdg)
const dataDir = path.join(xdg, 'WireCopy')
const appCwd = path.join(base, 'app')
const binDir = path.join(base, 'bin')
const noEngine = path.join(base, 'no-audio-engine-here')
for (const d of [dataDir, appCwd, binDir, noEngine]) fs.mkdirSync(d, { recursive: true })
console.log(`[audio] run directory ${base}`)

// The program that opens files and folders: a stand-in that writes down what it was given.
const OPENED = path.join(base, 'opened.log')
fs.writeFileSync(path.join(binDir, 'xdg-open'), `#!/bin/sh\necho "$@" >> "${OPENED}"\n`, { mode: 0o755 })
const opened = () => { try { return fs.readFileSync(OPENED, 'utf8').trim().split('\n').filter(Boolean) } catch { return [] } }

// The app starts from the run directory, so its logs never mix with <repo>/logs.
const wrapper = path.join(base, 'dotnet-here.sh')
fs.writeFileSync(wrapper, '#!/bin/sh\ncd "$WC_PROBE_CWD" || exit 1\nexec "$WC_PROBE_REAL_DOTNET" "$@"\n', { mode: 0o755 })
Object.assign(env.extraEnv, {
  WIRECOPY_SHELL_DOTNET: wrapper, WC_PROBE_CWD: appCwd, WC_PROBE_REAL_DOTNET: path.join(ROOT, 'dotnet'),
  ...(process.env.PROBE_DLL ? { WIRECOPY_SHELL_TUI_DLL: process.env.PROBE_DLL } : {}),
  AUDIO_ENGINE_URL: `http://127.0.0.1:${EPORT}`,
  AUDIO_ENGINE_HOME: noEngine, // stage E: nothing here to start
  PATH: `${binDir}:${process.env.PATH}`
})
fs.writeFileSync(path.join(dataDir, 'bookmarks.json'), JSON.stringify({
  version: 1, bookmarks: [{ name: 'Routine Fixture Gazette', url: `http://127.0.0.1:${FPORT}/` }]
}, null, 2))

const fixture = spawn('python3', [path.join(ROOT, 'scripts', 'routine_fixture_site.py'), '--port', String(FPORT), '--write-config', xdg], { stdio: 'ignore' })
const ELOG = path.join(base, 'engine.log')
let engine = null
const engineUp = async () => { try { return (await fetch(`http://127.0.0.1:${EPORT}/healthz`, { signal: AbortSignal.timeout(1500) })).status === 200 } catch { return false } }
const startEngine = async (...flags) => {
  engine = spawn('python3', [path.join(ROOT, 'scripts', 'fake_audio_engine.py'), '--port', String(EPORT), '--log', ELOG, ...flags], { stdio: 'ignore' })
  for (let i = 0; i < 40 && !(await engineUp()); i++) await sleep(250)
}
const stopEngine = async () => {
  if (engine) { engine.kill('SIGKILL'); engine = null }
  for (let i = 0; i < 40 && (await engineUp()); i++) await sleep(250)
}
await startEngine('--chunk-seconds', '10')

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
const shot = name => { try { env.shotWindow(`audio-${String(++shots).padStart(2, '0')}-${name}`, wid) } catch (e) { console.log('      shot failed:', String(e.message).split('\n')[0]) } }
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
  const paneOf = async (file, fn) => {
    try {
      const t = await findTarget(env.cdpPort, x => (x.url || '').includes(file), 4000, file)
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = JSON.parse(await c.eval(`JSON.stringify(window.${fn}())`)); c.close(); return (v && v.state) || {}
    } catch (e) { return { err: e.message } }
  }
  const tree = () => paneOf('linktree.html', '__linkTreeState')
  // Where things ARE in the link-tree pane, in its own pixels: does it scroll sideways, is the
  // footer's message on the footer's one line with its last part whole, where the header's
  // count and audio line sit.
  const paneLook = async () => {
    try {
      const t = await findTarget(env.cdpPort, x => (x.url || '').includes('linktree.html'), 4000, 'linktree.html')
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = JSON.parse(await c.eval(`JSON.stringify((() => {
        // clipped: the text laid out is wider than its box by any amount (an ellipsis shows then);
        // scrollWidth rounds to whole pixels and misses a fraction of a pixel.
        const box = e => { if (!e) return null; const b = e.getBoundingClientRect(); const r = document.createRange(); r.selectNodeContents(e); const natural = r.getBoundingClientRect().width; return { l: Math.round(b.left), r: Math.round(b.right), t: Math.round(b.top), b: Math.round(b.bottom), text: e.textContent, natural: Math.round(natural * 10) / 10, width: Math.round(b.width * 10) / 10, clipped: natural > b.width + 0.25 || e.scrollWidth > e.clientWidth } }
        const q = sel => box(document.querySelector(sel))
        const stage = document.getElementById('stage')
        return { sideways: stage.scrollWidth - stage.clientWidth, footer: q('#footer-row'), app: q('#footer-app'), head: q('.f-hint-head'), tail: q('.f-hint-tail'), masthead: q('#masthead-inner'), title: q('#pagetitle'), shown: q('.hr-shown'), audio: q('.hr-audio') }
      })())`)); c.close(); return v
    } catch (e) { return { err: e.message } }
  }
  const page = () => paneOf('launcher.html', '__launcherState')
  // Which panes the shell is SHOWING (state alone stays around after a pane is hidden).
  const showing = async () => { try { const s = await term.eval('window.__wc.state()'); return { tree: !!s.linkTreeShown, tiles: !!s.launcherShown } } catch (e) { return { err: e.message } } }
  const k = async (key, wait = 500) => { env.key(key); await sleep(wait) }
  const lit = s => (s.items || [])[s.selectedIndex] || {}
  const slots = s => (s.slots || []).filter(x => x.title)
  const tiles = s => slots(s).map(x => `${x.title}${x.hint ? ` — ${x.hint}` : ''}`).join(' | ')
  const says = s => JSON.stringify({ screen: s.screen, eyebrow: s.eyebrow, title: s.title, tagline: s.tagline, count: s.countLabel, setupHint: s.setupHint, hints: s.footerHint, err: s.err })
  const jumpTo = async title => {
    const at = slots(await page()).findIndex(x => x.title === title)
    if (at < 0) return false
    await k(String(at + 1), 700)
    return true
  }
  // Everything the page said about audio while the probe was busy elsewhere.
  const heard = { lines: new Set(), hints: new Set(), tilesShownUnasked: 0 }
  let watching = false
  let asked = false // true while the probe itself has the audio page open
  const watch = async () => {
    watching = true
    while (watching) {
      const s = await tree()
      if (s.audio) heard.lines.add(s.audio)
      if (s.footerHint) heard.hints.add(s.footerHint)
      const sh = await showing()
      if (sh.tiles && !asked) heard.tilesShownUnasked++
      await sleep(400)
    }
  }
  let watcher = null
  const untilTree = async (what, pred, ms = 60000) => {
    const t0 = Date.now()
    let s = {}
    while (Date.now() - t0 < ms) { s = await tree(); if (pred(s)) return s; await sleep(500) }
    console.log(`      (waited ${ms / 1000}s for: ${what}) audio line: ${JSON.stringify(s.audio)} footer: ${JSON.stringify(s.footerHint)}`)
    return s
  }
  const untilPage = async (what, pred, ms = 30000) => {
    const t0 = Date.now()
    let s = {}
    while (Date.now() - t0 < ms) { s = await page(); if (pred(s)) return s; await sleep(500) }
    console.log(`      (waited ${ms / 1000}s for: ${what}) page: ${says(s)} tiles: ${tiles(s)}`)
    return s
  }
  const openAudioPage = async () => { asked = true; await k('shift+p', 1500) }
  // Down can land on a section heading, where p has nothing to send: move on to a story.
  const lightAStory = async () => {
    for (let i = 0; i < 6; i++) {
      await k('Down', 500)
      const it = lit(await tree())
      if (it.url) return it
    }
    return lit(await tree())
  }
  const leaveAudioPage = async () => { await k('Escape', 1200); asked = false }

  check('launcher painted', (await pollTermText(term, 'Go to URL', 90000)).ok)
  wid = env.activate()
  await sleep(2500)

  // ═════ A. Browse, mark two stories, p, keep browsing
  console.log('\n===== A. p on two marked stories, then keep browsing')
  await k('o', 800); env.type(`http://127.0.0.1:${FPORT}/`); await k('Return', 2000)
  let t = await untilTree('the site in the link tree', s => (s.items || []).length > 3 && !s.loading, 40000)
  const siteTitle = t.title
  console.log(`[A0] page "${t.title}", ${t.totalStories} stories, lit: ${JSON.stringify(lit(t).title)}; audio line: ${JSON.stringify(t.audio ?? null)}`)
  check('A0 before anything is sent the page says nothing about audio', !t.audio, JSON.stringify(t.audio ?? null))
  watcher = watch()
  const footerText = async () => { try { const tg = await findTarget(env.cdpPort, x => (x.url || '').includes('linktree.html'), 4000, 'linktree'); const c = await Cdp.connect(tg.webSocketDebuggerUrl); const v = await c.eval("document.getElementById('footer-left').innerText"); c.close(); return v.replace(/\s+/g, ' ') } catch (e) { return 'ERR ' + e.message } }
  let footer0 = ''
  for (let i = 0; i < 20; i++) { footer0 = await footerText(); if (/\[p\]:audio/.test(footer0)) break; await sleep(500) } // a line in passing ("Live page docked") covers the keys for 3 s
  check('A0 the page\'s footer names the key: [p]:audio', /\[p\]:audio/.test(footer0), footer0)

  // Light the first story, mark it and the next one.
  for (let i = 0; i < 4 && lit(await tree()).kind !== 'link' && !lit(await tree()).url; i++) await k('Down', 500)
  const first = lit(await tree())
  await k('space', 600); await k('Down', 500)
  const second = lit(await tree())
  await k('space', 600)
  t = await tree()
  console.log(`[A1] marked: ${JSON.stringify(first.title)} and ${JSON.stringify(second.title)}; page says ${t.selectedCount} selected`)
  check('A1 two stories are marked', t.selectedCount === 2 && !!first.title && !!second.title && first.title !== second.title, `selected=${t.selectedCount}`)
  shot('A1-two-marked')

  await k('p', 1200)
  t = await tree()
  let sh = await showing()
  console.log(`[A2 just after p] showing ${JSON.stringify(sh)}; title ${JSON.stringify(t.title)}; selected ${t.selectedCount}; footer ${JSON.stringify(t.footerHint)}; audio ${JSON.stringify(t.audio)}`)
  check('A2 after p the same page is still on screen (no screen took over)', sh.tree === true && sh.tiles === false && t.title === siteTitle, JSON.stringify(sh))
  check('A2 the page says, in one line, that it was sent and that reading can go on',
    /^♫ Sent to audio: 2 stories · keep reading, Shift\+P shows it$/.test(t.footerHint || ''), JSON.stringify(t.footerHint))
  check('A2 the marks are cleared (they were sent)', t.selectedCount === 0, `selected=${t.selectedCount}`)
  check('A2 the page has a line about audio at once', /^♫ /.test(t.audio || '') && / · Shift\+P$/.test(t.audio || ''), JSON.stringify(t.audio))
  shot('A2-sent-still-browsing')

  // Keep browsing: the selection moves while it is narrated.
  const before = (await tree()).selectedIndex
  await k('Down', 500); await k('Down', 500)
  t = await tree()
  check('A3 the selection still moves while it is narrated', t.selectedIndex !== before && /^♫ /.test(t.audio || ''), `index ${before} -> ${t.selectedIndex}; audio ${JSON.stringify(t.audio)}`)
  t = await untilTree('the line to say "narrating N%"', s => /narrating \d+%/.test(s.audio || ''), 40000)
  console.log(`[A3 while browsing] audio line: ${JSON.stringify(t.audio)}`)
  shot('A3-narrating-while-browsing')

  // Open the story that is lit: its page (no stories of its own) carries the same line.
  const opening = lit(await tree()).title
  await k('Return', 500)
  t = await untilTree('the article\'s page', s => s.title && s.title !== siteTitle && !s.loading, 25000)
  sh = await showing()
  console.log(`[A4 the article] page ${JSON.stringify(t.title)} (${t.totalStories} stories on it); showing ${JSON.stringify(sh)}; audio line ${JSON.stringify(t.audio)}`)
  check('A4 an article opens while it is narrated, and its page carries the same line', sh.tiles === false && t.title !== siteTitle && /^♫ .* · Shift\+P$/.test(t.audio || ''), `${t.title} / ${JSON.stringify(t.audio)}`)
  shot('A4-article-while-narrating')

  // p on the article's page: this article lines up behind the first send.
  await k('p', 1500)
  t = await tree()
  console.log(`[A5 p on the article] footer ${JSON.stringify(t.footerHint)}; audio line ${JSON.stringify(t.audio)}`)
  check('A5 p on an article sends that article and says it waits behind the first',
    /^♫ Sent to audio: .+ · 1 ahead of it · keep reading, Shift\+P shows it$/.test(t.footerHint || '') && (t.footerHint || '').includes(String(opening).slice(0, 20)), JSON.stringify(t.footerHint))
  check('A5 the line now counts it in line', /^♫ .+ · 1 in line · Shift\+P$/.test(t.audio || ''), JSON.stringify(t.audio))
  // The same page as a person sees it (a long title, a long message): nothing runs off the pane.
  const lk = await paneLook()
  console.log(`[A5 where things are] ${JSON.stringify(lk)}`)
  check('A5 a long message does not make the page scroll sideways', lk.sideways <= 0, `the page is ${lk.sideways}px wider than its pane`)
  check('A5 the message is on the footer\'s one line, and its last part ("Shift+P shows it") is whole',
    !!(lk.app && lk.head && lk.tail && lk.footer) && Math.abs(lk.head.t - lk.app.t) <= 6 && !lk.tail.clipped && /Shift\+P shows it$/.test(lk.tail.text) && lk.tail.r <= lk.footer.r + 1
      && /^♫ Sent to audio: /.test(lk.head.text),
    JSON.stringify({ app: lk.app, head: lk.head, tail: lk.tail, footer: lk.footer }))
  check('A5 under a long title the count and the audio line share one row, edge to edge',
    !!(lk.shown && lk.audio && lk.masthead && lk.title) && lk.audio.t >= lk.title.b - 2 && Math.abs(lk.shown.t - lk.audio.t) <= 8
      && Math.abs(lk.shown.l - lk.masthead.l) <= 4 && Math.abs(lk.audio.r - lk.masthead.r) <= 4 && !lk.audio.clipped,
    JSON.stringify({ title: lk.title, shown: lk.shown, audio: lk.audio, masthead: lk.masthead }))
  shot('A5-second-send-in-line')

  // The reader (drawn in the terminal, about 60 columns beside the live page) carries the
  // line in its status bar; p there answers in that bar too.
  await k('v', 2500)
  const lastRows = async () => (await term.eval('window.__termText()').catch(() => '')).split('\n').map(r => r.replace(/\s+$/, '')).filter(Boolean).slice(-1)[0] || ''
  let bar = await lastRows()
  sh = await showing()
  console.log(`[A5 in the reader] showing ${JSON.stringify(sh)}; its status bar: ${JSON.stringify(bar)}`)
  check('A5 the reader\'s status bar carries the line about audio', sh.tree === false && /♫ (narrating|collecting|putting together|publishing|getting ready|waiting|starting)/.test(bar), bar)
  shot('A5-reader-while-narrating')
  await k('p', 1200)
  bar = await lastRows()
  console.log(`[A5 p in the reader] its status bar: ${JSON.stringify(bar)}`)
  check('A5 p in the reader answers in the reader (this article is already in line)', /♫ already (in line|narrating)|is already (in line|being narrated)/.test(bar), bar)
  shot('A5-p-in-the-reader')
  let tt = ''
  if (argv.includes('--reader-only')) throw new Error('stopped after the reader step, as asked')
  for (let i = 0; i < 4; i++) {
    const s0 = await tree(); const sh0 = await showing()
    if (sh0.tree && s0.title === siteTitle) break
    await k('Escape', 1500)
  }

  // Back to the site; both end without anything being opened.
  t = await untilTree('both sends to be ready', s => /2 episodes ready · Shift\+P$/.test(s.audio || ''), 120000)
  sh = await showing()
  console.log(`[A6 both ended] audio line: ${JSON.stringify(t.audio)}; showing ${JSON.stringify(sh)}`)
  console.log(`[A6 lines the page showed] ${[...heard.lines].join('  ||  ')}`)
  console.log(`[A6 footer lines] ${[...heard.hints].join('  ||  ')}`)
  const percents = new Set([...heard.lines].map(l => (l.match(/narrating (\d+)%/) || [])[1]).filter(Boolean))
  check('A6 the line counted up while browsing (several different percents were shown)', percents.size >= 2, `percents seen: ${[...percents].join(', ')}`)
  check('A6 it ends "ready" by itself, on the page being browsed', /^♫ 2 episodes ready · Shift\+P$/.test(t.audio || '') && sh.tree === true && sh.tiles === false, JSON.stringify(t.audio))
  check('A6 the page said so in passing when one ended', [...heard.hints].some(h => /^♫ Audio ready: .+ · Shift\+P opens it$/.test(h)), [...heard.hints].filter(h => /Audio/.test(h)).join(' || '))
  check('A6 no screen ever took over by itself', heard.tilesShownUnasked === 0, `tile page seen unasked ${heard.tilesShownUnasked} time(s)`)
  check('A6 the old screen is gone from the log and the terminal', !/Generating Podcast/.test(await termText()), 'terminal still says "Generating Podcast"')
  shot('A6-ready')

  // ═════ B. The audio page of a finished episode
  console.log('\n===== B. Shift+P: the audio page')
  await openAudioPage()
  let p = await untilPage('the audio page', s => s.screen === 'audio' && /Published/.test(s.title || ''), 15000)
  sh = await showing()
  console.log(`[B1] showing ${JSON.stringify(sh)}; page ${says(p)}`)
  console.log(`[B1 tiles] ${tiles(p)}`)
  check('B1 Shift+P opens a tile page (the routine-run design), titled by what happened', sh.tiles === true && p.screen === 'audio' && p.title === 'Published', says(p))
  check('B1 its tiles: PLAY EPISODE, COPY FEED URL, SHOW FILE and the other send',
    ['PLAY EPISODE', 'COPY FEED URL', 'SHOW FILE'].every(x => slots(p).some(s => s.title === x)) && slots(p).some(s => /✓ published · /.test(s.hint || '')), tiles(p))
  check('B1 the tagline says what was made', /1 story · .* of audio · took /.test(p.tagline || '') || /2 stories · .* of audio · took /.test(p.tagline || '') || /stor(y|ies) · took /.test(p.tagline || ''), p.tagline)
  shot('B1-audio-page-published')

  const n0 = opened().length
  await jumpTo('PLAY EPISODE'); await k('Return', 1500)
  p = await page()
  const played = opened().slice(n0)
  const file = played[0] || ''
  const size = file && fs.existsSync(file) ? fs.statSync(file).size : -1
  console.log(`[B2 Enter on PLAY EPISODE] asked the computer to open: ${JSON.stringify(played)} (${size} bytes); page line: ${JSON.stringify(p.setupHint)}`)
  check('B2 Enter on PLAY EPISODE opens the episode file, which exists', played.length === 1 && /\.m4a$/.test(file) && size > 0, `${file} ${size}`)

  // The other send: Enter on its tile shows it; Esc comes back; Esc again leaves.
  const otherAt = slots(p).findIndex(s => /✓ published · /.test(s.hint || ''))
  let p2 = p
  if (otherAt >= 0) { await k(String(otherAt + 1), 700); await k('Return', 1500); p2 = await page() }
  console.log(`[B3 the other send] ${says(p2)}`)
  check('B3 Enter on the other send shows that episode', otherAt >= 0 && p2.screen === 'audio' && p2.title === 'Published' && p2.eyebrow !== p.eyebrow, `${p.eyebrow} -> ${p2.eyebrow}`)
  if (p2.eyebrow !== p.eyebrow) await k('Escape', 1200) // back from the other send to the page's own choice
  await leaveAudioPage()
  sh = await showing()
  t = await tree()
  console.log(`[B4 after Esc] showing ${JSON.stringify(sh)}; page "${t.title}"; audio line ${JSON.stringify(t.audio ?? null)}`)
  check('B4 Esc returns to the page that was being browsed', sh.tree === true && sh.tiles === false && t.title === siteTitle, JSON.stringify(sh))
  check('B4 once looked at, "ready" no longer needs pointing at', !t.audio, JSON.stringify(t.audio ?? null))

  // ═════ C. The audio page of a send under way
  console.log('\n===== C. the audio page while it is narrated')
  heard.lines.clear(); heard.hints.clear()
  console.log(`[C0] lit: ${JSON.stringify((await lightAStory()).title)}`)
  await k('p', 1500)
  await openAudioPage()
  p = await untilPage('a live audio page', s => s.screen === 'audio' && /…$/.test(s.title || ''), 15000)
  const liveSeen = new Set()
  for (let i = 0; i < 14; i++) { const s = await page(); if (s.title) liveSeen.add(`${s.title} [${s.countLabel || ''}]`); if (/Narrating/.test(s.title || '')) { p = s; break } await sleep(500) }
  console.log(`[C1] page ${says(p)}`)
  console.log(`[C1 tiles] ${tiles(p)}`)
  console.log(`[C1 titles seen] ${[...liveSeen].join('  ||  ')}`)
  check('C1 the page of a send under way says it keeps going while you read', /^Keeps going while you read · 1 story · /.test(p.tagline || ''), p.tagline)
  check('C1 it shows the stages as tiles: STORY, NARRATE, PUBLISH', ['STORY', 'NARRATE', 'PUBLISH'].every(x => slots(p).some(s => s.title === x)), tiles(p))
  check('C1 its keys: x stops it, Esc goes back and it keeps going', /x.*stop it/.test(JSON.stringify(p.hints || p.footerHint || '')) && /back, it keeps going/.test(JSON.stringify(p.hints || p.footerHint || '')), JSON.stringify(p.hints || p.footerHint))
  shot('C1-audio-page-under-way')
  await k('x', 900)
  const asking = await page()
  console.log(`[C2 x] ${JSON.stringify(asking.promptLine || null)}`)
  check('C2 x asks before stopping', /Stop narrating this\?/.test(JSON.stringify(asking.promptLine || '')), JSON.stringify(asking.promptLine))
  await k('y', 1500)
  p = await untilPage('the stopped page', s => s.title === 'Stopped', 20000)
  console.log(`[C2 y] ${says(p)}; tiles: ${tiles(p)}`)
  check('C2 y stops it: the page says Stopped and offers SEND AGAIN', p.title === 'Stopped' && slots(p).some(s => s.title === 'SEND AGAIN'), says(p))
  shot('C2-stopped')
  await leaveAudioPage()

  // ═════ D. audio-engine has no podcast feed: saved, not published
  console.log('\n===== D. audio-engine has no podcast feed')
  await stopEngine(); await startEngine('--chunk-seconds', '2', '--no-default-feed')
  heard.lines.clear(); heard.hints.clear()
  console.log(`[D0] lit: ${JSON.stringify((await lightAStory()).title)}`)
  await k('p', 1500)
  t = await untilTree('the warning line', s => /^⚠ audio saved, not published · Shift\+P$/.test(s.audio || ''), 60000)
  for (let i = 0; i < 12 && ![...heard.hints].some(h => /^⚠ Audio saved/.test(h)); i++) await sleep(500) // said on the app's next tick
  console.log(`[D1] audio line: ${JSON.stringify(t.audio)}; footer lines: ${[...heard.hints].join(' || ')}`)
  check('D1 a send that was saved and not published ends as a warning on the page', /^⚠ audio saved, not published · Shift\+P$/.test(t.audio || ''), JSON.stringify(t.audio))
  check('D1 and the page said so in passing', [...heard.hints].some(h => /^⚠ Audio saved, not published: .+ · Shift\+P says why$/.test(h)), [...heard.hints].join(' || '))
  shot('D1-warning-on-the-page')
  await openAudioPage()
  p = await untilPage('the not-published page', s => s.screen === 'audio' && /not published/.test(s.title || ''), 15000)
  console.log(`[D2] ${says(p)}; tiles: ${tiles(p)}`)
  check('D2 its page: "Saved, not published", the cause, and SET UP PUBLISHING',
    p.title === 'Saved, not published' && /not published: .+/.test(p.tagline || '') && slots(p).some(s => s.title === 'SET UP PUBLISHING') && slots(p).some(s => s.title === 'PLAY EPISODE'), `${says(p)} ${tiles(p)}`)
  shot('D2-saved-not-published')
  await leaveAudioPage()

  // ═════ E. audio-engine is not running: no episode, said in place
  console.log('\n===== E. audio-engine is not running')
  await stopEngine()
  heard.lines.clear(); heard.hints.clear()
  console.log(`[E0] lit: ${JSON.stringify((await lightAStory()).title)}`)
  await k('p', 1500)
  t = await untilTree('the failure line', s => /^✗ audio failed · Shift\+P$/.test(s.audio || ''), 150000)
  sh = await showing()
  console.log(`[E1] audio line: ${JSON.stringify(t.audio)}; showing ${JSON.stringify(sh)}; footer lines: ${[...heard.hints].join(' || ')}`)
  check('E1 a send that made no episode says so on the page, and nothing took the screen', /^✗ audio failed · Shift\+P$/.test(t.audio || '') && sh.tree === true && sh.tiles === false, JSON.stringify(t.audio))
  shot('E1-failed-on-the-page')
  await openAudioPage()
  p = await untilPage('the failed page', s => s.screen === 'audio' && /narrate|No episode/.test(s.title || ''), 15000)
  console.log(`[E2] ${says(p)}; tiles: ${tiles(p)}`)
  check('E2 its page says audio-engine could not narrate, why, and offers the fix and SEND AGAIN',
    p.title === 'Couldn’t narrate' && /audio-engine/.test(`${p.tagline} ${p.setupHint}`) && slots(p).some(s => s.title === 'SEND AGAIN'), `${says(p)} ${tiles(p)}`)
  shot('E2-could-not-narrate')
  await leaveAudioPage()

  // ═════ F. p on an open list
  console.log('\n===== F. p on an open list')
  await startEngine('--chunk-seconds', '3')
  console.log(`[F0] lit: ${JSON.stringify((await lightAStory()).title)}`)
  await k('s', 2500)
  const saved = /Saved to Reading List: /.test(appLog())
  await k('Escape', 1500); await k('Escape', 1500)
  await k('2', 600); await k('Return', 2500)
  const listBefore = await termText()
  await k('p', 1800)
  tt = await termText()
  sh = await showing()
  console.log(`[F1 saved a story: ${saved}] list before p: ${listBefore.slice(0, 160)}`)
  console.log(`[F1 after p] ${tt.slice(0, 400)}`)
  const listBar = (await term.eval('window.__termText()').catch(() => '')).split('\n').map(r => r.replace(/\s+$/, '')).filter(Boolean).slice(-1)[0] || ''
  console.log(`[F1 the list's status bar] ${JSON.stringify(listBar)}`)
  check('F1 p on a list leaves the list on screen: its button says it is being narrated and that reading can go on',
    saved && /Reading List \(1 item\)/.test(tt) && /GENERATING\.\.\./.test(tt) && /Keep reading — it is narrated behind the page\. Shift\+P shows it\./.test(tt) && !/Generating Podcast/.test(tt), tt.slice(0, 300))
  check('F1 and the list\'s status bar carries the line about audio', /♫ (sent to audio|Sent to audio|narrating|collecting|getting ready|starting|putting together|publishing)/.test(listBar), listBar)
  shot('F1-list-sent')
  // "♫ Audio ready: Reading List · Shift+P opens it" in passing, then "♫ audio ready · Shift+P".
  let doneTxt = ''
  for (const t0 = Date.now(); Date.now() - t0 < 90000; await sleep(500)) { doneTxt = await termText(); if (/audio ready/i.test(doneTxt)) break }
  check('F2 and the list view says when it is ready', /audio ready/i.test(doneTxt), doneTxt.slice(-200))
  const readyBar = (await term.eval('window.__termText()').catch(() => '')).split('\n').map(r => r.replace(/\s+$/, '')).filter(Boolean).slice(-1)[0] || ''
  console.log(`[F2 the list's status bar] ${JSON.stringify(readyBar)}`)
  check('F2 its status bar says so once, with the key that opens it', (readyBar.match(/audio ready/gi) || []).length === 1 && /Shift\+P/.test(readyBar), readyBar)
  shot('F2-list-ready')

  // ═════ G. The cost question: Setup → Always confirm cost on, then p on a story asks in one
  // line on the page; any other key keeps it back, y sends it.
  console.log('\n===== G. the cost question')
  for (let i = 0; i < 4 && !/Go to URL/.test(await termText()); i++) await k('Escape', 1500)
  await k('o', 800); env.type(`http://127.0.0.1:${FPORT}/`); await k('Return', 2000)
  t = await untilTree('the site again', s => s.title === siteTitle && (s.items || []).length > 3 && !s.loading, 40000)
  await k('colon', 600); env.type('config'); await k('Return', 2500)
  const rows = async () => (await term.eval('window.__termText()').catch(() => '')).split('\n')
  const costRow = async () => (await rows()).find(r => /Always confirm cost/.test(r)) || ''
  let row = await costRow()
  for (let i = 0; i < 30 && row && !row.includes('▌'); i++) { await k('Down', 350); row = await costRow() }
  console.log(`[G0 Setup] the row: ${JSON.stringify(row.trim())}`)
  const wasOn = /\bon\b/.test(row.replace(/Always confirm cost/, ''))
  if (row.includes('▌') && !wasOn) { await k('Return', 1500); row = await costRow() }
  console.log(`[G0 after Enter] the row: ${JSON.stringify(row.trim())}`)
  check('G0 Setup turns "Always confirm cost" on, and its words fit what now happens', row.includes('▌') && /\bon\b/.test(row.replace(/Always confirm cost/, '')) && /p asks about the cost/.test((await rows()).join(' ')), row.trim())
  for (let i = 0; i < 4; i++) { const sh0 = await showing(); if (sh0.tree && (await tree()).title === siteTitle) break; await k('Escape', 1500) }
  const sentBefore = (appLog().match(/Sent to audio: '/g) || []).length
  const story = await lightAStory()
  await k('p', 600)
  t = await untilTree('the cost question', s => /y sends it, any other key doesn't$/.test(s.footerHint || ''), 20000)
  sh = await showing()
  console.log(`[G1 p with the setting on] lit ${JSON.stringify(story.title)}; footer ${JSON.stringify(t.footerHint)}; showing ${JSON.stringify(sh)}`)
  const gl = await paneLook()
  check('G1 the key to press is in sight: the footer ends "y sends it, any other key doesn\'t", whole',
    !!(gl.tail && gl.footer) && / · y sends it, any other key doesn't$/.test(gl.tail.text) && !gl.tail.clipped && gl.tail.r <= gl.footer.r + 1 && gl.sideways <= 0, JSON.stringify({ head: gl.head, tail: gl.tail }))
  check('G1 p asks about the cost in one line on the page itself (no screen of its own)',
    /^Send 1 article · .+ · y sends it, any other key doesn't$/.test(t.footerHint || '') && sh.tree === true && sh.tiles === false && t.title === siteTitle, JSON.stringify(t.footerHint))
  shot('G1-cost-question-on-the-page')
  await k('n', 1500)
  t = await tree()
  const sentAfterNo = (appLog().match(/Sent to audio: '/g) || []).length
  console.log(`[G2 n] footer ${JSON.stringify(t.footerHint)}; sends logged ${sentBefore} -> ${sentAfterNo}`)
  check('G2 any other key keeps it back, and says so', t.footerHint === 'Not sent to audio' && sentAfterNo === sentBefore, `${JSON.stringify(t.footerHint)}; sends ${sentBefore} -> ${sentAfterNo}`)
  await k('p', 600)
  t = await untilTree('the cost question again', s => /y sends it, any other key doesn't$/.test(s.footerHint || ''), 20000)
  await k('y', 1500)
  t = await untilTree('the send after y', s => /^♫ Sent to audio: /.test(s.footerHint || ''), 8000)
  const sentAfterYes = appLog().split('\n').filter(l => /Sent to audio: '/.test(l))
  console.log(`[G3 y] footer ${JSON.stringify(t.footerHint)}; audio line ${JSON.stringify(t.audio)}; last send logged: ${(sentAfterYes.slice(-1)[0] || '').slice(-120)}`)
  check('G3 y sends it: the page says so, the send is that story, and the page stays',
    /^♫ Sent to audio: /.test(t.footerHint || '') && sentAfterYes.length === sentBefore + 1 && sentAfterYes.slice(-1)[0].includes(String(story.title).slice(0, 20)) && t.title === siteTitle,
    `${JSON.stringify(t.footerHint)} / ${(sentAfterYes.slice(-1)[0] || '').slice(-120)}`)
  shot('G3-sent-after-yes')

  watching = false
  if (watcher) await watcher
  const log = appLog()
  console.log('\n[app log, audio lines]')
  for (const l of log.split('\n').filter(l => /Sent to audio|Audio ready|Audio send|will be saved on this computer and NOT published/.test(l)).slice(-16)) console.log('   ' + l.slice(0, 220))
} catch (e) {
  console.log('PROBE ERROR: ' + (e.stack || e.message))
  check('probe ran to the end', false, e.message)
} finally {
  finishing = true
  try { await env.down() } catch {}
  try { fixture.kill('SIGKILL') } catch {}
  await stopEngine().catch(() => {})
}
process.exit(summary() ? 1 : 0)
