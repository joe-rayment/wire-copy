// Reading List "Save articles from Chrome" walkthrough, driven the way a user does it (workspace-vkog4).
// A REAL headful Chromium (never headless) on the same Xvfb as the Wire Copy shell; temp XDG dirs, so the
// real profile is never touched. The user's actions are real keys and clicks: Enter on the Reading List's
// set-up row, Enter on each step, Ctrl+T Ctrl+V Enter in Chromium (pasting what the app copied), the
// Developer mode switch, Load unpacked, Ctrl+L Ctrl+V in the folder window, Open. The app must notice the
// install by itself. Outcomes are read from the screens (terminal text, the pane's state, files); every
// step is shot to gates/out/extsetup-NN-*.png for a person to look at.
// Run from shell/: source ~/.local/bin/x-env.sh && node gates/probe-extension-setup.mjs [--no-build]
// Needs: a Chromium build at $CHROME_BIN (default: Playwright's chromium-1194; `npx playwright install
// chromium` fetches it — only the full headful browser is used).
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { execFileSync } from 'node:child_process'
import { Env, attach, Cdp, findTarget, pollTermText, sleep, buildTui, targets, check, summary } from './lib.mjs'

const argv = process.argv.slice(2)
if (!argv.includes('--no-build')) buildTui('Release')
const CHROME = process.env.CHROME_BIN || path.join(os.homedir(), '.cache/ms-playwright/chromium-1194/chrome-linux/chrome')
if (!fs.existsSync(CHROME)) { console.error('Chromium not found at ' + CHROME); process.exit(2) }
const EXT_ID = 'cmidfakmpcnmaohapmcoigenlcjlahim'
const DISPLAY = process.env.PROBE_DISPLAY || ':93'
const APP_CDP = Number(process.env.PROBE_CDP || 9331)
const BROWSER_CDP = Number(process.env.PROBE_BROWSER_CDP || 9332)

const base = fs.mkdtempSync(path.join(os.tmpdir(), 'wc-extsetup-'))
const data = path.join(base, 'data'); const config = path.join(base, 'config'); const bin = path.join(base, 'bin')
for (const d of [data, config, bin, path.join(base, 'electron'), path.join(data, 'WireCopy')]) fs.mkdirSync(d, { recursive: true })
fs.writeFileSync(path.join(data, 'WireCopy', 'bookmarks.json'), JSON.stringify({
  version: 1, bookmarks: [{ name: 'Example', url: 'https://example.com/' }]
}, null, 2))
// What a distro's `chromium` launcher is: a script that starts the browser with its flags. --no-sandbox:
// this container has no user namespaces. The CDP port is only for the probe to read tabs.
const browserLog = path.join(base, 'chromium.log')
// The sandbox's GTK lives under ~/.local (scripts/sandbox-x-env.sh); a real desktop has it system-wide.
// Without its pixbuf loaders the GTK folder window aborts Chromium.
const xenv = path.join(os.homedir(), '.local/bin/x-env.sh')
fs.writeFileSync(path.join(bin, 'chromium'), `#!/bin/sh
[ -f "${xenv}" ] && . "${xenv}"
exec "${CHROME}" --no-sandbox --disable-dev-shm-usage --no-first-run --no-default-browser-check --password-store=basic --remote-debugging-port=${BROWSER_CDP} --window-position=700,40 --window-size=880,900 "$@" >>"${browserLog}" 2>&1
`, { mode: 0o755 })

const env = new Env({
  display: DISPLAY,
  cdpPort: APP_CDP,
  isolateData: false,
  screen: '1600x1000x24',
  env: { XDG_DATA_HOME: data, XDG_CONFIG_HOME: config, WIRECOPY_SHELL_USERDATA: path.join(base, 'electron'), PATH: `${bin}:${process.env.PATH}` }
})
if (process.env.XVFB_PRELOAD) {
  env.up = async function () {
    const { spawn } = await import('node:child_process')
    this.xvfb = spawn('Xvfb', [this.display, '-screen', '0', this.screen, '-xkbdir', process.env.XVFB_XKBDIR],
      { stdio: 'ignore', env: { ...process.env, LD_PRELOAD: process.env.XVFB_PRELOAD } })
    this.procs.push(this.xvfb); await sleep(1200)
    this.wm = spawn('openbox', [], { stdio: 'ignore', env: { ...process.env, DISPLAY: this.display } })
    this.procs.push(this.wm); await sleep(700)
  }
}

