// Editing a routine's schedule the way a user does (workspace-kx5ef): from the home with s, and via the routine page's SCHEDULE tile.
// Run from shell/: source ~/.local/bin/x-env.sh && node gates/probe-routine-edit-schedule.mjs [--no-build]
// Shots: gates/out/editsched-NN-<name>.png. Env: PROBE_DISPLAY (:96), PROBE_CDP (9315), FIXTURE_PORT (8123).
import fs from 'node:fs'
import path from 'node:path'
import { spawn, execFileSync } from 'node:child_process'
import { Env, attach, Cdp, findTarget, pollTermText, sleep, buildTui, ROOT } from './lib.mjs'

const argv = process.argv.slice(2)
// --tag <t> names the shots; --only 12,13 runs just those steps (the shell boots on the launcher).
const tag = 'editsched'
const only = null
// The app starts a real AudioEngine.Server on 8080 the first time a routine runs and leaves it
// behind; a leftover one makes the next shell launch hang. Remember what was here before us.
const enginePids = () => {
  try { return execFileSync('pgrep', ['-x', 'AudioEngine.Ser']).toString().split('\n').filter(Boolean).map(Number) } catch { return [] }
}
const enginesBefore = new Set(enginePids())
const killOurEngines = () => { for (const p of enginePids()) if (!enginesBefore.has(p)) { try { process.kill(p) } catch {} } }
const FPORT = Number(process.env.FIXTURE_PORT || 8123)
if (!argv.includes('--no-build')) buildTui('Release')

const env = new Env({
  display: process.env.PROBE_DISPLAY || ':95',
  cdpPort: Number(process.env.PROBE_CDP || 9315),
  screen: '1500x950x24'
})
const xdg = env.extraEnv.XDG_DATA_HOME
const dataDir = path.join(xdg, 'WireCopy')
fs.mkdirSync(dataDir, { recursive: true })
fs.writeFileSync(path.join(dataDir, 'bookmarks.json'), JSON.stringify({
  version: 1,
  bookmarks: [
    { name: 'Routine Fixture Gazette', url: `http://127.0.0.1:${FPORT}/` },
    { name: 'The Guardian', url: 'https://www.theguardian.com/international' }
  ]
}, null, 2))

const ALL = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday']
const step = (sectionName, takeMode = 'WholeSection', takeCount = 0) => ({
  sourceUrl: `http://127.0.0.1:${FPORT}/`, domain: `127.0.0.1:${FPORT}`,
  configUrlPattern: `^https?://(www\\.)?127\\.0\\.0\\.1:${FPORT}/?`,
  sectionName, scope: 'PinnedSection', sortOrderFallback: 0, headingAliases: [],
  takeMode, takeCount, positions: [], required: false
})
const recipe = (id, name, enabled, days, localTime, steps) => ({
  id, name, enabled, days, localTime, steps, outputCollectionName: name, version: 1, lastStatus: 'Never', scheduleArmedAtUtc: new Date().toISOString()
})
fs.writeFileSync(path.join(dataDir, 'schedules.json'), JSON.stringify({
  version: 1,
  recipes: [
    recipe('a1000000-0000-4000-8000-000000000001', 'Morning brief', true,
      ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday'], '07:00',
      [step('World'), step('Science', 'TopN', 3)]),
    recipe('a1000000-0000-4000-8000-000000000002', 'Weekend long reads', true,
      ['Saturday', 'Sunday'], '09:30', [step('Arts')]),
    recipe('a1000000-0000-4000-8000-000000000003', 'Disaster watch', false, ALL, '18:00', [step('Disasters')])
  ]
}, null, 2))

const fixture = spawn('python3', [path.join(ROOT, 'scripts', 'routine_fixture_site.py'),
  '--port', String(FPORT), '--write-config', xdg], { stdio: 'ignore' })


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
let n = 0
const t0 = Date.now()
const shot = name => { env.shotWindow(`${tag}-${String(++n).padStart(2, '0')}-${name}`, wid) }

