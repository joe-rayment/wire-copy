// Walks the real app through its screens and PRINTS what each one drew: which pane is up,
// its screen, how many rows, their heights, whether any row is cut or anything scrolls, and
// what the pane measured on itself (theme/pane-metrics.js). A screenshot of every screen goes
// to gates/out/<prefix>-<name>.png. It asserts nothing: read the output and the pictures.
//
// Run:  source ~/.local/bin/x-env.sh && node shell/gates/probe-screens.mjs [case ...] [--no-build] [--prefix name]
//   (no ~/.local/bin/x-env.sh after a container reset? bash scripts/sandbox-x-env.sh)
//
//   launcher   the launcher, its bar, ':' prompt, help, settings, extension, add bookmark, mail,
//              documents, audio, logs, the empty reading list
//   routines   routines home, naming one, add a site, the routine page, its help, schedule
//   reading-list  the empty reading list, then four stories saved from a site: the collections,
//              the list itself, moving, reordering, removing, the podcast row, opening a story
//              and coming back, the set-up rows, and the question before clearing
//   stories    a site's story list, help, search, saving three, the reader, audio, layout wizard,
//              then the reading list holding the three
//   theme      one variable, every screen: sets ONE theme variable on <html> in both panes while
//              the app runs (PROBE_VAR, default --tr-type-headline=21px), as editing
//              theme/tokens.css would, and prints the type and the row counts before and after
//              on the launcher, a tile screen and a story list: the rows have to follow from
//              what the pane reports, with nothing cut
//   (no case = launcher routines stories)
//
// The app runs headed under Xvfb at 1360x900 with 19 sites and a local 20-story site.
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import path from 'node:path'
import { Env, attach, pollTermText, sleep, buildTui, findTarget, Cdp, OUT } from './lib.mjs'

const argv = process.argv.slice(2)
const PREFIX = argv.includes('--prefix') ? argv[argv.indexOf('--prefix') + 1] : 'screens'
const CASES = argv.filter((a, i) => !a.startsWith('--') && argv[i - 1] !== '--prefix')

if (!argv.includes('--no-build')) buildTui('Release')
const [W, H] = (process.env.PROBE_WINDOW || '1360x900').split('x').map(Number)

const SITES = [['Daily Gazette', 'http://127.0.0.1:8177/'], ['BBC News', 'https://www.bbc.com/news'], ['NPR', 'https://text.npr.org'], ['The Guardian', 'https://www.theguardian.com'],
  ['Reuters', 'https://www.reuters.com'], ['Ars Technica', 'https://arstechnica.com'], ['Hacker News', 'https://news.ycombinator.com'],
  ['Financial Times', 'https://www.ft.com'], ['Techmeme', 'https://www.techmeme.com'], ['The Verge', 'https://www.theverge.com'],
  ['The Atlantic', 'https://www.theatlantic.com'], ['Nature', 'https://www.nature.com'], ['The Economist', 'https://www.economist.com'],
  ['Bloomberg', 'https://www.bloomberg.com'], ['Associated Press', 'https://apnews.com'], ['Maclean\'s', 'https://macleans.ca'],
  ['The Globe and Mail', 'https://www.theglobeandmail.com'], ['Wired', 'https://www.wired.com'], ['Quanta Magazine', 'https://www.quantamagazine.org']]
