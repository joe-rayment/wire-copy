// Save from iPhone (workspace-20vcl), driven as far as it can be without an iPhone: the real
// headed shell (never headless) on Xvfb, real keys, a real QR reader (zbarimg) looking at a
// screenshot of the real window the way a phone's camera looks at the screen, and a real
// headed browser standing in for the phone's Safari. Each stage performs the user's action
// and reads the OUTCOME; every screen is shot to gates/out/phone-NN-*.png for a person to read.
//
//   --collect (default) g p shows a code; a page sealed in the "phone" browser and POSTed
//             to the address in the code lands in the Reading List and opens with no fetch;
//             a second computer; a closed till; a private document
//   --guide   the address in the code, opened on the "phone", shows the set-up guide; the
//             script its Copy button hands over is the script that works
//   --entry   the Reading List row and the help that lead here
//   --airdrop the route with no code and no listener (workspace-20vcl.5): the computer
//             writes the page script, with its card in it, into a folder standing in for
//             iCloud Drive; that file, run whole, seals a page; the sealed file dropped
//             into a folder standing in for Downloads (what AirDrop does) is filed and
//             removed; a second computer; a computer with no iCloud folder
//   --webkit  the page script and the guide in a headed WebKit window - Safari's engine,
//             where every other stage uses Chromium (bash scripts/sandbox-x-env.sh --webkit
//             installs it; not part of --all)
//   --all     collect, guide, entry and airdrop
//   --offline with any stage: the app runs with the network cable pulled (gates/nonet.c)
//
// NOT covered, and it cannot be from here: the two Shortcuts themselves, Safari on iOS,
// AirDrop, and iCloud Drive carrying a file from a Mac to a phone.
// What stands in for them is exactly what they do — run seal.js in the page, POST the
// result to the scanned address, delete on an answer that begins with TAKEN — in Chromium,
// and with --webkit in WebKit for Linux (Safari's engine, not Safari).
//
// Run from shell/: source ~/.local/bin/x-env.sh && node gates/probe-phone.mjs [stage] [--offline] [--no-build]
import { execFileSync, spawn, spawnSync } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import { createRequire } from 'node:module'
import os from 'node:os'
import path from 'node:path'
import { Env, attach, Cdp, findTarget, pollTermText, sleep, buildTui, check, summary, SHELL_DIR, ROOT } from './lib.mjs'

const argv = process.argv.slice(2)
const want = s => argv.includes('--all') || argv.includes('--' + s)
const stages = ['collect', 'guide', 'entry', 'airdrop'].filter(want)
if (argv.includes('--webkit')) stages.push('webkit')
if (stages.length === 0) stages.push('collect')
if (!argv.includes('--no-build')) buildTui('Release')

const FIX = path.join(SHELL_DIR, 'gates', 'fixtures', 'phone')
const DOCS = path.join(SHELL_DIR, 'gates', 'fixtures', 'documents')
const OUT = path.join(SHELL_DIR, 'gates', 'out')
const DISPLAY = process.env.PROBE_DISPLAY || ':92'
const CDP_PORT = Number(process.env.PROBE_CDP || 9351)
const PHONE_CDP = Number(process.env.PROBE_PHONE_CDP || 9352)
const CHROME = process.env.CHROME_BIN || path.join(os.homedir(), '.cache/ms-playwright/chromium-1194/chrome-linux/chrome')
if (!fs.existsSync(CHROME)) { console.error('Chromium not found at ' + CHROME + ' (npx playwright install chromium)'); process.exit(2) }
const SEAL = fs.readFileSync(path.join(ROOT, 'src', 'WireCopy.Infrastructure', 'Phone', 'seal.js'), 'utf8')
// The one place the shortcut puts the computers file's text. Exactly one, or a user (and
// this probe) could fill in the wrong one.
const PLACEHOLDER = 'PUT-COMPUTERS-HERE'
if (SEAL.split(PLACEHOLDER).length !== 2) { console.error(`seal.js must contain ${PLACEHOLDER} exactly once`); process.exit(2) }
const CODE = /^HTTP:\/\/[0-9.]+:[0-9]+\/C\/[A-Z2-7]{12}\/[A-Z2-7]{104}\/[A-Z0-9-]{1,16}$/

const base = fs.mkdtempSync(path.join(os.tmpdir(), 'wc-phone-'))
const cart = path.join(base, 'phone-cart') // what the phone's Files folder would hold
fs.mkdirSync(cart, { recursive: true })
for (const old of fs.readdirSync(OUT).filter(n => /^phone-.*\.png$/.test(n))) fs.unlinkSync(path.join(OUT, old))

// --offline: every process of the app runs with gates/nonet.c preloaded — no connection or
// name lookup that is not this computer. The till only ACCEPTS, so it is untouched by it.
const OFFLINE = argv.includes('--offline')
let shim = null
function cableEnv () {
  if (!OFFLINE) return {}
  if (!shim) {
    const so = path.join(base, 'nonet.so')
    const log = path.join(base, 'nonet.log')
    execFileSync('gcc', ['-shared', '-fPIC', '-O2', '-o', so, path.join(SHELL_DIR, 'gates', 'nonet.c'), '-ldl'])
    shim = { so, log }
    const cut = spawnSync('curl', ['-m', '8', '-sS', '-o', '/dev/null', 'https://example.com'], { env: { ...process.env, LD_PRELOAD: so, NONET_LOG: log } })
    check('N1 control: with the cable pulled, an outside address cannot be reached', cut.status !== 0, `curl exit ${cut.status}`)
  }
  return { LD_PRELOAD: shim.so, NONET_LOG: shim.log }
}

const env = new Env({ display: DISPLAY, cdpPort: CDP_PORT, isolateData: false, screen: '1760x950x24' })
if (process.env.XVFB_PRELOAD) {
  env.up = async function () {
    try { execFileSync('bash', ['-c', `pgrep -f "[X]vfb ${this.display} " | xargs -r kill`]) } catch {}
    this.xvfb = spawn('Xvfb', [this.display, '-screen', '0', this.screen, '-xkbdir', process.env.XVFB_XKBDIR],
      { stdio: 'ignore', env: { ...process.env, LD_PRELOAD: process.env.XVFB_PRELOAD } })
    this.procs.push(this.xvfb); await sleep(1200)
    this.wm = spawn('openbox', [], { stdio: 'ignore', env: { ...process.env, DISPLAY: this.display } })
    this.procs.push(this.wm); await sleep(700)
  }
}