await env.up()
const shell = env.launchShell()
try {
  const term = await attach(env.cdpPort, 'term.html', 'terminal')
  const termText = async () => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
  const paneState = async (file, fn) => {
    try {
      const t = await findTarget(env.cdpPort, x => x.url.includes(file), 500, file)
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = JSON.parse(await c.eval(`JSON.stringify(window.${fn} ? (window.${fn}()||{}) : {})`))
      c.close()
      return v
    } catch { return null }
  }
  // log + shoot; the log line's file name is printed so the report can map shot -> text
  const snap = async (label, wait = 1500) => {
    await sleep(wait)
    const t = await termText()
    console.log(`[${label}] shot#${String(n + 1).padStart(2, '0')} term: ${t.slice(0, 300)}`)
    shot(label)
    return t
  }
  const k = async (key, wait = 400) => { env.key(key); await sleep(wait) }
  const ch = async (c, wait = 400) => { env.type(c); await sleep(wait) }
  const waitTree = async () => {
    for (let i = 0; i < 40; i++) {
      const st = await paneState('linktree.html', '__linkTreeState')
      if (st && st.state && (st.state.items || []).length) return true
      await sleep(500)
    }
    return false
  }
  const toLauncher = async () => { for (let i = 0; i < 5; i++) { await k('Escape', 500) } }
  const openHome = async () => { env.type(':routines'); await sleep(300); await k('Return', 2000) }
  const T = async (name, fn) => {
    if (only && !only.includes(name)) return
    console.log(`--- ${name}`)
    try { await fn() } catch (e) {
      console.log(`  STEP FAILED ${name}: ${e.message}`)
      try { shot(`${name}-failed`) } catch {}
    }
  }

  const ls = async () => {
    try {
      const t = await findTarget(env.cdpPort, x => x.url.includes('launcher.html'), 1500, 'launcher.html')
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = JSON.parse(await c.eval('JSON.stringify(window.__launcherState())'))
      const active = await c.eval("document.activeElement ? (document.activeElement.tagName + '#' + document.activeElement.id + '.' + document.activeElement.className) : ''").catch(() => '')
      c.close()
      return v.state ? { ...v.state, visible: v.visible, active } : v
    } catch (e) { return { err: e.message } }
  }
  const sj = () => { try { return JSON.parse(fs.readFileSync(path.join(dataDir, 'schedules.json'), 'utf8')).recipes.find(r => r.name === 'Morning brief') } catch (e) { return { err: e.message } } }
  const overflow = async () => {
    try {
      const t = await findTarget(env.cdpPort, x => x.url.includes('launcher.html'), 1500, 'launcher.html')
      const c = await Cdp.connect(t.webSocketDebuggerUrl)
      const v = await c.eval('JSON.stringify({sh: document.documentElement.scrollHeight, ih: window.innerHeight, sw: document.documentElement.scrollWidth, iw: window.innerWidth, titlePx: getComputedStyle(document.getElementById("apptitle")).fontSize})')
      c.close(); return v
    } catch (e) { return 'ERR ' + e.message }
  }
  const line = async (id, name, withJson = false, withOverflow = false) => {
    await sleep(1200)
    const s = await ls()
    console.log(`[${id}] screen=${s.screen} sel=${s.selectedIndex} selTitle=${JSON.stringify(s.slots?.[s.selectedIndex]?.title)} title=${JSON.stringify(s.title)} tagline=${JSON.stringify(s.tagline)} setupHint=${JSON.stringify(s.setupHint)} urlTyping=${JSON.stringify(s.urlTyping)}${s.err ? ' ERR ' + s.err : ''}`)
    console.log('   slots: ' + (s.slots || []).map(x => `${x.title}|${x.hint ?? ''}|${x.detail ?? ''}`).join(' ;; '))
    if (withJson) { const r = sj(); console.log(`   json: days=${JSON.stringify(r.days)} time=${r.localTime}`) }
    if (withOverflow) console.log('   overflow: ' + await overflow())
    if (name) shot(name)
    return s
  }
  const S = async (lab, shotName) => {
    await sleep(1000); const s = await ls(); const r = sj()
    const lit = s.slots?.[s.selectedIndex]
    console.log(`[${lab}] screen=${s.screen} title=${JSON.stringify(s.title)} tagline=${JSON.stringify(s.tagline)} lit=${JSON.stringify(lit?.title)}|${JSON.stringify(lit?.hint)} bar=${JSON.stringify(s.barPlaceholder)} typing=${JSON.stringify(s.urlTyping)}`)
    console.log(`   hints: ${(s.hints || []).map(h => `[${h.key}]:${h.label}`).join(' ')}`)
    console.log(`   json: days=${JSON.stringify(r.days)} time=${r.localTime}`)
    if (shotName) shot(shotName); return s
  }
  const selectHome = async title => { for (let i = 0; i < 8; i++) { const c = await ls(); if (c.slots?.[c.selectedIndex]?.title === title) return true; await k('Right', 300) } return false }
  console.log('launcher painted:', (await pollTermText(term, 'Go to URL', 40000)).ok)
  wid = env.activate()
  await sleep(2000)
  await T('A', async () => {
    await openHome(); await selectHome('MORNING BRIEF'); await S('A-home', 'home')
  })
  await T('B', async () => { await ch('s', 1500); await S('B-s-from-home', 'sched-from-home') })
  await T('C', async () => {
    await ch('9'); await S('C1-sat-lit', 'sat-lit')
    await k('Return', 1200); await S('C2-sat-on', 'sat-on')
    console.log('   overflow: ' + await overflow())
  })
  await T('D', async () => {
    await ch('t'); await ch('18:45', 300); await S('D1-typing', 'time-typing')
    await k('Return', 1200); await S('D2-time-set', 'time-set')
  })
  await T('E', async () => { await k('Escape', 1500); await S('E-home-after', 'home-after') })
  await T('F', async () => {
    await selectHome('MORNING BRIEF'); await k('Return', 2000); await S('F1-page', 'page')
    await ch('3'); await S('F2-schedule-lit', 'page-schedule-lit')
    await k('Return', 1500); await S('F3-sched', null)
    await ch('1'); await S('F4-everyday-lit', 'everyday-lit')
    await k('Return', 1200); await S('F5-everyday', 'everyday')
    await k('Escape', 1500); await S('F6-page-after', 'page-after')
  })
  await T('G', async () => {
    await ch('1'); await ch('s', 1500); await S('G1-s-from-page', 'sched-from-page')
    await k('Escape', 1500); await S('G2-back', null)
  })
  await T('H', async () => {
    await ch('s', 1500); await ch('2'); await k('Return', 1000)
    await ch('5'); await k('Return', 1000); await ch('7'); await k('Return', 1000)
    await S('H1-mon-wed-fri', 'mon-wed-fri')
    console.log('   overflow: ' + await overflow())
  })
  // A title too long for the pane (a long routine name): the masthead must stay one row, nothing past the window.
  await T('I', async () => {
    const t = await findTarget(env.cdpPort, x => x.url.includes('launcher.html'), 1500, 'launcher.html')
    const c = await Cdp.connect(t.webSocketDebuggerUrl)
    await c.eval(`(() => { const m = JSON.parse(JSON.stringify(window.__launcherState())); m.state.title = 'Mon, Tue, Thu, Sat at 18:45 for the long weekend reads'; window.__renderLauncher(m) })()`)
    await sleep(500)
    console.log('   long title: ' + await c.eval(`JSON.stringify({ titlePx: getComputedStyle(document.getElementById('apptitle')).fontSize, titleRight: Math.round(document.getElementById('apptitle').getBoundingClientRect().right), countLeft: Math.round(document.getElementById('header-right').getBoundingClientRect().left), countTop: Math.round(document.getElementById('header-right').getBoundingClientRect().top), hrW: document.getElementById('header-right').offsetWidth, innerW: document.getElementById('masthead-inner').clientWidth, leftW: document.getElementById('masthead-left').offsetWidth, rowW: document.getElementById('title-row').scrollWidth, tagW: document.getElementById('tagline').scrollWidth, curW: document.getElementById('cursor-block').offsetWidth, sw: document.documentElement.scrollWidth, iw: innerWidth, sh: document.documentElement.scrollHeight, ih: innerHeight })`))
    c.close(); shot('long-title')
  })
} catch (e) {
  console.error('PROBE ERROR:', e)
  console.error(shell.stderrText.slice(-2000))
} finally {
  env.down(); try { fixture.kill() } catch {}
  killOurEngines()
  console.log(`total runtime ${Math.round((Date.now() - t0) / 1000)}s`)
}
process.exit(0)