let n = 0
const shot = name => env.shot(`extsetup-${String(++n).padStart(2, '0')}-${name}`)
const k = async (key, wait = 500) => { env.key(key); await sleep(wait) }
let APP_WID = null
const appWin = () => { if (!APP_WID) APP_WID = env.activate(); else env.x('windowactivate', '--sync', APP_WID); return APP_WID }
const browserWin = () => {
  const ids = env.x('search', '--onlyvisible', '--name', ' - Chromium$').trim().split('\n').filter(Boolean)
  const wid = ids[ids.length - 1]
  if (wid) env.x('windowactivate', '--sync', wid)
  return wid
}
const pane = async () => {
  try {
    const t = await findTarget(APP_CDP, x => x.url.includes('launcher.html'), 2000, 'launcher')
    const c = await Cdp.connect(t.webSocketDebuggerUrl)
    const v = JSON.parse(await c.eval('JSON.stringify({ msg: window.__launcherState(), visible: !document.hidden })'))
    c.close()
    return v.msg?.state || {}
  } catch (e) { return { err: e.message } }
}
const say = (label, s) => {
  const lit = s.slots?.[s.selectedIndex]
  console.log(`[${label}] screen=${s.screen} eyebrow=${JSON.stringify(s.eyebrow)} title=${JSON.stringify(s.title)}`)
  console.log(`   tagline=${JSON.stringify(s.tagline)} hintRow=${JSON.stringify(s.setupHint)} lit=${JSON.stringify(lit?.title)}`)
  console.log('   tiles: ' + (s.slots || []).filter(x => x.title).map(x => `${x.title}|${x.hint}`).join(' ;; '))
  console.log('   footer: ' + (s.hints || []).map(h => `[${h.key}]:${h.label}`).join(' '))
}
const btabs = async () => (await targets(BROWSER_CDP).catch(() => [])).filter(t => t.type === 'page')
const waitFor = async (fn, ms, every = 500) => { const t0 = Date.now(); while (Date.now() - t0 < ms) { const v = await fn(); if (v) return v; await sleep(every) } return null }