let shotNo = 0
const shot = (name, whole = false) => {
  const file = `phone-${String(++shotNo).padStart(2, '0')}-${name}`
  let wid = ''
  if (!whole) { try { wid = env.x('search', '--name', '^Wire Copy$').trim().split('\n')[0] } catch {} }
  if (wid) env.shotWindow(file, wid); else env.shot(file)
  return path.join(OUT, file + '.png')
}
const termText = async term => (await term.eval('window.__termText()').catch(() => '')).replace(/\s+/g, ' ')
const k = async (key, wait = 600) => { env.key(key); await sleep(wait) }

// One "computer": its own data folder, so its own key — as a second machine would have.
function computer (n) {
  const xdg = path.join(base, `computer-${n}`, 'xdg')
  const electron = path.join(base, `computer-${n}`, 'electron')
  if (!fs.existsSync(xdg)) {
    fs.mkdirSync(path.join(xdg, 'WireCopy'), { recursive: true })
    fs.mkdirSync(electron, { recursive: true })
    fs.writeFileSync(path.join(xdg, 'WireCopy', 'bookmarks.json'), JSON.stringify({ version: 1, bookmarks: [{ name: 'Example', url: 'https://example.com/' }] }, null, 2))
  }
  return { XDG_DATA_HOME: xdg, WIRECOPY_SHELL_USERDATA: electron }
}
let displayUp = false
async function boot (n, extra = {}) {
  if (!displayUp) { await env.up(); displayUp = true }
  const shell = env.launchShell({ ...cableEnv(), ...computer(n), ...extra })
  const term = await attach(CDP_PORT, 'term.html', 'terminal pane')
  await sleep(5000)
  const wid = env.activate('^Wire Copy$')
  env.x('windowmove', wid, '0', '0'); await sleep(900)
  return { shell, term }
}
async function quit ({ shell, term }) {
  term.close()
  try { process.kill(-shell.pid, 'SIGTERM') } catch {}
  for (let i = 0; i < 40 && shell.exitCode === null; i++) await sleep(250)
  for (let i = 0; i < 40; i++) { // until the port is free for the next computer
    if (!(await fetch(`http://127.0.0.1:${CDP_PORT}/json`).then(r => r.ok).catch(() => false))) break
    await sleep(250)
  }
  await sleep(800)
}

// Opens the Collect screen and reads its code the way a camera does: off the pixels.
async function openTill (term, label) {
  env.activate('^Wire Copy$'); await sleep(300)
  await k('g', 250); await k('p', 1800)
  const seen = await pollTermText(term, 'Collect from your iPhone', 15000)
  const png = shot(label)
  let code = ''
  try { code = execFileSync('zbarimg', ['--raw', '-q', png]).toString().trim() } catch (err) { code = '' }
  return { shown: seen.ok, code, text: seen.txt.replace(/\s+/g, ' ') }
}

// The page the "phone" is reading, served on this machine only. It counts what it serves,
// and can be shut: after that, nothing can fetch the page — the app has only what was sent.
function startSite () {
  const hits = {}
  const server = http.createServer((req, res) => {
    const name = req.url.replace(/^\//, '').split('?')[0]
    hits[name] = (hits[name] || 0) + 1
    if (name === 'paste') { res.setHeader('content-type', 'text/html'); res.end('<!doctype html><title>paste</title><textarea id="t" style="width:95%;height:300px"></textarea>'); return }
    const file = path.join(FIX, name + '.html')
    if (!/^[a-z-]+$/.test(name) || !fs.existsSync(file)) { res.statusCode = 404; res.end('no'); return }
    res.setHeader('content-type', 'text/html; charset=utf-8')
    res.end(fs.readFileSync(file))
  })
  return new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve({
    url: n => `http://127.0.0.1:${server.address().port}/${n}`,
    hits,
    close: () => new Promise(done => { server.closeAllConnections(); server.close(done) })
  })))
}