const HEADS = {
  'Top stories': [['Central bank holds rates steady as inflation cools for a third straight month', 'Maya Okafor'], ['Port strike ends after eleven days', 'Daniel Reyes'],
    ['Wildfire season arrives early across the northern forests, and crews say they are already stretched thin', 'Ingrid Solheim'], ['Parliament passes housing bill on a narrow vote', 'Tomás Herrera'],
    ['What the new transit map means for commuters east of the river', 'Priya Natarajan'], ['Ferry operator orders four electric vessels', 'Callum Fraser'],
    ['School boards weigh a four-day week as teacher shortages deepen', 'Aisha Rahman'], ['Storm leaves 40,000 without power', 'Lena Fischer']],
  'World': [['Ceasefire talks resume in Geneva with both delegations present for the first time since spring', 'Hana Suzuki'], ['Drought empties a reservoir that supplies three cities', 'Omar Haddad'],
    ['Election commission certifies result after recount', 'Chiara Bianchi'], ['Record monsoon floods the delta', 'Arjun Mehta'],
    ['Border crossing reopens to freight after six weeks', 'Katya Morozova'], ['Summit ends without a joint statement', 'Pierre Lambert']],
  'Science': [['A telescope catches the earliest galaxy yet seen, and it is brighter than the models allow', 'Noor Siddiqui'], ['New battery chemistry survives 10,000 cycles', 'Erik Lindqvist'],
    ['Why sea otters are returning to the outer coast', 'Grace Whitfield'], ['Gene therapy trial restores hearing in five children', 'Samuel Adeyemi'],
    ['Mathematicians settle a 60-year-old packing problem', 'Yuki Tanaka'], ['The quiet comeback of the night train', 'Mateo Alvarez']]
}
let n = 0
const page = `<!doctype html><meta charset="utf-8"><title>The Daily Gazette</title><body><h1>The Daily Gazette</h1>` +
  Object.entries(HEADS).map(([sec, list]) => `<section><h2>${sec}</h2><ul>` + list.map(([t, by]) =>
    `<li><a href="/a${++n}.html">${t}</a> <span class="byline">${by}</span> <time datetime="2026-12-12T08:00:00Z">Dec 12</time></li>`).join('\n') + `</ul></section>`).join('\n')
const FPORT = 8177
const fixture = http.createServer((req, res) => {
  res.setHeader('content-type', 'text/html; charset=utf-8')
  res.end(/^\/a\d+/.test(req.url) ? `<!doctype html><title>Story</title><article><h1>Story</h1>${'<p>Body copy for the reader. </p>'.repeat(30)}</article>` : page)
})
await new Promise(r => fixture.listen(FPORT, '127.0.0.1', r))

async function boot (port, name) {
  const env = new Env({ display: ':96', cdpPort: port, screen: '1700x1100x24' })
  if (process.env.XVFB_PRELOAD) {
    env.up = async function () {
      this.xvfb = spawn('Xvfb', [this.display, '-screen', '0', this.screen, '-xkbdir', process.env.XVFB_XKBDIR], { stdio: 'ignore', env: { ...process.env, LD_PRELOAD: process.env.XVFB_PRELOAD } })
      this.procs.push(this.xvfb); await sleep(1200)
      this.wm = spawn('openbox', [], { stdio: 'ignore', env: { ...process.env, DISPLAY: this.display } })
      this.procs.push(this.wm); await sleep(700)
    }
  }
  const data = path.join(env.extraEnv.XDG_DATA_HOME, 'WireCopy'); fs.mkdirSync(data, { recursive: true })
  fs.writeFileSync(path.join(data, 'bookmarks.json'), JSON.stringify({ version: 1, bookmarks: SITES.map(([name, url]) => ({ name, url })) }))
  fs.writeFileSync(path.join(env.extraEnv.WIRECOPY_SHELL_USERDATA, 'window-bounds.json'), JSON.stringify({ x: 0, y: 0, width: W, height: H }))
  env.shot = n => { const wid = env.x('search', '--name', 'Wire Copy').trim().split('\n')[0]; env.shotWindow(`${name}-${n}`, wid) }
  await env.up(); env.launchShell()
  const term = await attach(port, 'term.html', 'terminal pane')
  await sleep(6000); env.activate()
  const lt0 = await findTarget(port, t => t.url.includes('launcher.html'), 20000, 'launcher pane')
  const la = await Cdp.connect(lt0.webSocketDebuggerUrl)
  for (let i = 0; i < 40 && !(await la.eval('!!window.__launcherReady').catch(() => false)); i++) await sleep(250)
  return { env, term, la, port }
}
// what the user is looking at: which pane is up, its screen, the selected title, and whether anything clips
const PANE = `(() => { const d = document.documentElement; const g = document.querySelector('#grid');
  const rows = [...document.querySelectorAll('#grid .card:not(.empty):not(.pair), #grid .half')];
  const hs = [...new Set(rows.map(c => Math.round(c.getBoundingClientRect().height)))];
  const clipped = rows.filter(c => c.scrollHeight > c.clientHeight + 1).length;
  const sel = document.querySelector('#grid .selected .card-title');
  const title = (document.querySelector('#apptitle') || document.querySelector('#pagetitle') || {}).textContent;
  return JSON.stringify({ screen: d.dataset.screen || null, mode: d.dataset.mode, title: (title || '').slice(0, 40), rows: rows.length, heights: hs.join('/'), clipped,
    gridScrolls: g ? g.scrollHeight > g.clientHeight + 1 : null, pageScrolls: document.querySelector('#stage').scrollHeight > document.querySelector('#stage').clientHeight + 1,
    selected: sel ? sel.textContent.trim().slice(0, 40) : null,
    foot: ((document.querySelector('#footer-left') || {}).textContent || '').slice(0, 90) || undefined,
    sub: ((document.querySelector('#grid .selected .card-url') || {}).textContent || '').slice(0, 60) || undefined,
    asks: (document.querySelector('#footer.prompting #promptline') || {}).textContent || undefined,
    status: ((document.querySelector('.hr-status') || {}).textContent || '').slice(0, 80) || undefined,
    box: (b => b ? [b.querySelector('.chooser-title'), b.querySelector('.chooser-prompt'), b.querySelector('.chooser-row.selected')].map(e => e ? e.textContent.slice(0, 50) : '').join(' | ') + ' | ' + b.querySelectorAll('.chooser-row').length + ' options' : undefined)(document.querySelector('#chooser')) }) })()`