await env.up()
const shell = env.launchShell()
try {
  const term = await attach(APP_CDP, 'term.html', 'terminal')
  const termText = async () => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
  check('launcher painted', (await pollTermText(term, 'Go to URL', 60000)).ok)
  appWin(); await sleep(2500)

  // 0. With an article saved, the row sits after it: Down from the article reaches it, Up leaves it, and
  //    Enter on the article still opens the article (not the walkthrough).
  if (!argv.includes('--empty-only')) {
    await k('o', 800); env.type('https://example.com/'); await k('Return', 9000)
    console.log('[after go-to-url] ' + (await termText()).slice(0, 300)); shot('seed-page')
    await k('Right', 800); await k('Down', 800) // open the EXTERNAL section, light its one link
    await k('s', 2500)
    console.log('[after s] ' + (await termText()).slice(-300))
    await k('Escape', 1500); await k('Escape', 1500)
    await k('2'); await k('Return', 2500)
    let t0 = await termText()
    const sel = txt => (txt.match(/▌ ([^▌]{0,40})/) || [])[1] || ''
    console.log('[list with one article] ' + t0.slice(0, 300))
    check('0 with an article the list shows it and the set-up row after it', /Reading List \(1 item\)/.test(t0) && t0.indexOf('Save articles from') > t0.indexOf('example') , t0.slice(0, 160))
    await k('Down', 800); t0 = await termText(); console.log('   lit after Down: ' + sel(t0))
    await k('Down', 800); t0 = await termText(); console.log('   lit after Down x2: ' + sel(t0))
    check('0 Down from the article lights the set-up row', /^\+ Save articles from/.test(sel(t0).trim()), sel(t0))
    shot('list-row-lit')
    await k('Down', 800); t0 = await termText()
    check('0 Down again stays on the row (it is the last)', /^\+ Save articles from/.test(sel(t0).trim()), sel(t0))
    await k('Up', 800); t0 = await termText()
    check('0 Up goes back to the article', !/Save articles from/.test(sel(t0)), sel(t0))
    await k('Return', 6000)
    const p0 = await pane()
    t0 = await termText()
    check('0 Enter on the article opens the article, not the walkthrough', p0.screen !== 'extension' && !/Reading List \(/.test(t0), (p0.screen || '') + ' ' + t0.slice(0, 120))
    await k('Escape', 1500); await k('Escape', 1500); await k('Escape', 1500)
    // Empty the list again for the first-time-user run below.
    await k('2'); await k('Return', 2500); await k('Down', 500); await k('d', 1500); await k('Escape', 1500)
    await sleep(6000) // let the undo window lapse so the removal is kept
  }

  // 1. Reading List: the set-up row is there and (empty list) lit.
  await k('2'); await k('Return', 2500)
  let t = await termText()
  console.log('[reading list] ' + t.slice(0, 400))
  check('1 Reading List shows the set-up row', /\+ Save articles from Chromium/.test(t), t.slice(0, 200))
  check('1 footer advertises e', /e:save from browser/.test(t))
  shot('reading-list')

  // 2. Enter on the row: step 1.
  await k('Return', 2500)
  let s = await pane(); say('step1', s)
  check('2 Enter on the row opens Step 1 of 3 "Open Extensions"', s.title === 'Open Extensions' && /Step 1 of 3/.test(s.eyebrow || ''), s.title)
  shot('step1')

  // 3. Enter on OPEN CHROMIUM: Chromium starts on the guide page; the app copied the Extensions address.
  await k('Return', 4000)
  const guide = await waitFor(async () => (await btabs()).find(x => x.url.includes('add-extension.html')), 30000)
  check('3 Chromium opened on the guide page', Boolean(guide), guide?.url?.slice(0, 120))
  s = await pane(); say('step1-after-enter', s)
  check('3 the app says it copied chrome://extensions and lights NEXT STEP', /copied chrome:\/\/extensions/.test(s.setupHint || '') && s.slots?.[s.selectedIndex]?.title === 'NEXT STEP', s.setupHint)
  await sleep(1500)
  shot('chromium-guide')

  // 4. In Chromium, as told: Ctrl+T, Ctrl+V, Enter -> the Extensions page (proves the copy reached the clipboard).
  browserWin(); await sleep(600)
  await k('ctrl+t', 900); await k('ctrl+v', 600); await k('Return', 3000)
  const extTab = await waitFor(async () => (await btabs()).find(x => /^chrome:\/\/extensions/.test(x.url)), 15000)
  check('4 Ctrl+T Ctrl+V Enter in Chromium lands on chrome://extensions', Boolean(extTab), extTab?.url)
  shot('chromium-extensions')
  if (!extTab) throw new Error('no extensions tab')

  // 5. Back in the app: NEXT STEP -> step 2 -> NEXT STEP -> step 3.
  appWin(); await sleep(800)
  await k('Return', 1500); s = await pane(); say('step2', s)
  check('5 step 2 is Developer mode', s.title === 'Turn on Developer mode' && /Step 2 of 3/.test(s.eyebrow || ''), s.title)
  shot('step2')
  await k('Return', 1500); s = await pane(); say('step3', s)
  check('5 step 3 is Load Wire Copy, COPY THE FOLDER lit', s.title === 'Load Wire Copy' && s.slots?.[s.selectedIndex]?.title === 'COPY THE FOLDER', s.title)
  shot('step3')

  // 6. Chromium: Developer mode switch (a real click on it).
  const ext = await Cdp.connect(extTab.webSocketDebuggerUrl)
  browserWin(); await sleep(700)
  await ext.eval(`window.__mm = null; addEventListener('mousemove', e => { window.__mm = [e.screenX - e.clientX, e.screenY - e.clientY] }, true); 1`)
  env.mouse(1100, 500); env.mouse(1103, 503); await sleep(400)
  const origin = await ext.eval('window.__mm')
  const TB = "document.querySelector('extensions-manager').shadowRoot.querySelector('extensions-toolbar').shadowRoot"
  const at = async sel => {
    const r = await ext.eval(`(() => { const el = ${TB}.querySelector('${sel}'); if (!el) return null; const b = el.getBoundingClientRect(); return [b.x + b.width / 2, b.y + b.height / 2] })()`)
    return r && origin ? [Math.round(origin[0] + r[0]), Math.round(origin[1] + r[1])] : null
  }
  const dev = await at('#devMode')
  if (dev) env.click(dev[0], dev[1])
  const devOn = await waitFor(() => ext.eval(`${TB}.querySelector('#devMode').checked`), 6000, 250)
  check('6 Developer mode turned on by a click', Boolean(devOn))
  await sleep(800)
  shot('devmode-on')

  // 7. App: Enter on COPY THE FOLDER.
  appWin(); await sleep(700)
  await k('Return', 1500); s = await pane(); say('step3-copied', s)
  check('7 the app says it copied the folder and lights I\'VE LOADED IT', /Copied the folder/.test(s.setupHint || '') && s.slots?.[s.selectedIndex]?.title === "I'VE LOADED IT", s.setupHint)
  shot('step3-copied')

  // 8. Chromium: Load unpacked, then in the folder window Ctrl+L, Ctrl+V, Open (as the step says).
  browserWin(); await sleep(700)
  const load = await at('#loadUnpacked')
  if (load) env.click(load[0], load[1])
  console.log('   load unpacked at', JSON.stringify(load))
  await sleep(2500); shot('after-load-click')
  try { console.log('   windows: ' + env.x('search', '--onlyvisible', '--name', '.').trim().split('\n').map(w => { try { return env.x('getwindowname', w).trim() } catch { return '?' } }).join(' | ')) } catch {}
  const dlg = await waitFor(() => { try { return env.x('search', '--name', 'Select the extension directory').trim().split('\n')[0] } catch { return null } }, 20000)
  check('8 the folder window opened', Boolean(dlg))
  if (!dlg) throw new Error('no folder dialog')
  const g = Object.fromEntries(env.x('getwindowgeometry', '--shell', dlg).trim().split('\n').map(l => l.split('=')))
  console.log('   folder window geometry', JSON.stringify(g), 'Open at', Number(g.X) + Number(g.WIDTH) - 52, Number(g.Y) + Number(g.HEIGHT) - 25)
  const act = () => { try { env.x('windowactivate', '--sync', dlg) } catch {} }
  act(); await sleep(600)
  const dlgUp = () => { try { return env.x('search', '--name', 'Select the extension directory').trim().length > 0 } catch { return false } }
  // openbox reports the frame's Y about a title bar low; Open sits 52 px in from the right, 44 px up.
  const openBtn = () => { act(); env.click(Number(g.X) + Number(g.WIDTH) - 52, Number(g.Y) + Number(g.HEIGHT) - 44) }
  // As step 3 says on Linux: click Home (GTK opens on an empty "Recent" view where Open stays
  // disabled), then Ctrl+L, Ctrl+V, Open (a second Open when the first only closes the completion popup).
  act(); env.click(Number(g.X) + 54, Number(g.Y) + 40); await sleep(800)
  act(); await k('ctrl+l', 400); await k('ctrl+v', 900)
  shot('folder-window-pasted')
  openBtn(); await sleep(1500)
  if (dlgUp()) { openBtn(); await sleep(1500) }
  check('8 Home, Ctrl+L, Ctrl+V, Open closes the folder window', !dlgUp())

  // 9. The app notices by itself: done screen.
  appWin()
  const done = await waitFor(async () => { const p = await pane(); return /^Wire Copy is in/.test(p.title || '') ? p : null }, 40000, 1000)
  if (done) say('done', done)
  check('9 the app turned to "Wire Copy is in Chromium" by itself', Boolean(done), done?.title)
  const conn = path.join(data, 'WireCopy', 'browser-extension', 'connections.json')
  check('9 connections.json records the browser', fs.existsSync(conn), fs.existsSync(conn) ? fs.readFileSync(conn, 'utf8').slice(0, 160) : '')
  shot('done')

  // 10. Enter on DONE: back to the Reading List, which now says it is set up. (Chromium's welcome tab
  // took the focus when the extension installed, so come back to the app first.)
  appWin(); await sleep(600)
  await k('Return', 2500)
  t = await termText()
  check('10 back on the Reading List, the row reads "set up"', /Saving from Chromium is set up/.test(t), t.slice(0, 200))
  shot('reading-list-after')

  // 11. Launcher e: the same walkthrough, already done.
  await k('Escape', 1500); await k('Escape', 1500)
  await k('e', 2500); s = await pane(); say('launcher-e', s)
  check('11 launcher e opens the walkthrough (already added)', /^Wire Copy is in Chromium/.test(s.title || '') && /Launcher/.test(s.eyebrow || ''), s.title)
  shot('launcher-e')
  await k('Escape', 1500)

  // 12. Settings > Browser extension > Enter: the same walkthrough, for the browser picked there.
  env.type(':settings'); await k('Return', 2500)
  await k('Up', 600) // the list wraps: Up from the top lights its last row, Browser extension
  t = await termText()
  console.log('[settings bottom] ' + t.slice(-300))
  await k('Return', 2500)
  t = await termText()
  console.log('[settings card] ' + t.slice(0, 300))
  check('12 Settings > Browser extension opens its card', /Save articles from Chromium/.test(t), t.slice(0, 120))
  await k('Return', 2500); s = await pane(); say('settings-enter', s)
  check('12 Enter on the card opens the walkthrough for Chromium', /^Wire Copy is in Chromium/.test(s.title || '') && /^Settings › Save from Chromium/.test(s.eyebrow || ''), `${s.eyebrow} | ${s.title}`)
  shot('settings-walkthrough')
  await k('Escape', 2000)
  t = await termText()
  check('12 Esc returns to the Settings card', /Save articles from Chromium/.test(t), t.slice(0, 120))
} catch (e) {
  console.error('PROBE ERROR:', e)
  console.error(shell.stderrText.slice(-1500))
} finally {
  // Everything this run started carries our private XDG_DATA_HOME (app, API, native host, Chromium).
  for (const pid of fs.readdirSync('/proc').filter(x => /^\d+$/.test(x))) {
    if (Number(pid) === process.pid) continue
    try { if (fs.readFileSync(`/proc/${pid}/environ`, 'latin1').includes(`XDG_DATA_HOME=${data}\0`)) process.kill(Number(pid), 'SIGTERM') } catch {}
  }
  env.down()
  summary()
}
process.exit(0)