// The phone's browser: a real headed Chromium at phone size, beside the app.
let phoneProc = null
async function phoneOpen (url) {
  if (!phoneProc) {
    phoneProc = spawn(CHROME, ['--no-sandbox', '--disable-dev-shm-usage', '--no-first-run', '--no-default-browser-check', '--password-store=basic',
      `--remote-debugging-port=${PHONE_CDP}`, `--user-data-dir=${path.join(base, 'phone-browser')}`, '--window-position=1300,20', '--window-size=440,900', url],
    { stdio: 'ignore', detached: true, env: { ...process.env, DISPLAY } })
    phoneProc.ownGroup = true
    env.procs.push(phoneProc)
    const t = await findTarget(PHONE_CDP, x => x.url.startsWith(url), 30000, 'phone page')
    const page = await Cdp.connect(t.webSocketDebuggerUrl)
    await sleep(1200)
    return page
  }
  const t = await findTarget(PHONE_CDP, x => /^https?:/.test(x.url), 15000, 'phone page')
  const page = await Cdp.connect(t.webSocketDebuggerUrl)
  await page.send('Page.navigate', { url })
  for (let i = 0; i < 40; i++) {
    await sleep(300)
    const at = await page.eval('document.readyState + " " + location.href').catch(() => '')
    if (at.startsWith('complete ') && at.toLowerCase().includes(url.toLowerCase().replace(/^http:\/\//, '').split('/')[0])) break
  }
  await sleep(500)
  return page
}
// The phone's window in front of the app's, as a phone in the hand is: a click lands on it
// and a screenshot shows it.
async function phoneToFront (title) {
  const wid = env.x('search', '--onlyvisible', '--name', title).trim().split('\n').filter(Boolean).pop()
  if (wid) { env.x('windowactivate', '--sync', wid); await sleep(500) }
  return Boolean(wid)
}
// Tap a copy button on the guide (a real click), then paste into another page (real keys).
async function tapAndPaste (page, site, button, note, shotName) {
  if (!(await phoneToFront('save from this phone'))) console.log('   note: the phone window was not found to bring forward')
  await page.eval(`document.getElementById("${button}").scrollIntoView({ block: "center" })`); await sleep(500)
  const at = JSON.parse(await page.eval(`(() => { const r = document.getElementById("${button}").getBoundingClientRect(); return JSON.stringify({ x: window.screenX + r.left + r.width / 2, y: window.screenY + (window.outerHeight - window.innerHeight) + r.top + r.height / 2 }) })()`))
  env.click(at.x, at.y); await sleep(700)
  const said = await page.eval(`document.getElementById("${note}").hidden ? "" : document.getElementById("${note}").textContent`)
  shot(shotName, true)
  const paste = await phoneOpen(site.url('paste'))
  await paste.eval('document.getElementById("t").focus()')
  await phoneToFront('paste')
  const box = JSON.parse(await paste.eval('(() => { const r = document.getElementById("t").getBoundingClientRect(); return JSON.stringify({ x: window.screenX + r.left + 40, y: window.screenY + (window.outerHeight - window.innerHeight) + r.top + 40 }) })()'))
  env.click(box.x, box.y); await sleep(300)
  await k('ctrl+v', 900)
  return { said, pasted: await paste.eval('document.getElementById("t").value') }
}
// What the "Save to Wire Copy" shortcut does: run the script in the page with the computers
// file's text in place of PUT-COMPUTERS-HERE, and take what completion() is given.
const sealing = (computers, script = SEAL) =>
  `new Promise(resolve => { window.completion = resolve;\n${script.split(PLACEHOLDER).join(computers)}\n})`
const seal = (page, computers, script = SEAL) => page.eval(sealing(computers, script))
// What "Wire Copy Checkout" does with each file: POST it to the scanned text.
async function post (code, body) {
  try {
    const r = await fetch(code, { method: 'POST', body })
    return { status: r.status, text: await r.text() }
  } catch (err) {
    return { status: 0, text: String(err.cause?.code || err.message) }
  }
}
const get = async url => { try { const r = await fetch(url); return { status: r.status, text: await r.text() } } catch (err) { return { status: 0, text: String(err.cause?.code || err.message) } } }
const hidden = (envelope, words) => words.every(w => !envelope.includes(w) && !envelope.includes(Buffer.from(w).toString('base64').replace(/=+$/, '').slice(0, -2)))

async function stageCollect () {
  console.log('\n— collect: the code on screen, a sealed page handed over, a second computer —')
  const site = await startSite()
  let app = await boot(1)
  shot('launcher')

  // 1. g p: the Collect screen, and its code read off a screenshot.
  const one = await openTill(app.term, 'collect-screen')
  check('P1 g p opens the Collect screen', one.shown && /Wire Copy Checkout/.test(one.text) && /Waiting for your phone/.test(one.text), one.text.slice(0, 200))
  check('P2 a QR reader looking at the window reads a Wire Copy code', CODE.test(one.code), one.code ? one.code.slice(0, 60) + '…' : 'nothing decoded')
  if (!CODE.test(one.code)) { await site.close(); return }
  const name = one.code.split('/').pop()
  check('P3 the screen names this computer the way the code does', one.text.includes(name), name)

  // 2. The address answers only with the token from the code.
  const wrong = one.code.replace(/\/C\/[A-Z2-7]{12}\//, '/C/AAAAAAAAAAAA/')
  const guide = await get(one.code)
  const denied = await get(wrong)
  check('P4 the address in the code answers; the same address with another token is 404', guide.status === 200 && denied.status === 404, `with token ${guide.status}, wrong token ${denied.status}`)

  // 3. The phone, before it knows any computer: the script refuses in one sentence.
  const page = await phoneOpen(site.url('article-one'))
  const refusal = await seal(page, PLACEHOLDER)
  check('P5 with no computer known the script saves nothing and says what to do', typeof refusal === 'string' && !refusal.startsWith('{') && /No Wire Copy computer known yet/.test(refusal), String(refusal).slice(0, 120))

  // 4. Sealed in the phone's browser, for the computer whose code it scanned.
  const envelope = await seal(page, one.code)
  const sealed = typeof envelope === 'string' && envelope.startsWith('{')
  const parsed = sealed ? JSON.parse(envelope) : {}
  fs.writeFileSync(path.join(cart, '20261129-101500.json'), String(envelope))
  check('P6 the script seals the page into an envelope for one computer', sealed && parsed.v === 1 && parsed.to?.length === 1 && parsed.z === 'gzip', sealed ? `${envelope.length} chars, to ${parsed.to?.length}, ${parsed.z}` : String(envelope).slice(0, 160))
  check('P7 what the phone keeps holds none of the page: no title, no text, no address',
    sealed && hidden(envelope, ['ZQXPHONE', 'Harbour', 'dredging', 'article-one', '127.0.0.1']), `${envelope.length} chars`)
  shot('phone-sealed', true)

  // From here nothing can fetch the page: the site is shut.
  const servedBefore = site.hits['article-one'] || 0
  await site.close()

  // 5. Checkout: the envelope POSTed to the scanned address.
  const taken = await post(one.code, fs.readFileSync(path.join(cart, '20261129-101500.json')))
  const after = await pollTermText(app.term, '1 page collected', 15000)
  shot('collected-one')
  check('P8 the computer answers TAKEN (the phone deletes its copy)', taken.status === 200 && taken.text === 'TAKEN', `${taken.status} ${taken.text}`)
  check('P9 the Collect screen shows the page arriving, by its title', after.ok && /ZQXPHONE-TITLE Harbour Dredging Plan Approved/.test(after.txt.replace(/\s+/g, ' ')), after.txt.replace(/\s+/g, ' ').slice(-260))
  const again = await post(one.code, fs.readFileSync(path.join(cart, '20261129-101500.json')))
  const junk = await post(one.code, 'not an envelope at all')
  const still = await termText(app.term)
  check('P10 the same envelope sent again is answered TAKEN again and not filed twice', again.text === 'TAKEN again' && /1 page collected/.test(still) && !/2 pages collected/.test(still), again.text)
  check('P11 something that is not an envelope is left on the phone', junk.text === 'KEPT not-an-envelope', junk.text)
  const done = await get(one.code + '/DONE')
  check('P12 the closing line for the phone gives the count and the computer, no titles', done.text === `1 page handed to ${name} and deleted from this phone.`, done.text)
  check('P13 no answer carried a title, an address or text', ![taken, again, junk, done].some(r => /ZQXPHONE|Harbour|article|127\.0/.test(r.text)))

  // 6. Leaving the screen closes the till.
  env.activate('^Wire Copy$'); await k('Escape', 2000)
  const left = await termText(app.term)
  const closed = await post(one.code, 'x')
  shot('after-escape')
  check('P14 Esc leaves the Collect screen', !/Collect from your iPhone/.test(left), left.slice(0, 160))
  check('P15 with the screen closed nothing listens on that address', closed.status === 0 && /ECONNREFUSED/.test(closed.text), `${closed.status} ${closed.text}`)

  // 7. The page is in the Reading List and opens with its text — the site is shut, so the
  //    text can only be what the phone handed over.
  for (let i = 0; i < 3; i++) await k('Escape', 900)
  await k('2'); await k('Return', 2500)
  const list = await pollTermText(app.term, 'ZQXPHONE-TITLE Harbour Dredging Plan Approved', 12000)
  shot('reading-list')
  check('P16 the Reading List has the page', list.ok && /Reading List \(1 item\)/.test(list.txt.replace(/\s+/g, ' ')), list.txt.replace(/\s+/g, ' ').slice(0, 200))
  await k('Down', 800) // the list opens with its podcast button lit; the page is the row under it
  await k('Return', 5000)
  const read = await pollTermText(app.term, 'ZQXPHONE-BODY-01', 15000)
  const body = read.txt.replace(/\s+/g, ' ')
  shot('article-open')
  check('P17 Enter opens it with the text the phone saw, with the site shut', read.ok && /ended a dispute|ending a dispute/.test(body) && (site.hits['article-one'] || 0) === servedBefore, body.slice(0, 220))

  // 8. A private document on screen: g p is refused like everything else that is not reading.
  for (let i = 0; i < 4; i++) await k('Escape', 800)
  await app.term.eval(`window.wc.openDocuments(${JSON.stringify([path.join(DOCS, 'board-memo.pdf')])})`)
  const doc = await pollTermText(app.term, 'in memory only', 20000)
  await k('g', 250); await k('p', 1800)
  const overDoc = await termText(app.term)
  shot('document-refuses')
  check('P18 with a private document on screen g p does not open the till', doc.ok && !/Collect from your iPhone/.test(overDoc) && /in memory only/.test(overDoc), overDoc.slice(-200))
  await quit(app)

  // 9. Another computer: its own key. The envelope sealed before the phone knew it cannot
  //    be opened there, and stays on the phone.
  app = await boot(2)
  const two = await openTill(app.term, 'second-computer')
  check('P19 a second computer shows a code with a different key', CODE.test(two.code) && two.code.split('/')[5] !== one.code.split('/')[5], two.code ? 'key ' + two.code.split('/')[5].slice(0, 12) + '… vs ' + one.code.split('/')[5].slice(0, 12) + '…' : 'nothing decoded')
  const kept = await post(two.code, fs.readFileSync(path.join(cart, '20261129-101500.json')))
  const notOurs = await pollTermText(app.term, 'sealed before this computer was known', 12000)
  shot('second-computer-kept')
  check('P20 a page sealed before this computer was known is answered KEPT and the screen says it stays on the phone', kept.text === 'KEPT not-for-this-computer' && notOurs.ok && /it stays on the phone/.test(notOurs.txt.replace(/\s+/g, ' ')) && !/pages? collected/.test(notOurs.txt), kept.text)

  // 10. Now the phone knows both (it appended the second code): a new page is sealed for
  //     both, and the computer it is checked out at takes it.
  const site2 = await startSite()
  const page2 = await phoneOpen(site2.url('article-two'))
  const both = await seal(page2, one.code + '\n' + two.code + '\n' + two.code)
  const bothParsed = typeof both === 'string' && both.startsWith('{') ? JSON.parse(both) : {}
  fs.writeFileSync(path.join(cart, '20261129-111500.json'), String(both))
  await site2.close()
  check('P21 with two computers known a page is sealed once for each (a repeated line counts once)', bothParsed.to?.length === 2, `to ${bothParsed.to?.length}`)
  const takenTwo = await post(two.code, fs.readFileSync(path.join(cart, '20261129-111500.json')))
  const shownTwo = await pollTermText(app.term, 'ZQXPHONE-TITLE Library Opening Hours Extended', 12000)
  shot('second-computer-collected')
  check('P22 the second computer takes it', takenTwo.text === 'TAKEN' && shownTwo.ok, takenTwo.text)
  await k('Escape', 1500)
  await quit(app)

  // 11. …and the first computer could have: the same envelope opens there too.
  app = await boot(1)
  const oneAgain = await openTill(app.term, 'first-computer-again')
  check('P23 the first computer keeps its key across a restart; the token is new', CODE.test(oneAgain.code) && oneAgain.code.split('/')[5] === one.code.split('/')[5] && oneAgain.code.split('/')[4] !== one.code.split('/')[4])
  const takenOne = await post(oneAgain.code, fs.readFileSync(path.join(cart, '20261129-111500.json')))
  check('P24 an envelope sealed for both opens on the first computer as well', takenOne.text === 'TAKEN', takenOne.text)
  await k('Escape', 1500)
  await quit(app)
}

async function stageGuide () {
  console.log('\n— guide: the address in the code, opened on the phone —')
  const site = await startSite()
  const app = await boot(3)
  const till = await openTill(app.term, 'guide-collect-screen')
  check('G1 the code is read off the window', CODE.test(till.code), till.code.slice(0, 50))
  if (!CODE.test(till.code)) { await site.close(); await quit(app); return }
  const name = till.code.split('/').pop()

  // The phone's camera opens the address in the phone's browser.
  const guideUrl = till.code.replace(/^HTTP:/, 'http:')
  const page = await phoneOpen(guideUrl)
  const text = (await page.eval('document.body.innerText')).replace(/\s+/g, ' ')
  const pattern = await page.eval('(document.getElementById("pattern") || {}).textContent || ""')
  await phoneToFront('save from this phone')
  shot('guide-on-the-phone', true)
  check('G2 the guide names this computer and both shortcuts', text.includes(`Wire Copy on ${name} is ready`) && /Save to Wire Copy/.test(text) && /Wire Copy Checkout/.test(text), text.slice(0, 160))
  check('G3 it gives the steps: the script action, the POST, the delete on TAKEN, where the files live, the limits',
    /Run JavaScript on Web Page/.test(text) && /Match Text/.test(text) && /Method POST/.test(text) && /begins with TAKEN/.test(text) && /Delete Immediately/.test(text) && /same Wi-Fi/.test(text) && /https pages only/.test(text))
  check('G3b the cart it sets up is On My iPhone, and no step keeps a saved page in the Shortcuts folder iCloud Drive holds',
    /On My iPhone › Wire Copy Cart/.test(text) && /not in iCloud Drive/.test(text) && !/Wire Copy\/cart/.test(text), (text.match(/Where the files live[^.]*\./) || [''])[0])
  const fits = JSON.parse(await page.eval('JSON.stringify({ w: document.documentElement.scrollWidth, v: window.innerWidth })'))
  check('G4 the page fits a phone: no sideways scroll', fits.w <= fits.v + 1, `${fits.w}px in ${fits.v}px`)
  const seenOnApp = await pollTermText(app.term, 'Phone connected', 8000)
  check('G5 the computer shows that a phone reached it', seenOnApp.ok)

  // Tap "Copy the script", paste it somewhere else, compare. Then the same for the pattern.
  const { said, pasted } = await tapAndPaste(page, site, 'copy', 'copied', 'guide-copied')
  check('G6 Copy the script says Copied and the clipboard holds the script exactly', said === 'Copied' && pasted === SEAL, `said "${said}", pasted ${pasted.length} chars vs ${SEAL.length}`)
  const again = await phoneOpen(guideUrl)
  const pat = await tapAndPaste(again, site, 'copy-pattern', 'pattern-copied', 'guide-checkout-recipe')
  check('G6a Copy the pattern says Copied and the clipboard holds the Match Text pattern exactly', pat.said === 'Copied' && pattern.length > 20 && pat.pasted === pattern, `said "${pat.said}", pasted "${pat.pasted}"`)

  // The pasted text, used as the shortcut would use it, makes an envelope this computer takes.
  // A code with script glued to it: the saved line is later put inside the script that runs
  // in every page saved, so only what the guide's Match Text pattern keeps may be saved.
  const hostile = till.code + '`;document.title="ZQXINJECTED";`'
  const kept = pattern ? (new RegExp(pattern).exec(hostile) || [''])[0] : ''
  const bare = await phoneOpen(site.url('article-one'))
  await seal(bare, hostile).catch(() => null)
  const unfiltered = await bare.eval('document.title')
  const guarded = await phoneOpen(site.url('article-one'))
  const sealedGuarded = await seal(guarded, kept)
  const filtered = await guarded.eval('document.title')
  check('G6b the Match Text pattern in the guide keeps the bare code: script glued to a code reaches the page without it and not with it',
    kept === till.code && /ZQXINJECTED/.test(unfiltered) && !/ZQXINJECTED/.test(filtered) && String(sealedGuarded).startsWith('{'),
    `kept ${kept === till.code ? 'the code exactly' : JSON.stringify(kept.slice(-30))}; title without the step "${unfiltered.slice(0, 24)}", with it "${filtered.slice(0, 24)}"`)

  const article = await phoneOpen(site.url('article-two'))
  const envelope = await seal(article, till.code, pasted || 'completion("nothing was pasted")')
  await site.close()
  const taken = await post(till.code, String(envelope))
  const shown = await pollTermText(app.term, 'ZQXPHONE-TITLE Library Opening Hours Extended', 12000)
  shot('guide-script-collected')
  check('G7 the copied script seals a page the computer takes', typeof envelope === 'string' && envelope.startsWith('{') && taken.text === 'TAKEN' && shown.ok, `${String(envelope).slice(0, 40)} → ${taken.text}`)
  await k('Escape', 1200)
  await quit(app)
}

async function stageEntry () {
  console.log('\n— entry: the Reading List row and the help —')
  const app = await boot(4)
  await k('2'); await k('Return', 2500)
  const list = await termText(app.term)
  shot('reading-list-rows')
  check('E1 the Reading List has a "+ Save articles from iPhone" row under the browser one',
    /\+ Save articles from iPhone/.test(list) && list.indexOf('Save articles from iPhone') > list.search(/\+ Save articles from (?!iPhone)/), list.slice(0, 260))
  const lit = t => (t.match(/▌ ([^▌]{0,40})/) || [])[1] || '' // the words on the lit row
  const litFirst = lit(list)
  await k('Down', 700)
  const litAfter = lit(await termText(app.term))
  shot('iphone-row-lit')
  check('E2 the browser row is lit first, and Down lights the iPhone row', /^\+ Save articles from (?!iPhone)/.test(litFirst) && /^\+ Save articles from iPhone/.test(litAfter), `"${litFirst.trim()}" → "${litAfter.trim()}"`)
  await k('Return', 2500)
  const opened = await pollTermText(app.term, 'Collect from your iPhone', 10000)
  shot('row-opens-collect')
  check('E2b Enter on that row opens the Collect screen', opened.ok && /Wire Copy Checkout/.test(opened.txt), opened.txt.replace(/\s+/g, ' ').slice(0, 120))
  await k('Escape', 1500)
  const back = await termText(app.term)
  check('E3 Esc returns to the Reading List', /Reading List/.test(back) && !/Collect from your iPhone/.test(back), back.slice(0, 120))
  await k('question', 1500)
  const help = await termText(app.term)
  shot('help-lists-g-p')
  check('E4 the help lists g p with what it does', /g p\s+collect the pages saved on your iPhone/.test(help), (help.split('\n').find(l => /g p/.test(l)) || help.slice(0, 200)).trim())
  await k('Escape', 800)
  const readme = fs.readFileSync(path.join(ROOT, 'README.md'), 'utf8')
  check('E5 README has a "Save from your iPhone" section that says what was not run on a phone', /## Save from your iPhone/.test(readme) && /never been run on an iPhone/.test(readme))
  await quit(app)
}

// The same two things a phone does, in WebKit: Safari's engine. Every other stage runs the
// page script in Chromium; this one answers whether it also runs where it is meant to.
async function stageWebkit () {
  console.log('\n— webkit: the page script and the guide in Safari\'s engine —')
  const home = process.env.WEBKIT_HOME || path.join(os.homedir(), '.local', 'webkit')
  const launcher = path.join(home, 'minibrowser.sh')
  let webkit = null
  try { webkit = createRequire(home + path.sep)('playwright-core').webkit } catch { webkit = null }
  check('W0 a WebKit build is installed here (bash scripts/sandbox-x-env.sh --webkit)', Boolean(webkit) && fs.existsSync(launcher), home)
  if (!webkit || !fs.existsSync(launcher)) return

  const site = await startSite()
  const app = await boot(5)
  const till = await openTill(app.term, 'webkit-collect-screen')
  check('W1 the code is read off the window', CODE.test(till.code), till.code.slice(0, 50))
  if (!CODE.test(till.code)) { await site.close(); await quit(app); return }

  // Headed, on the probe's display, beside the app. Never headless.
  const browser = await webkit.launch({ headless: false, executablePath: launcher, env: { ...process.env, DISPLAY } })
  const toFront = async () => {
    const wid = env.x('search', '--onlyvisible', '--name', 'Playwright').trim().split('\n').filter(Boolean).pop()
    if (wid) { env.x('windowmove', wid, '1040', '20'); env.x('windowactivate', '--sync', wid); await sleep(600) }
    return Boolean(wid)
  }
  try {
    const page = await (await browser.newContext({ viewport: { width: 420, height: 760 } })).newPage()
    await page.goto(site.url('article-one'))
    const facts = await page.evaluate(() => ({ ua: navigator.userAgent, subtle: Boolean(window.crypto && crypto.subtle), gzip: typeof CompressionStream }))
    const visible = await toFront()
    shot('webkit-article', true)
    check('W2 the article is open in a headed WebKit window on the display', visible && /AppleWebKit/.test(facts.ua) && !/Chrome|Chromium/.test(facts.ua) && facts.subtle,
      `WebKit ${browser.version()} · ${facts.ua.replace(/^.*\) /, '')} · crypto ${facts.subtle} · CompressionStream ${facts.gzip}`)

    const none = await page.evaluate(sealing(''))
    check('W3 with no computer known the script refuses in words', typeof none === 'string' && /^No Wire Copy computer known yet/.test(none), String(none).slice(0, 70))

    const envelope = await page.evaluate(sealing(till.code))
    let parsed = {}
    try { parsed = JSON.parse(envelope) } catch {}
    check('W4 the script seals the page in WebKit, and the envelope holds none of the page',
      typeof envelope === 'string' && envelope.startsWith('{') && parsed.to?.length === 1 && hidden(envelope, ['ZQXPHONE', 'Harbour Dredging', 'council voted', '127.0.0.1']),
      `${String(envelope).length} chars, to ${parsed.to?.length}, ${parsed.z}`)
    const taken = await post(till.code, String(envelope))
    const shown = await pollTermText(app.term, 'ZQXPHONE-TITLE Harbour Dredging Plan Approved', 12000)
    shot('webkit-collected')
    check('W5 the computer takes what WebKit sealed and shows its title', taken.text === 'TAKEN' && shown.ok, taken.text)

    // Both computers known: one envelope, two recipients - the key wrapping loop in WebKit.
    const fake = till.code.replace(/\/C\/([A-Z2-7]{12})\//, '/C/AAAAAAAAAAAA/')
    const two = await page.evaluate(sealing(till.code + '\n' + till.code + '\n' + fake + '\nnot a code'))
    let twoParsed = {}
    try { twoParsed = JSON.parse(two) } catch {}
    check('W6 a repeated line and a line that is not a code are ignored', twoParsed.to?.length === 1, `to ${twoParsed.to?.length}`)

    // The guide, as the phone's camera would open it: a plain-http page on the local network.
    await page.goto(till.code.replace(/^HTTP:/, 'http:'))
    const text = (await page.evaluate(() => document.body.innerText)).replace(/\s+/g, ' ')
    const fits = await page.evaluate(() => ({ w: document.documentElement.scrollWidth, v: window.innerWidth }))
    await toFront()
    shot('webkit-guide', true)
    check('W7 the guide shows in WebKit and fits the width', /is ready/.test(text) && /Wire Copy Checkout/.test(text) && /Match Text/.test(text) && fits.w <= fits.v + 1, `${fits.w}px in ${fits.v}px`)
    await page.locator('#copy').click()
    const said = await page.evaluate(() => { const n = document.getElementById('copied'); return n.hidden ? '' : n.textContent })
    await page.locator('#copy-pattern').click()
    const saidPattern = await page.evaluate(() => { const n = document.getElementById('pattern-copied'); return n.hidden ? '' : n.textContent })
    await sleep(900)
    shot('webkit-guide-copied', true)
    check('W8 both copy buttons answer Copied in WebKit', said === 'Copied' && saidPattern === 'Copied', `script "${said}", pattern "${saidPattern}"`)
    // The same page is not https: there the script must say so rather than fail in silence.
    const plain = await page.evaluate(sealing(till.code))
    check('W9 on a page that is not https the script says so and saves nothing', typeof plain === 'string' && /not an https page/.test(plain), String(plain).slice(0, 80))
  } finally {
    await browser.close().catch(() => {})
    await site.close()
  }
  await k('Escape', 1200)
  await quit(app)
}

// Every TCP socket on this machine that is listening on an address other than this
// machine's own loopback: "port@address". Read from the kernel, not asked of the app.
function outsideListeners () {
  const found = new Set()
  for (const file of ['/proc/net/tcp', '/proc/net/tcp6']) {
    let text = ''
    try { text = fs.readFileSync(file, 'utf8') } catch { continue }
    for (const line of text.split('\n').slice(1)) {
      const f = line.trim().split(/\s+/)
      if (f.length < 4 || f[3] !== '0A') continue // 0A = listening
      const [addr, port] = f[1].split(':')
      const loopback = addr === '0100007F' || addr === '00000000000000000000000001000000' || addr === '0000000000000000FFFF00000100007F'
      if (!loopback) found.add(`${parseInt(port, 16)}@${addr}`)
    }
  }
  return found
}

// The route with nothing to scan. Two folders stand in for what cannot exist here: one
// for the Shortcuts folder of iCloud Drive (which a Mac and a phone both see), one per
// computer for Downloads (where AirDrop puts what it receives).
async function stageAirdrop () {
  console.log('\n— airdrop: no code, nothing listening; what lands in Downloads is collected —')
  const cloud = path.join(base, 'icloud-drive-shortcuts')
  fs.mkdirSync(cloud, { recursive: true })
  const downloads = n => { const d = path.join(base, `computer-${n}`, 'Downloads'); fs.mkdirSync(d, { recursive: true }); return d }
  const route = n => ({ WIRECOPY_PHONE_ICLOUD: cloud, WIRECOPY_PHONE_INBOX: downloads(n) })
  const scriptFile = path.join(cloud, 'Wire Copy', 'save-script.txt')
  const cardsIn = text => text.split('\n').filter(l => /^WIRECOPY\/[A-Z2-7]{104}\/[A-Z0-9-]{1,16}$/.test(l))
  // What the Save shortcut does on this route: the file, whole, is the script.
  const whole = script => `new Promise(resolve => { window.completion = resolve;\n${script}\n})`
  // What AirDrop does: the file appears in the receiving computer's Downloads.
  const airdrop = (file, n) => fs.copyFileSync(file, path.join(downloads(n), path.basename(file)))
  const openCollect = async (term, label) => {
    env.activate('^Wire Copy$'); await sleep(300)
    await k('g', 250); await k('p', 1800)
    const seen = await pollTermText(term, 'Collect from your iPhone', 15000)
    const png = shot(label)
    let code = ''
    try { code = execFileSync('zbarimg', ['--raw', '-q', png]).toString().trim() } catch { code = '' }
    return { ok: seen.ok, text: seen.txt.replace(/\s+/g, ' '), code }
  }
  let site = await startSite()

  // 1. g p on a computer the phone can see through iCloud Drive.
  const before = outsideListeners()
  let app = await boot(6, route(6))
  const first = await openCollect(app.term, 'airdrop-collect-screen')
  const name = (first.text.match(/This computer: ([A-Z0-9-]+)/) || [])[1] || ''
  check('A1 g p shows the two AirDrop steps and no code to scan',
    first.ok && /run Wire Copy Checkout/.test(first.text) && /Tap this computer in the AirDrop list/.test(first.text) && /through iCloud Drive/.test(first.text) && first.code === '',
    first.code ? 'a code was decoded: ' + first.code.slice(0, 40) : first.text.slice(0, 200))
  const during = [...outsideListeners()].filter(x => !before.has(x))
  check('A2 with the screen up nothing new listens on the network', during.length === 0, during.join(' ') || 'no new listener')

  // 2. What the phone will read.
  const published = fs.existsSync(scriptFile) ? fs.readFileSync(scriptFile, 'utf8') : ''
  const cards = cardsIn(published)
  check('A3 the iCloud folder holds the script with this computer\'s card in it, and only that: a name and a public key',
    cards.length === 1 && name.length > 0 && cards[0].endsWith('/' + name) && !published.includes(PLACEHOLDER) && /^[\x00-\x7f]*$/.test(published) && !/\b\d{1,3}(\.\d{1,3}){3}\b/.test(cards.join('')),
    cards.length ? cards.map(c => c.slice(0, 22) + '…' + c.slice(c.lastIndexOf('/'))).join(' ') : 'no card; file ' + (published ? published.length + ' chars' : 'missing'))

  // 3. Save: the file run as it is, in the page.
  const page = await phoneOpen(site.url('article-one'))
  const envelope = String(await page.eval(whole(published || 'completion("the script file is missing")')))
  let parsed = {}
  try { parsed = JSON.parse(envelope) } catch {}
  shot('airdrop-phone-sealed', true)
  check('A4 the file, run as it is, seals the page for this computer, and the sealed file holds none of the page',
    envelope.startsWith('{') && parsed.to?.length === 1 && hidden(envelope, ['ZQXPHONE', 'Harbour Dredging', 'council voted', '127.0.0.1']),
    `${envelope.length} chars, to ${parsed.to?.length}, ${parsed.z || envelope.slice(0, 60)}`)
  const sealedOne = path.join(cart, 'wirecopy-20261129-101500.txt') // the name the shortcut gives it
  fs.writeFileSync(sealedOne, envelope)

  // 4. Checkout: AirDrop it to this computer.
  airdrop(sealedOne, 6)
  const landed = await pollTermText(app.term, 'ZQXPHONE-TITLE Harbour Dredging Plan Approved', 25000)
  shot('airdrop-collected')
  check('A5 dropped into Downloads, the page shows on the Collect screen and its file is removed from Downloads',
    landed.ok && /1 page collected/.test(landed.txt) && !fs.existsSync(path.join(downloads(6), path.basename(sealedOne))),
    fs.readdirSync(downloads(6)).join(' ') || 'Downloads is empty')
  fs.unlinkSync(sealedOne) // the phone's Delete Files, after its owner's OK

  // 5. What is not a sealed page is none of Wire Copy's business.
  fs.writeFileSync(path.join(downloads(6), 'wirecopy-notes.txt'), 'notes of my own, not a sealed page')
  fs.writeFileSync(path.join(downloads(6), 'holiday.txt'), '{"v":1,"id":"not ours to read"}')
  await sleep(9000)
  const kept = fs.readdirSync(downloads(6)).sort().join(' ')
  check('A6 a wirecopy- file that is not a sealed page stays, and so does every other file', kept === 'holiday.txt wirecopy-notes.txt', kept)

  // 6. The set-up steps, read here while the shortcuts are built on the phone.
  env.activate('^Wire Copy$'); await k('Return', 1500)
  const steps1 = await termText(app.term)
  shot('airdrop-setup-steps')
  for (let i = 0; i < 14; i++) await k('j', 120)
  await sleep(600)
  const steps2 = await termText(app.term)
  shot('airdrop-setup-steps-further')
  const all = steps1 + ' ' + steps2
  const range = t => (t.match(/lines (\d+)–(\d+) of (\d+)/) || []).slice(1, 4).join(',')
  check('A7 Enter shows the set-up steps: the script file to read, the cart on the phone, the AirDrop and delete steps',
    /Set up your iPhone/.test(steps1) && /Wire Copy\/save-script\.txt/.test(all) && /On My iPhone/.test(all) && /AirDrop — Contents of Folder/.test(all) && /Delete Immediately/.test(all) && /wirecopy- then Current Date/.test(all))
  check('A7b j moves down through the steps', range(steps1) !== '' && range(steps1) !== range(steps2), `${range(steps1)} → ${range(steps2)}`)
  await k('Escape', 1200)
  const back = await termText(app.term)
  await k('Escape', 2000)
  const left = await termText(app.term)
  shot('airdrop-after-escape')
  check('A8 Esc goes back to the Collect screen, Esc again leaves it and the status line says what was collected',
    /Tap this computer in the AirDrop list/.test(back) && !/AirDrop list/.test(left) && /1 page collected from your phone/.test(left), left.slice(-160))

  // 7. It is in the Reading List and opens with what the phone saw. The site is shut
  //    first, so the text on screen can only be what was handed over.
  await site.close()
  for (let i = 0; i < 3; i++) await k('Escape', 900)
  await k('2'); await k('Return', 2500)
  const list = await pollTermText(app.term, 'ZQXPHONE-TITLE Harbour Dredging Plan Approved', 12000)
  shot('airdrop-reading-list')
  await k('Down', 800)
  await k('Return', 5000)
  const read = await pollTermText(app.term, 'ZQXPHONE-BODY-01', 15000)
  shot('airdrop-article-open')
  const body = read.txt.replace(/\s+/g, ' ')
  check('A9 the Reading List has the page and Enter opens it with the text the phone saw, with the site shut',
    list.ok && /Reading List \(1 item\)/.test(list.txt.replace(/\s+/g, ' ')) && read.ok && /ended a dispute|ending a dispute/.test(body), body.slice(0, 160))
  await quit(app)
  site = await startSite()

  // 8. Handed over while Wire Copy was closed: taken at the next start, no screen opened.
  const pageTwo = await phoneOpen(site.url('article-two'))
  const sealedTwo = path.join(cart, 'wirecopy-20261129-111500.txt')
  fs.writeFileSync(sealedTwo, String(await pageTwo.eval(whole(published))))
  airdrop(sealedTwo, 6)
  app = await boot(6, route(6))
  let waited = 0
  while (fs.existsSync(path.join(downloads(6), path.basename(sealedTwo))) && waited < 30000) { await sleep(1000); waited += 1000 }
  const told = await pollTermText(app.term, '1 page collected from your phone', 30000)
  const startText = told.txt.replace(/\s+/g, ' ')
  shot('airdrop-taken-at-start')
  await k('2'); await k('Return', 2500)
  const listTwo = await pollTermText(app.term, 'ZQXPHONE-TITLE Library Opening Hours Extended', 12000)
  shot('airdrop-reading-list-two')
  check('A10 a page handed over while the app was closed is filed at the next start and its file removed',
    !fs.existsSync(path.join(downloads(6), path.basename(sealedTwo))) && listTwo.ok && /Reading List \(2 items\)/.test(listTwo.txt.replace(/\s+/g, ' ')),
    `file gone after ${waited} ms; ${listTwo.txt.replace(/\s+/g, ' ').slice(0, 80)}`)
  check('A10b the status line says so without any screen being opened', told.ok, startText.slice(-140))
  fs.unlinkSync(sealedTwo)

  // 8b. Handed over with the Reading List on screen: it appears there with no key pressed.
  //     The start-up line is let lapse first (a key redraws it away), so the line read
  //     below can only be about this page.
  await sleep(9000)
  await k('Down', 1200)
  const quietList = (await termText(app.term)).replace(/\s+/g, ' ')
  const pageThree = await phoneOpen(site.url('article-one'))
  const sealedThree = path.join(cart, 'wirecopy-20261129-114500.txt')
  fs.writeFileSync(sealedThree, String(await pageThree.eval(whole(published))))
  airdrop(sealedThree, 6)
  const grew = await pollTermText(app.term, 'Reading List (3 items)', 25000)
  const said = await pollTermText(app.term, '1 page collected from your phone', 10000)
  await phoneToFront('^Wire Copy$')
  shot('airdrop-arrives-in-open-list')
  check('A10c with the Reading List on screen a page handed over appears in it and the status line says so, no key pressed',
    !/collected from your phone/.test(quietList) && /Reading List \(2 items\)/.test(quietList) && grew.ok && said.ok && /Reading List \(3 items\)/.test(said.txt.replace(/\s+/g, ' ')),
    said.txt.replace(/\s+/g, ' ').slice(0, 120) + ' … ' + said.txt.replace(/\s+/g, ' ').slice(-150))
  fs.unlinkSync(sealedThree)
  await quit(app)

  // 9. A second computer on the same iCloud account: it adds its card and keeps the first.
  //    Its Collect screen is opened over the Reading List this time.
  app = await boot(7, route(7))
  env.activate('^Wire Copy$'); await sleep(300)
  await k('2'); await k('Return', 2500)
  const emptyList = (await termText(app.term)).replace(/\s+/g, ' ')
  const second = await openCollect(app.term, 'airdrop-second-computer')
  const publishedTwo = fs.existsSync(scriptFile) ? fs.readFileSync(scriptFile, 'utf8') : ''
  const cardsTwo = cardsIn(publishedTwo)
  check('A11 the second computer adds its card to the same file and keeps the first; its screen counts two',
    cardsTwo.length === 2 && cardsTwo.includes(cards[0]) && /2 computers in all/.test(second.text), `${cardsTwo.length} cards`)
  // The page sealed when only the first computer was known, AirDropped here by mistake.
  const stray = path.join(cart, 'wirecopy-20261129-121500.txt')
  fs.writeFileSync(stray, envelope)
  airdrop(stray, 7)
  const strayShown = await pollTermText(app.term, 'sealed for another computer', 25000)
  shot('airdrop-second-left-for-another')
  check('A12 a page sealed only for the other computer is left in Downloads, and the screen says so',
    strayShown.ok && fs.existsSync(path.join(downloads(7), path.basename(stray))) && !/pages? collected/.test(strayShown.txt), strayShown.txt.replace(/\s+/g, ' ').slice(0, 200))
  // A page saved now is sealed for both, and this computer takes it.
  const pageBoth = await phoneOpen(site.url('article-two'))
  const both = String(await pageBoth.eval(whole(publishedTwo)))
  let bothParsed = {}
  try { bothParsed = JSON.parse(both) } catch {}
  const sealedBoth = path.join(cart, 'wirecopy-20261129-131500.txt')
  fs.writeFileSync(sealedBoth, both)
  airdrop(sealedBoth, 7)
  const bothShown = await pollTermText(app.term, 'ZQXPHONE-TITLE Library Opening Hours Extended', 25000)
  shot('airdrop-second-collected')
  check('A13 with two cards in the file a page is sealed for both, and the second computer takes it',
    bothParsed.to?.length === 2 && bothShown.ok && !fs.existsSync(path.join(downloads(7), path.basename(sealedBoth))), `to ${bothParsed.to?.length}`)
  await k('Escape', 1500)
  const behind = await pollTermText(app.term, 'Reading List (1 item)', 8000)
  shot('airdrop-second-list-behind')
  check('A13b leaving the Collect screen, the Reading List behind it already shows the page',
    /Reading List/.test(emptyList) && !/ZQXPHONE-TITLE/.test(emptyList) && behind.ok && /ZQXPHONE-TITLE Library Opening Hours Extended/.test(behind.txt.replace(/\s+/g, ' ')),
    behind.txt.replace(/\s+/g, ' ').slice(0, 160))
  await quit(app)

  // 10. The same script in WebKit, when one is installed here.
  const webkitHome = process.env.WEBKIT_HOME || path.join(os.homedir(), '.local', 'webkit')
  let webkit = null
  try { webkit = createRequire(webkitHome + path.sep)('playwright-core').webkit } catch { webkit = null }
  if (webkit && fs.existsSync(path.join(webkitHome, 'minibrowser.sh'))) {
    const browser = await webkit.launch({ headless: false, executablePath: path.join(webkitHome, 'minibrowser.sh'), env: { ...process.env, DISPLAY } })
    try {
      const wk = await (await browser.newContext({ viewport: { width: 420, height: 760 } })).newPage()
      await wk.goto(site.url('article-one'))
      const sealedInWebkit = String(await wk.evaluate(whole(publishedTwo)))
      let wkParsed = {}
      try { wkParsed = JSON.parse(sealedInWebkit) } catch {}
      check('A14 the published file, run as it is in a headed WebKit window, seals the page for both computers', wkParsed.to?.length === 2 && wkParsed.v === 1, `WebKit ${browser.version()}, to ${wkParsed.to?.length}`)
    } finally {
      await browser.close().catch(() => {})
    }
  } else {
    console.log('   note: no WebKit here (bash scripts/sandbox-x-env.sh --webkit) - the published file was run in Chromium only')
  }

  // 11. A computer the phone cannot see through iCloud Drive: the code screen, and why.
  const quiet = outsideListeners()
  app = await boot(8, { WIRECOPY_PHONE_INBOX: downloads(8) })
  const plain = await openCollect(app.term, 'airdrop-no-icloud-code-screen')
  const opened = [...outsideListeners()].filter(x => !quiet.has(x))
  check('A15 with no iCloud Drive folder g p shows the code to scan, says why, and only then is something listening',
    CODE.test(plain.code) && /No iCloud Drive folder on this computer/.test(plain.text) && opened.length === 1, `${plain.code.slice(0, 30)}… · listening: ${opened.join(' ') || 'nothing'}`)
  await k('Escape', 1500)
  await site.close()
  await quit(app)
}

const run = { collect: stageCollect, guide: stageGuide, entry: stageEntry, airdrop: stageAirdrop, webkit: stageWebkit }
try {
  for (const s of stages) await run[s]()
} catch (err) {
  check('probe ran to the end', false, String(err && err.stack || err))
} finally {
  env.down()
}
console.log(`\nphone's files: ${cart}\nrepo: ${ROOT}`)
process.exit(summary() ? 1 : 0)