async function panes (a) {
  const st = await a.term.eval('window.__wc && window.__wc.state ? window.__wc.state() : null').catch(() => null)
  const out = { launcherShown: st && st.launcherShown, linkTreeShown: st && st.linkTreeShown }
  try { out.launcher = JSON.parse(await a.la.eval(PANE)) } catch (e) { out.launcher = String(e.message).slice(0, 60) }
  try {
    if (!a.lt) { const t = await findTarget(a.port, t => t.url.includes('linktree.html'), 3000, 'link-tree pane'); a.lt = await Cdp.connect(t.webSocketDebuggerUrl) }
    out.linktree = JSON.parse(await a.lt.eval(PANE))
  } catch (e) { out.linktree = String(e.message).slice(0, 60) }
  return out
}
// a step is ['name', key|'type:text'|number(ms wait), ...]; a screenshot and the pane facts follow each step
async function tour (a, steps, log = console.log) {
  for (const [name, ...acts] of steps) {
    for (const act of acts) {
      if (typeof act === 'number') await sleep(act)
      else if (act.startsWith('type:')) { a.env.type(act.slice(5)); await sleep(300) } else { a.env.key(act); await sleep(450) }
    }
    await sleep(900)
    if (name.startsWith('-')) continue
    const p = await panes(a)
    const shown = p.linkTreeShown ? 'linktree' : (p.launcherShown ? 'launcher' : 'terminal')
    log(`${name}: shows=${shown} ` + JSON.stringify(shown === 'linktree' ? p.linktree : shown === 'launcher' ? p.launcher : {}))
    if (shown !== 'terminal') log(`      metrics ${await (shown === 'linktree' ? a.lt : a.la).eval('JSON.stringify(window.__metrics && window.__metrics())').catch(() => null)}`)
    a.env.shot(name)
  }
}

const T = s => 'type:' + s
const facts = async (a, label) => {
  const p = await panes(a)
  const shown = p.linkTreeShown ? 'linktree' : (p.launcherShown ? 'launcher' : 'terminal')
  const pane = shown === 'linktree' ? a.lt : a.la
  const m = shown === 'terminal' ? null : await pane.eval('JSON.stringify(window.__metrics && window.__metrics())').catch(() => null)
  console.log(`${label}: ${shown} ${JSON.stringify(shown === 'linktree' ? p.linktree : p.launcher)}\n      metrics ${m}`)
}
const keys = async (a, ...acts) => { for (const act of acts) { if (typeof act === 'number') await sleep(act); else if (act.startsWith('type:')) { a.env.type(act.slice(5)); await sleep(300) } else { a.env.key(act); await sleep(450) } } await sleep(900) }
const taller = (pane, css) => pane.eval(`(() => { const s = document.createElement('style'); s.id = 'probe-css'; s.textContent = ${JSON.stringify(css)}; document.head.appendChild(s); document.documentElement.style.setProperty('--probe', String(Date.now())); return 1 })()`)
const undo = pane => pane.eval(`(() => { const s = document.getElementById('probe-css'); if (s) s.remove(); document.documentElement.style.setProperty('--probe', String(Date.now())); return 1 })()`)

const TOURS = {
  // Ctrl+P: the theme, on a pane, on the story list and in the reader (terminal text).
  themes: [
    ['theme-phosphor-launcher'],
    ['theme-amber-launcher', 'ctrl+p', 1200],
    ['-', T('1'), 'Return', 6000],
    ['theme-amber-stories'],
    ['theme-amber-reader', 'Tab', 2500],
    ['theme-dracula-reader', 'ctrl+p', 1200],
    ['theme-dracula-stories', 'Tab', 2000],
    ['theme-light-stories', 'ctrl+p', 1200],
    ['theme-light-reader', 'Tab', 2000],
    ['theme-phosphor-reader', 'ctrl+p', 1200],
    ['theme-phosphor-stories', 'Tab', 2000]
  ],
  // The site-layout chooser (g l) over a story list.
  wizard: [
    ['-', T('1'), 'Return', 6000],
    ['wizard-open', T('g'), T('l'), 2500],
    ['wizard-label', 'Return', 4000],
    ['wizard-label-down', 'Down', 'Down', 'Down', 'Down', 'Down', 'Down', 'Down', 'Down', 'Down', 800],
    ['wizard-label-left', 'Escape', 1500],
    ['wizard-reopen', T('g'), T('l'), 2000],
    ['wizard-every-link', 'Down', 'Return', 3000],
    ['wizard-summary', T('g'), T('l'), 2000],
    ['wizard-summary-left', 'Escape', 1200],
    ['routine-chooser', T('g'), T('s'), 2000],
    ['routine-chooser-left', 'Escape', 1200],
    ['routine-new-asks', T('g'), T('s'), 1500, 'Return', 800],
    ['routine-new-typed', T('Evening'), 400],
    ['routine-new-made', 'Return', 2500],
    ['-', 'Escape', 1500]
  ],
  // Settings as a page of the pane: move through the grid, change a value by typing in the
  // footer, toggle one, start typing a secret, leave. Then add a bookmark from the launcher.
  settings: [
    ['settings', T('c'), 1500],
    ['settings-moved', 'Down', 'Down', 'Down', 'Down', 400],
    ['settings-purge-asks', 'Return', 600],
    ['settings-purge-typed', T('48'), 400],
    ['settings-purge-saved', 'Return', 1200],
    ['settings-toggle-on', 'Right', 'Return', 1000],
    ['settings-toggle-off', 'Return', 1000],
    ['settings-key-asks', 'Up', 'Up', 'Up', 'Up', 'Left', 'Return', 600],
    ['settings-key-typed', T('abc'), 400],
    ['settings-key-left', 'Escape', 800],
    ['settings-command', T(':'), T('he'), 400],
    ['-', 'Escape', 600],
    ['settings-voice', 'Down', 'Down', 'Down', 'Down', 'Down', 'Return', 1000],
    ['settings-closed', 'Escape', 1500],
    ['bookmark-name-asks', T('a'), 800],
    ['bookmark-name-typed', T('Example'), 300],
    ['bookmark-url-asks', 'Return', 600],
    ['bookmark-added', T('example.org'), 'Return', 1800],
    ['cache-clear-asks', T(':'), T('cache clear'), 'Return', 800],
    ['cache-clear-no', T('n'), 800],
    ['cache-clear-yes', T(':'), T('cache clear'), 'Return', 800, T('y'), 1200]
  ],
  launcher: [
    ['launcher'],
    ['launcher-url-typing', T('o'), T('exam')],
    ['-', 'Escape', 'Down'],
    ['launcher-command', T(':'), T('rou')],
    ['-', 'Escape', 'Down'],
    ['launcher-help', T('?')],
    ['-', 'Escape', 'Down'],
    ['command-reference', T(':'), T('help'), 'Return', 1200],
    ['-', 'Escape', 'Down'],
    ['settings', T('c'), 1200],
    ['-', 'Escape', 800, 'Down'],
    ['extension', T('e'), 1500],
    ['-', 'Escape', 800, 'Down'],
    ['add-bookmark', T('a'), 1200],
    ['-', 'Escape', 800, 'Escape', 'Down'],
    ['mail', T('g'), T('m'), 1500],
    ['-', 'Escape', 800, 'Down'],
    ['documents', T('g'), T('d'), 1500],
    ['-', 'Escape', 800, 'Down'],
    ['audio', T('P'), 2500],
    ['-', 'Escape', 800, 'Down'],
    ['logs', T(':'), T('logs'), 'Return', 1500],
    ['-', 'Escape', 800, 'Down'],
    ['theme-2-launcher', 'ctrl+p', 1200],
    ['theme-2-settings', T('c'), 1200],
    ['-', 'Escape', 800, 'Down', 'ctrl+p', 'ctrl+p', 'ctrl+p', 1200],
    ['reading-list-empty', T('2'), 'Return', 1500],
    ['-', 'Escape']
  ],
  routines: [
    ['routines-empty', T('3'), 'Return', 1500],
    ['routine-naming', T('Morning brief')],
    ['routine-add-site', 'Return', 1500],
    ['routine-page', 'Escape', 1200],
    ['routine-help', T('?')],
    ['-', 'Escape'],
    ['routine-schedule', 'Down', 'Return', 1200],
    ['-', 'Escape'],
    ['routines-home', 'Escape', 1200]
  ],
  stories: [
    ['-', T('1'), 'Return', 6000],
    ['stories'],
    ['stories-help', T('?')],
    ['-', 'Escape'],
    ['reader', 'Tab', 2500],
    ['reader-help', T('?'), 1200],
    ['reader-help-left', 'Escape', 1200],
    ['-', 'Tab', 2000],
    ['stories-search', T('/'), T('port')],
    ['-', 'Escape'],
    ['-', T('j'), T('s'), T('j'), T('s'), T('j'), T('s'), 800],
    ['stories-saved'],
    ['article', T('j'), 'Return', 9000],
    ['article-help', T('?')],
    ['-', 'Escape'],
    ['-', 'Escape', 1500],
    ['audio-page', T('P'), 2500],
    ['-', 'Escape', 800],
    ['layout-wizard', T('g'), T('l'), 2500],
    ['-', 'Escape', 800],
    ['-', 'Escape', 1500],
    ['launcher-after'],
    ['reading-list', 'Down', T('2'), 'Return', 2500],
    ['reading-list-help', T('?')],
    ['-', 'Escape']
  ],
  'reading-list': [
    ['reading-list-empty', T('2'), 'Return', 2000],
    ['-', 'Escape', 1200, 'Down'],
    ['-', T('1'), 'Return', 6000],
    ['-', T('j'), T('s'), T('j'), T('s'), T('j'), T('s'), T('j'), T('s'), 800],
    ['collections', T('c'), 2000],
    ['-', 'Escape', 1500],
    ['-', 'Escape', 1500, 'Down'],
    ['reading-list', T('2'), 'Return', 2500],
    ['reading-list-j-j', T('j'), T('j')],
    ['reading-list-reordered', T('J')],
    ['reading-list-removed', T('d'), 800],
    ['reading-list-podcast-row', T('k'), T('k'), T('k'), T('k')],
    ['reading-list-opened', T('j'), 'Return', 5000],
    ['reading-list-back', T('b'), 2500],
    ['reading-list-setup-rows', T('j'), T('j'), T('j'), T('j'), T('j')],
    ['reading-list-clear-asks', T('X'), 1500],
    ['reading-list-kept', 'Escape', 1500],
    ['-', 'Escape', 1200, 'Down'],
    ['-', T('1'), 'Return', 6000, T('A'), 3000],
    ['-', 'Escape', 1500, 'Down'],
    ['reading-list-long', T('2'), 'Return', 2500],
    ['reading-list-long-end', T('G'), 800],
    ['reading-list-long-up-12', T('k'), T('k'), T('k'), T('k'), T('k'), T('k'), T('k'), T('k'), T('k'), T('k'), T('k'), T('k')],
    ['reading-list-help', T('?')],
    ['reading-list-help-left', 'Escape', 1200],
    ['reading-list-clear-asks-word', T('X'), 800],
    ['reading-list-clear-wrong-word', T('nope'), 'Return', 1500],
    ['reading-list-clear-typed', T('X'), T('DELETE'), 600],
    ['reading-list-cleared', 'Return', 2000],
    ['-', 'Escape']
  ]
}

// One variable, every screen. Sets a theme variable on <html> in both panes while the app runs
// (null puts the stylesheet's own value back), as editing theme/tokens.css would.
const setVar = (a, name, value) => Promise.all([a.la, a.lt].filter(Boolean).map(p =>
  p.eval(`(() => { const s = document.documentElement.style; ${value == null ? `s.removeProperty('${name}')` : `s.setProperty('${name}', '${value}')`}; return 1 })()`)))
// what the first line of a row is drawn at, per pane
const TYPE = `(() => { const t = document.querySelector('#grid .card-title'); return t ? getComputedStyle(t).fontSize : null })()`
const type = async (a, label) => console.log(`      ${label}: a row's first line is drawn at launcher pane ${await a.la.eval(TYPE).catch(() => '?')}, story pane ${a.lt ? await a.lt.eval(TYPE).catch(() => '?') : 'not up'}`)

async function theme (a) {
  const [name, value] = (process.env.PROBE_VAR || '--tr-type-headline=21px').split('=')
  await sleep(1500)
  await facts(a, 'launcher'); a.env.shot('launcher')
  await keys(a, T('1'), 'Return', 6000)
  await facts(a, 'story list'); a.env.shot('stories')
  await type(a, 'before')

  console.log(`\n   ${name}: ${value} on <html> in both panes, nothing else changed`)
  await setVar(a, name, value); await sleep(2500)
  await type(a, 'after')
  await facts(a, 'story list'); a.env.shot('stories-changed')
  await keys(a, T('j'), T('j'), T('j'), T('j'), T('j'), T('j'), T('j'), T('j'))
  await facts(a, 'story list, after j x8'); a.env.shot('stories-changed-j8')
  await keys(a, 'Escape', 1500, 'Down')
  await facts(a, 'launcher'); a.env.shot('launcher-changed')
  await keys(a, 'Down', 'Down', 'Right')
  await facts(a, 'launcher, after Down Down Right')
  await keys(a, T('3'), 'Return', 1500, T('Morning brief'), 'Return', 1500)
  await facts(a, 'add a site'); a.env.shot('add-site-changed')
  await keys(a, 'Return', 6000)
  await facts(a, 'the site\'s sections, to pick from'); a.env.shot('pick-changed')
  await keys(a, T('j'), T('j'), T('j'))
  await facts(a, 'the site\'s sections, after j x3')
  await keys(a, 'Escape', 1500)
  await facts(a, 'routine page'); a.env.shot('routine-changed')
  await keys(a, 'Escape', 1500)
  await facts(a, 'routines'); a.env.shot('routines-changed')
  await keys(a, 'Escape', 1500, 'Down')

  console.log(`\n   ${name}: back to the stylesheet's value`)
  await setVar(a, name, null); await sleep(2500)
  await type(a, 'restored')
  await facts(a, 'launcher'); a.env.shot('launcher-restored')
}

let port = 9330
for (const name of CASES.length ? CASES : ['launcher', 'routines', 'stories']) {
  let a
  try {
    a = await boot(++port, PREFIX)
    if (name === 'theme') await theme(a)
    else if (TOURS[name]) await tour(a, TOURS[name], l => console.log(`[${name}] ${l}`))
    else console.log(`unknown case ${name}; one of theme, ${Object.keys(TOURS).join(', ')}`)
  } catch (e) { console.log(`[${name}] FAILED ${e.message}`) } finally { try { a?.env.down() } catch {} await sleep(1500) }
}
fixture.close()
console.log('screenshots: ' + OUT + '/' + PREFIX + '-*.png')
process.exit(0)
