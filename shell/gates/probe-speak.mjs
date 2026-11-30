// Reading aloud (workspace-76pwr), driven the way a person uses it and judged by what a
// person would hear: the real headed shell (never headless) on Xvfb, real keys, a real
// speech program (espeak-ng) speaking into a real sound server (PulseAudio with a null
// sink, because a container has no sound card), a recording of what came out of it, and
// a transcriber (faster-whisper) turning the recording back into words. Every screen is
// shot to gates/out/speak-NN-*.png for a person to read.
//
//   --read (default) Shift+F reads from where the reader is: sound within two seconds, the
//             words of the article in order, the marker on the paragraph being spoken and
//             moving when the voice does; < > change the rate; j k skip; Shift+F, Space, leaving
//             the article and quitting all make it stop
//   --none    a computer with no speech program, and one with a speech program but no
//             sound: one line each, and the marker does not run through the article
//   --mac     the macOS path, with a stand-in for say (fixtures/speak/say-stand-in.sh):
//             which voice is asked for, the Settings row, a voice that fails, a voice
//             that says nothing
//   --document a private document is read aloud, and its words are on no command line
//   --speed   how fast it is (workspace-njoda), timed from the sound server's own record of
//             each sound stream opening and closing: the key to the first sound, the gap
//             between one paragraph and the next, the gap after a skip; a voice list that
//             is slow to come back is not waited for, the first time or after; a better
//             voice installed while the app is open is picked up at the next paragraph
//   --all     all five
//   --offline with any stage: the app runs with the network cable pulled (gates/nonet.c)
//
// NOT covered, and it cannot be from here: macOS's say itself and its voices. --mac shows
// what Wire Copy asks of say and what it does with the answers, against a stand-in.
//
// Needs: bash scripts/sandbox-x-env.sh --audio
// Run from shell/: source ~/.local/bin/x-env.sh && node gates/probe-speak.mjs [stage] [--offline] [--no-build]
import { execFileSync, spawn, spawnSync } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import os from 'node:os'
import path from 'node:path'
import { Env, attach, pollTermText, sleep, buildTui, check, summary, SHELL_DIR } from './lib.mjs'

const argv = process.argv.slice(2)
const want = s => argv.includes('--all') || argv.includes('--' + s)
const stages = ['read', 'none', 'mac', 'document', 'speed'].filter(want)
if (stages.length === 0) stages.push('read')

const FIX = path.join(SHELL_DIR, 'gates', 'fixtures', 'speak')
const DOCS = path.join(SHELL_DIR, 'gates', 'fixtures', 'documents')
const OUT = path.join(SHELL_DIR, 'gates', 'out')
const DISPLAY = process.env.PROBE_DISPLAY || ':93'
const CDP_PORT = Number(process.env.PROBE_CDP || 9361)
const PKGS = path.join(os.homedir(), '.local', 'apt', 'pkgs')
const TRIPLE = `${os.arch() === 'arm64' ? 'aarch64' : 'x86_64'}-linux-gnu`
const PYTHON = path.join(os.homedir(), '.local', 'speech-check', 'bin', 'python')
const CHECKER = path.join(SHELL_DIR, 'gates', 'speech-check.py')
const pulseModules = (() => {
  const lib = path.join(PKGS, 'usr', 'lib')
  const dir = fs.existsSync(lib) ? fs.readdirSync(lib).filter(n => n.startsWith('pulse-')).sort().pop() : null
  return dir ? path.join(lib, dir, 'modules') : ''
})()
const SOUND_LIBS = [path.join(PKGS, 'usr', 'lib', TRIPLE, 'pulseaudio'), pulseModules].join(':')
const soundEnv = { LD_LIBRARY_PATH: `${SOUND_LIBS}:${process.env.LD_LIBRARY_PATH || ''}`, ESPEAK_DATA_PATH: path.join(PKGS, 'usr', 'lib', TRIPLE) }
const have = bin => spawnSync('bash', ['-c', `command -v ${bin}`], { env: process.env }).status === 0

const installed = have('espeak-ng') && have('pulseaudio') && have('parec') && fs.existsSync(PYTHON) && pulseModules !== ''
check('S0 a speech program, a sound server and a transcriber are installed here (bash scripts/sandbox-x-env.sh --audio)', installed,
  `espeak-ng ${have('espeak-ng')}, pulseaudio ${have('pulseaudio')}, parec ${have('parec')}, transcriber ${fs.existsSync(PYTHON)}`)
if (!installed) { summary(); process.exit(1) }
if (!argv.includes('--no-build')) buildTui('Release')

// Short on purpose: a UNIX socket's path may not pass 107 characters.
const base = fs.mkdtempSync(path.join(os.tmpdir(), 'wc-speak-'))
for (const old of fs.readdirSync(OUT).filter(n => /^speak-.*\.png$/.test(n))) fs.unlinkSync(path.join(OUT, old))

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

// ── the sound server: plays to nowhere at the right speed, and can be recorded ──
const snd = path.join(base, 'snd')
fs.mkdirSync(snd, { recursive: true })
const PULSE_SERVER = `unix:${path.join(snd, 'sock')}`
const pulse = spawn('pulseaudio', ['-n', '--daemonize=no', '--exit-idle-time=-1', '--use-pid-file=no', `--log-target=file:${path.join(snd, 'pulse.log')}`,
  `--dl-search-path=${pulseModules}`, '--load=module-null-sink sink_name=wc', `--load=module-native-protocol-unix socket=${path.join(snd, 'sock')} auth-anonymous=1`],
{ stdio: 'ignore', env: { ...process.env, ...soundEnv, XDG_RUNTIME_DIR: snd, PULSE_RUNTIME_PATH: snd } })
const sndEnv = { ...process.env, ...soundEnv, PULSE_SERVER }
for (let i = 0; i < 40 && !fs.existsSync(path.join(snd, 'sock')); i++) await sleep(250)
const pactl = (...args) => spawnSync('pactl', args, { env: sndEnv }).stdout.toString()
check('S0b the sound server is up, with a sink that goes nowhere', /Default Sink: wc/.test(pactl('info')), pactl('info').split('\n').filter(l => /Sink|Server Name/.test(l)).join(' · '))

// How many programs are playing sound right now.
const playing = () => pactl('list', 'short', 'sink-inputs').split('\n').filter(Boolean).length
async function waitPlaying (wantPlaying, timeoutMs) {
  const t0 = Date.now()
  while (Date.now() - t0 < timeoutMs) {
    if ((playing() > 0) === wantPlaying) return Date.now() - t0
    await sleep(40)
  }
  return -1
}
let recNo = 0
function record (name) {
  const file = path.join(base, `rec-${String(++recNo).padStart(2, '0')}-${name}.wav`)
  const proc = spawn('parec', ['-d', 'wc.monitor', '--file-format=wav', '--latency-msec=30', file], { stdio: 'ignore', env: sndEnv })
  return {
    file,
    async stop () {
      proc.kill('SIGINT')
      for (let i = 0; i < 20 && proc.exitCode === null; i++) await sleep(100)
      return file
    }
  }
}
const heard = file => execFileSync(PYTHON, [CHECKER, 'transcribe', file], { env: { ...process.env, HF_HUB_DISABLE_PROGRESS_BARS: '1' }, stdio: ['ignore', 'pipe', 'ignore'] }).toString().trim()
const level = file => JSON.parse(execFileSync(PYTHON, [CHECKER, 'level', file]).toString())
// Every stretch of quiet between two stretches of sound, at least so many milliseconds long.
const silencesIn = (file, ms) => JSON.parse(execFileSync(PYTHON, [CHECKER, 'silences', file, String(ms)]).toString())
const median = xs => { const sorted = [...xs].sort((a, b) => a - b); return sorted.length ? sorted[Math.floor(sorted.length / 2)] : -1 }
// The sound server's own record of every sound stream opening and closing. Each line is
// stamped with its time as it arrives, by a process of its own, so a probe that is busy
// sending a key cannot blur the times.
function watchStreams () {
  const lines = []
  const proc = spawn('bash', ['-c', `pactl subscribe | "${PYTHON}" "${CHECKER}" stamp`], { env: sndEnv, stdio: ['ignore', 'pipe', 'ignore'], detached: true })
  let buf = ''
  proc.stdout.on('data', d => { buf += d; let i; while ((i = buf.indexOf('\n')) >= 0) { lines.push(buf.slice(0, i)); buf = buf.slice(i + 1) } })
  return {
    // The streams that carried speech, oldest first: { from, to } in milliseconds since
    // 1970. A speech program also opens a stream for an instant as it starts; those are
    // left out.
    speech () {
      const open = new Map()
      const out = []
      for (const l of lines) {
        const m = /^(\d+) Event '(new|remove)' on sink-input #(\d+)/.exec(l)
        if (!m) continue
        const t = Number(m[1])
        if (m[2] === 'new') open.set(m[3], t)
        else if (open.has(m[3])) { const from = open.get(m[3]); open.delete(m[3]); if (t - from > 150) out.push({ from, to: t }) }
      }
      for (const from of open.values()) out.push({ from, to: null })
      return out.sort((a, b) => a.from - b.from)
    },
    stop () { try { process.kill(-proc.pid, 'SIGKILL') } catch {} }
  }
}
const count = (text, words) => words.filter(w => new RegExp(`\\b${w}`).test(text))

const env = new Env({ display: DISPLAY, cdpPort: CDP_PORT, isolateData: false, screen: '1500x950x24' })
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
const shot = name => {
  const file = `speak-${String(++shotNo).padStart(2, '0')}-${name}`
  let wid = ''
  try { wid = env.x('search', '--name', '^Wire Copy$').trim().split('\n')[0] } catch {}
  if (wid) env.shotWindow(file, wid); else env.shot(file)
  return path.join(OUT, file + '.png')
}
const rawText = async term => await term.eval('window.__termText()').catch(() => '')
const flat = async term => (await rawText(term)).replace(/\s+/g, ' ')
// The words on the lines the reader has marked: the paragraph it says is being read.
const marked = async term => (await rawText(term)).split('\n').filter(l => l.includes('▎')).join(' ').replace(/[▎▌]/g, ' ').replace(/\s+/g, ' ').trim()
async function untilMarked (term, word, timeoutMs) {
  const t0 = Date.now()
  let now = ''
  while (Date.now() - t0 < timeoutMs) {
    now = await marked(term)
    if (now.includes(word)) return { ok: true, ms: Date.now() - t0, text: now }
    await sleep(60)
  }
  return { ok: false, ms: -1, text: now }
}
const k = async (key, wait = 600) => { env.key(key); await sleep(wait) }
// A key, pressed: when the tool that sends it was started, and when it returned. The key
// went down somewhere between the two - and the app can now answer a key before the
// tool has returned - so a time after a key is a range: at least (counted from the
// return) and at most (counted from the start).
function pressed (key) {
  const before = Date.now()
  env.x('keydown', key)
  const after = Date.now()
  env.x('keyup', key)
  return { before, after }
}
const since = (press, t) => ({ least: Math.max(0, t - press.after), most: t - press.before })
const range = r => r.most < 0 ? 'never' : `${r.least}-${r.most} ms`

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
const settingsOf = n => {
  try {
    const kept = JSON.parse(fs.readFileSync(path.join(base, `computer-${n}`, 'xdg', 'WireCopy', 'settings.json'), 'utf8')).Settings || {}
    return Object.fromEntries(Object.entries(kept).map(([key, entry]) => [key, entry.Value]))
  } catch { return {} }
}
let displayUp = false
async function boot (n, extra = {}) {
  if (!displayUp) { await env.up(); displayUp = true }
  const shell = env.launchShell({ ...cableEnv(), ...soundEnv, PULSE_SERVER, ...computer(n), ...extra })
  const term = await attach(CDP_PORT, 'term.html', 'terminal pane')
  await pollTermText(term, 'Go to URL', 30000)
  await sleep(2500)
  const wid = env.activate('^Wire Copy$')
  env.x('windowmove', wid, '0', '0'); await sleep(900)
  return { shell, term }
}
async function quit ({ shell, term }) {
  term.close()
  try { process.kill(-shell.pid, 'SIGTERM') } catch {}
  for (let i = 0; i < 40 && shell.exitCode === null; i++) await sleep(250)
  for (let i = 0; i < 40; i++) {
    if (!(await fetch(`http://127.0.0.1:${CDP_PORT}/json`).then(r => r.ok).catch(() => false))) break
    await sleep(250)
  }
  await sleep(800)
}

// The article, served on this machine only.
function startSite () {
  const server = http.createServer((req, res) => {
    const name = req.url.replace(/^\//, '').split('?')[0]
    if (name === 'long') {
      // Three thousand paragraphs: does a long article take longer to start speaking?
      const paragraphs = Array.from({ length: 3000 }, (_, i) => `<p>Paragraph ${i + 1} of the long report says that the river rose again on day ${i + 1} and that nothing else of note happened in the town.</p>`)
      res.setHeader('content-type', 'text/html; charset=utf-8')
      res.end(`<!doctype html><html lang="en"><head><meta charset="utf-8"><title>A Very Long Report About The River</title></head><body><main><article><h1>A Very Long Report About The River</h1>${paragraphs.join('\n')}</article></main></body></html>`)
      return
    }
    const file = path.join(FIX, name + '.html')
    if (!/^[a-z-]+$/.test(name) || !fs.existsSync(file)) { res.statusCode = 404; res.end('no'); return }
    res.setHeader('content-type', 'text/html; charset=utf-8')
    res.end(fs.readFileSync(file))
  })
  return new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve({
    url: n => `http://127.0.0.1:${server.address().port}/${n}`,
    close: () => new Promise(done => { server.closeAllConnections(); server.close(done) })
  })))
}
// Keystrokes can be lost while the machine is busy, so opening a URL is retried.
// settle false: come back the moment the article is on screen, without the usual pauses
// (for pressing a key before the app has had time to do anything else).
async function openInReader (term, url, waitFor = 'The market opens early', settle = true) {
  let r = { ok: false, txt: '' }
  for (let attempt = 0; attempt < 3 && !r.ok; attempt++) {
    if (attempt) { await k('Escape', 600) }
    await k('o', 900)
    env.type('http:/'); await sleep(200); env.type(url.slice('http:/'.length)); await sleep(500)
    if (settle) {
      await k('Return', 3500)
      await k('r', 1200) // the reader view, whichever view the page opened in
      r = await pollTermText(term, waitFor, 25000)
    } else {
      env.key('Return')
      r = await pollTermText(term, waitFor, 3000)
      if (!r.ok) { env.key('r'); r = await pollTermText(term, waitFor, 20000) }
    }
  }
  if (settle) await sleep(800)
  return r
}

const P1 = ['market', 'monday', 'farmers', 'bread', 'apples', 'cheese', 'square', 'street', 'food']
const P2 = ['children', 'football', 'park', 'school', 'parents', 'benches', 'weather', 'dinner', 'coffee']
const P3 = ['river', 'rain', 'fishermen', 'water', 'boats', 'safe', 'friday']
const P5 = ['baker', 'hill', 'chocolate', 'cake', 'saturday', 'customers', 'sugar', 'milk']
const WORDS = { p2: 37, p3: 38 } // words in the paragraph, for the measured rate

async function stageRead () {
  console.log('\n— read: Shift+F reads aloud; the marker follows the voice; rate, skip, stop —')
  const site = await startSite()
  const app = await boot(1)
  const opened = await openInReader(app.term, site.url('article'))
  shot('article-before')
  check('R0 the article is open in the reader and nothing is speaking', opened.ok && playing() === 0, (await flat(app.term)).slice(0, 120))

  // 1. Shift+F: sound within two seconds, starting with the headline (the reader is at the top).
  const recTitle = record('title')
  await sleep(700)
  const pressed = Date.now()
  env.key('F')
  const began = await waitPlaying(true, 6000)
  const keyCost = Date.now() - pressed - began // xdotool's own time, not the app's
  await sleep(500)
  shot('reading-headline')
  const onFirst = await untilMarked(app.term, 'market opens', 20000)
  const titleFile = await recTitle.stop()
  const recOne = record('paragraph-one')
  const startText = await flat(app.term)
  shot('reading-first-paragraph')
  const titleHeard = heard(titleFile)
  check('R1 Shift+F starts the voice: sound within two seconds of the key', began >= 0 && began < 2000, `${began} ms after the key was sent (the key itself took ${keyCost} ms)`)
  check('R2 the status line says it is reading aloud, with what and how fast, and how to stop',
    /Reading aloud/.test(startText) && /espeak-ng/.test(startText) && /190 wpm/.test(startText) && /Shift\+F:stop/.test(startText), startText.slice(-200))
  check('R3 it began with the headline, and the marker then went to the first paragraph',
    onFirst.ok && count(titleHeard, ['seven', 'days', 'small', 'town', 'sea']).length >= 3 && count(titleHeard, ['apples', 'cheese', 'street', 'food']).length === 0, `heard: "${titleHeard}" · marked: "${onFirst.text.slice(0, 60)}"`)

  // 2. The marker moves when the voice does: each recording is cut at the moment the
  //    marker moved, and holds that paragraph's words and not the end of the next.
  const onSecond = await untilMarked(app.term, 'Children play football', 40000)
  const oneFile = await recOne.stop()
  const recTwo = record('paragraph-two')
  const twoBegan = Date.now()
  shot('reading-second-paragraph')
  const onThird = await untilMarked(app.term, 'river is very high', 40000)
  const twoMs = Date.now() - twoBegan
  const twoFile = await recTwo.stop()
  shot('reading-third-paragraph')
  const oneHeard = heard(oneFile)
  const twoHeard = heard(twoFile)
  check('R4 while the marker was on the first paragraph the voice said the first paragraph',
    onSecond.ok && count(oneHeard, P1).length >= 5 && count(oneHeard, ['benches', 'weather', 'dinner', 'coffee']).length === 0, `heard: "${oneHeard}"`)
  check('R5 the marker moved to the second paragraph when the voice did, and to the third after it',
    onThird.ok && count(twoHeard, P2).length >= 5 && count(twoHeard, ['bread', 'apples', 'cheese', 'boats', 'safe', 'friday']).length === 0, `heard: "${twoHeard}"`)

  // 3. Faster: four presses of >, and the same kind of paragraph takes measurably less time.
  for (let i = 0; i < 4; i++) await k('greater', 350)
  const threeBegan = Date.now()
  const faster = await flat(app.term)
  shot('faster')
  const onFourth = await untilMarked(app.term, 'new library will open', 40000)
  const threeMs = Date.now() - threeBegan
  const before = WORDS.p2 / (twoMs / 60000)
  const after = WORDS.p3 / (threeMs / 60000)
  check('R6 > four times: the status line says 270 wpm, the paragraph starts again and is spoken measurably faster, and the rate is kept',
    /270 wpm/.test(faster) && onFourth.ok && after > before * 1.2 && String(settingsOf(1).ReadAloudRate) === '270',
    `${Math.round(before)} words a minute measured before, ${Math.round(after)} after · kept: ${settingsOf(1).ReadAloudRate}`)

  // 3b. Slower: two presses of <.
  for (let i = 0; i < 2; i++) await k('less', 350)
  const slower = await flat(app.term)
  const slowerPlaying = (await waitPlaying(true, 3000)) >= 0
  shot('slower')
  check('R6b < twice: the status line says 230 wpm, the voice is still reading, and that rate is kept',
    /230 wpm/.test(slower) && slowerPlaying && String(settingsOf(1).ReadAloudRate) === '230' && (await marked(app.term)).includes('new library will open'),
    `kept: ${settingsOf(1).ReadAloudRate} · ${(slower.match(/\u266a[^·]*/) || [''])[0].trim()}`)

  // 4. j skips to the next paragraph, k goes back. The recordings are listened to
  //    further down: listening takes seconds, and the voice does not wait for it.
  await sleep(1200)
  env.key('j')
  const skipped = await untilMarked(app.term, 'baker on the hill', 2500)
  const recSkip = record('after-skip')
  await sleep(4200)
  const skipFile = await recSkip.stop()
  shot('skipped-to-fifth')
  env.key('k')
  const wentBack = await untilMarked(app.term, 'new library will open', 2500)
  const backPlaying = (await waitPlaying(true, 3000)) >= 0
  shot('skipped-back-to-fourth')

  // 5. Shift+F again: silence, at once.
  await sleep(1200)
  env.key('F')
  const fell = await waitPlaying(false, 4000)
  const recQuiet = record('after-stop')
  await sleep(2500)
  const quiet = level(await recQuiet.stop())
  const stopText = await flat(app.term)
  shot('stopped')
  let stragglers = ''
  try { stragglers = execFileSync('pgrep', ['-x', 'espeak-ng']).toString().trim() } catch { stragglers = '' }

  // 6. Shift+F starts again from the paragraph the marker is on; Space stops it too.
  const recAgain = record('started-again')
  env.key('F')
  const again = await waitPlaying(true, 6000)
  await sleep(4200)
  const againFile = await recAgain.stop()
  env.key('space')
  const spaceFell = await waitPlaying(false, 4000)
  await sleep(600)
  const spaceText = await flat(app.term)

  const skipHeard = heard(skipFile)
  const againHeard = heard(againFile)
  check('R7 j jumps the voice to the next paragraph at once',
    skipped.ok && count(skipHeard, P5).length >= 3 && count(skipHeard, ['students', 'evening', 'noise']).length === 0, `marker moved in ${skipped.ms} ms · heard: "${skipHeard}"`)
  check('R8 k jumps it back to the paragraph before, still speaking', wentBack.ok && backPlaying, `marker moved in ${wentBack.ms} ms`)
  check('R9 Shift+F again stops the voice: nothing is playing within a second, nothing loud is recorded after it, and it says so',
    fell >= 0 && fell < 1000 && quiet.loud_seconds === 0 && /Reading aloud stopped/.test(stopText) && stragglers === '',
    `quiet after ${fell} ms · peak ${quiet.peak} afterwards · speech programs left: ${stragglers || 'none'}`)
  check('R10 Shift+F starts again from the paragraph the marker is on (not from the top), and Space stops it',
    again >= 0 && count(againHeard, ['library', 'month', 'station', 'books', 'garden', 'thousand']).length >= 3 && count(againHeard, ['seven', 'days', 'market']).length === 0 && spaceFell >= 0 && spaceFell < 1000 && /Reading aloud stopped/.test(spaceText),
    `heard: "${againHeard}" · quiet ${spaceFell} ms after Space`)

  // 7. Leaving the article stops it.
  env.key('F')
  await waitPlaying(true, 6000)
  await sleep(1500)
  env.key('t') // the link view: the reader is no longer on screen
  const leftFell = await waitPlaying(false, 4000)
  await sleep(700)
  const leftText = await flat(app.term)
  shot('left-the-reader')
  check('R11 switching away from the reader stops the voice', leftFell >= 0 && leftFell < 1500 && !/aloud \d+ wpm/.test(leftText), `quiet after ${leftFell} ms`)

  // 8. Quitting stops it: no voice carries on after the app has gone.
  await k('r', 1500)
  env.key('F')
  const third = await waitPlaying(true, 6000)
  await sleep(1500)
  env.key('q')
  const quitFell = await waitPlaying(false, 6000)
  check('R12 quitting the app stops the voice', third >= 0 && quitFell >= 0 && quitFell < 3000, `quiet ${quitFell} ms after q`)
  await quit(app)
  await site.close()
}

async function stageNone () {
  console.log('\n— none: no speech program; a speech program with no sound —')
  const site = await startSite()

  // 1. Nothing to speak with: the PATH without the folder espeak-ng is in.
  const bare = (process.env.PATH || '').split(':').filter(d => !fs.existsSync(path.join(d, 'espeak-ng')) && !fs.existsSync(path.join(d, 'espeak'))).join(':')
  let app = await boot(2, { PATH: bare })
  await openInReader(app.term, site.url('article'))
  const beforeMark = await marked(app.term)
  env.key('F')
  const said = await pollTermText(app.term, 'No speech program on this computer', 8000)
  await sleep(1500)
  shot('no-speech-program')
  check('X1 with no speech program Shift+F answers in one line, and nothing else changes',
    said.ok && playing() === 0 && (await marked(app.term)) === beforeMark && !/aloud \d+ wpm/.test(said.txt.replace(/\s+/g, ' ')),
    said.txt.replace(/\s+/g, ' ').slice(-170))
  await quit(app)

  // 2. A speech program that cannot make a sound (no sound server to play to): it
  //    returns at once without an error. The article must not be "read" in a second.
  app = await boot(3, { PULSE_SERVER: `unix:${path.join(base, 'nowhere')}` })
  await openInReader(app.term, site.url('article'))
  env.key('F')
  const failed = await pollTermText(app.term, 'finished without speaking', 10000)
  await sleep(2500)
  const after = await flat(app.term)
  shot('speech-program-silent')
  check('X2 a speech program that returns without speaking is reported in one line, and the marker has not run through the article',
    failed.ok && !/Finished reading aloud/.test(after) && !/aloud \d+ wpm/.test(after) && !(await marked(app.term)).includes('lighthouse'),
    after.slice(-170))
  await quit(app)
  await site.close()
}

async function stageMac () {
  console.log('\n— mac: what Wire Copy asks of say, against a stand-in —')
  const site = await startSite()
  const log = path.join(base, 'say-arguments.log')
  fs.writeFileSync(log, '')
  const calls = () => fs.readFileSync(log, 'utf8').split('\n').filter(Boolean)
  const spoken = () => calls().filter(c => c !== '-v ?')
  const app = await boot(4, { WIRECOPY_SPEECH_SAY: path.join(FIX, 'say-stand-in.sh'), SAY_STAND_IN_LOG: log })
  const settings = async () => { await k('colon', 500); env.type('settings'); await sleep(300); await k('Return', 1800); return pollTermText(app.term, 'Read-aloud voice', 8000) }
  const toVoiceRow = async () => { for (let i = 0; i < 10; i++) await k('j', 140) }
  const startAndStop = async () => {
    env.key('F'); const began = await waitPlaying(true, 6000); await sleep(2200)
    const text = await flat(app.term); const png = shot('mac-reading')
    env.key('F'); await waitPlaying(false, 4000); await sleep(900)
    return { began, text, png }
  }

  // 1. Settings shows the best installed voice; reading asks say for it by name.
  await k('c', 2000)
  await toVoiceRow() // the row is below the first screenful
  const row = await pollTermText(app.term, 'Read-aloud voice', 8000)
  shot('mac-settings-row')
  check('M1 Settings has the Read-aloud voice row, and it names the best installed voice from say\'s list',
    row.ok && /Best installed — Ava \(Premium\)/.test(row.txt.replace(/\s+/g, ' ')), (row.txt.replace(/\s+/g, ' ').match(/Read-aloud voice.{0,80}/) || [''])[0])
  await k('Escape', 1200)
  await openInReader(app.term, site.url('article'))
  const best = await startAndStop()
  const args = spoken()
  check('M2 Shift+F asks say for that voice and rate - and passes the article on standard input, never as an argument',
    best.began >= 0 && args.length >= 1 && args.every(a => a === '-r 190 -v Ava (Premium)') && /Reading aloud — Ava \(Premium\)/.test(best.text) && !/market|seven|town/i.test(calls().join(' ')),
    `say was run with: ${[...new Set(calls())].join(' | ')}`)

  // 2. Enter on the row: the system voice - say is given no voice (the only way to a Siri voice).
  await settings(); await toVoiceRow(); await k('Return', 900)
  const sys = await pollTermText(app.term, 'System voice (chosen in macOS; can be a Siri voice)', 6000)
  shot('mac-settings-system-voice')
  await k('Escape', 1200)
  const mark = spoken().length
  const system = await startAndStop()
  const sysArgs = spoken().slice(mark)
  check('M3 Enter on the row changes it to the system voice, and Shift+F then names no voice to say',
    sys.ok && system.began >= 0 && sysArgs.length >= 1 && sysArgs.every(a => a === '-r 190') && /Reading aloud — the system voice/.test(system.text), `say was run with: ${[...new Set(sysArgs)].join(' | ')}`)

  // 3. A voice in the list that say cannot use (it prints "Voice ... not found" and fails).
  await settings(); await toVoiceRow(); await k('Return', 700); await k('Return', 900)
  const daniel = await pollTermText(app.term, 'Read-aloud voice Daniel (Enhanced)', 6000)
  shot('mac-settings-daniel')
  await k('Escape', 1200)
  const mark2 = spoken().length
  env.key('F')
  const fellBack = await pollTermText(app.term, 'The voice Daniel (Enhanced) could not be used: reading with the system voice', 10000)
  const stillPlaying = await waitPlaying(true, 6000)
  shot('mac-voice-not-found')
  env.key('F'); await waitPlaying(false, 4000); await sleep(900)
  const fbArgs = spoken().slice(mark2)
  check('M4 a voice say cannot use: one line says so, and the reading carries on in the system voice',
    daniel.ok && fellBack.ok && stillPlaying >= 0 && fbArgs[0] === '-r 190 -v Daniel (Enhanced)' && fbArgs[1] === '-r 190', `say was run with: ${fbArgs.join(' | ')}`)

  // 4. A voice that returns at once having said nothing, with no error.
  await settings(); await toVoiceRow(); await k('Return', 900)
  const evan = await pollTermText(app.term, 'Read-aloud voice Evan (Enhanced)', 6000)
  await k('Escape', 1200)
  const mark3 = spoken().length
  env.key('F')
  const silentFell = await pollTermText(app.term, 'The voice Evan (Enhanced) could not be used: reading with the system voice', 10000)
  const silentPlaying = await waitPlaying(true, 6000)
  await sleep(1500)
  const stillFirst = await marked(app.term)
  shot('mac-voice-silent')
  env.key('F'); await waitPlaying(false, 4000)
  const silArgs = spoken().slice(mark3)
  check('M5 a voice that says nothing: the same line, the system voice takes over, and the marker has not run ahead',
    evan.ok && silentFell.ok && silentPlaying >= 0 && silArgs[0] === '-r 190 -v Evan (Enhanced)' && silArgs[1] === '-r 190' && !stillFirst.includes('lighthouse') && !stillFirst.includes('baker'),
    `say was run with: ${silArgs.join(' | ')} · marked: "${stillFirst.slice(0, 50)}"`)
  await quit(app)
  await site.close()
}

async function stageDocument () {
  console.log('\n— document: a private document read aloud —')
  const app = await boot(5)
  const memo = path.join(base, 'memo.docx')
  fs.copyFileSync(path.join(DOCS, 'board-memo.docx'), memo)
  await app.term.eval(`window.wc.openDocuments(${JSON.stringify([memo])})`)
  const opened = await pollTermText(app.term, 'ZQXCANARY-TITLE Annual Capital Plan', 20000)
  await sleep(1000)
  const rec = record('document')
  env.key('F')
  const began = await waitPlaying(true, 6000)
  await sleep(4000)
  // Every command line on this machine, while the voice is speaking.
  const everyone = execFileSync('ps', ['-eo', 'args']).toString()
  const text = await flat(app.term)
  shot('document-read-aloud')
  env.key('F')
  const fell = await waitPlaying(false, 4000)
  const lvl = level(await rec.stop())
  check('D1 Shift+F reads a private document aloud', opened.ok && began >= 0 && began < 2000 && lvl.loud_seconds >= 2 && /Reading aloud/.test(text), `sound after ${began} ms, ${lvl.loud_seconds}s of speech recorded`)
  check('D2 while it speaks, the document\'s words are on no program\'s command line', /espeak-ng/.test(everyone) && !/ZQXCANARY|Annual Capital Plan/.test(everyone),
    (everyone.split('\n').find(l => /espeak-ng/.test(l)) || 'no espeak-ng line').trim().slice(0, 120))
  check('D3 and Shift+F stops it', fell >= 0 && fell < 1000, `quiet after ${fell} ms`)
  await quit(app)
}

async function stageSpeed () {
  console.log('\n— speed: from the key to the voice, between paragraphs, after a skip —')
  const site = await startSite()
  const streams = watchStreams()
  await sleep(600)
  const PACE = [...fs.readFileSync(path.join(FIX, 'pace.html'), 'utf8').matchAll(/<p>([^<]+)<\/p>/g)].map(m => m[1])

  // 0. For comparison: the pause the voice itself leaves between two sentences, when one
  //    run of the speech program is given the same five paragraphs.
  const recOwn = record('own-pause')
  await sleep(500)
  spawnSync('espeak-ng', ['--stdin', '-s', '190'], { input: PACE.join('\n\n'), env: sndEnv })
  await sleep(500)
  const own = silencesIn(await recOwn.stop(), 150).map(q => q.ms)

  const app = await boot(6)
  const opened = await openInReader(app.term, site.url('pace'), 'The old clock in the station')
  check('V0 the five-paragraph article is open in the reader and nothing is speaking', opened.ok && playing() === 0 && PACE.length === 5, (await flat(app.term)).slice(0, 100))

  // 1. Shift+F at the top: the headline and the five paragraphs, to the end.
  const rec = record('pace')
  await sleep(800)
  const down = pressed('F')
  const finished = await pollTermText(app.term, 'Finished reading aloud', 90000)
  await sleep(800)
  const paceFile = await rec.stop()
  shot('speed-finished')
  const run = streams.speech().filter(s => s.from >= down.before)
  const first = run.length ? since(down, run[0].from) : { least: -1, most: -1 }
  const between = run.slice(1).map((s, i) => s.from - run[i].to)
  const quiet = silencesIn(paceFile, 150).map(q => q.ms)
  check('V1 Shift+F: the voice starts within a quarter of a second of the key going down',
    finished.ok && run.length === 6 && first.most >= 0 && first.most < 250, `${range(first)} from the key going down to the sound stream opening · ${run.length} passages spoken (headline + 5)`)
  check('V2 between paragraphs the next one\'s sound starts within 25 ms of the last one ending (the speech program for it is already started and waiting)',
    between.length === 5 && between.every(g => g >= 0 && g < 25), `no sound stream for ${between.join(', ')} ms between passages (median ${median(between)} ms)`)
  check('V3 what is heard between paragraphs is the voice\'s own pause, not a longer one',
    quiet.length === 5 && own.length === 4 && median(quiet) - median(own) < 60,
    `silence in the recording between passages: ${quiet.join(', ')} ms (median ${median(quiet)}) · the voice's own pause between the same sentences in one run: ${own.join(', ')} ms (median ${median(own)})`)

  // 2. Skips. The marker is on the last paragraph: Shift+F starts there, then k k j j.
  pressed('F')
  await sleep(1800)
  const presses = []
  for (const key of ['k', 'k', 'j', 'j']) { presses.push({ key, at: pressed(key) }); await sleep(1800) }
  const rateAt = pressed('greater')
  await sleep(1800)
  shot('speed-after-skips')
  env.key('F')
  const fell = await waitPlaying(false, 4000)
  await sleep(900)
  let left = ''
  try { left = execFileSync('pgrep', ['-x', 'espeak-ng']).toString().trim() } catch { left = '' }
  const all = streams.speech()
  // After a key: how long until the next sound stream opened, and how long nothing
  // was playing (from the stream the key cut off closing to the next one opening).
  const after = press => {
    const next = all.find(s => s.from > press.before)
    const cut = all.filter(s => s.from < press.before && s.to !== null && s.to >= press.before - 10).pop()
    return next ? { ...since(press, next.from), quiet: cut ? next.from - cut.to : -1 } : { least: -1, most: -1, quiet: -1 }
  }
  const skips = presses.map(p => ({ name: p.key, ...after(p.at) }))
  const rate = after(rateAt)
  check('V4 j and k: the paragraph skipped to is heard within 45 ms of the key, with under 25 ms of silence',
    skips.every(sk => sk.most >= 0 && sk.most < 45 && sk.quiet >= 0 && sk.quiet < 25), skips.map(sk => `${sk.name}: ${range(sk)} after the key, ${sk.quiet} ms silent`).join(' · '))
  check('V5 a change of rate is heard within a quarter of a second (the paragraph starts again with a newly started speech program)',
    rate.most >= 0 && rate.most < 250, `${range(rate)} after the key, ${rate.quiet} ms silent`)
  check('V6 after Shift+F stops it nothing is playing and no speech program is left running (the one kept waiting has gone too)',
    fell >= 0 && fell < 1000 && left === '', `quiet after ${fell} ms · speech programs left: ${left || 'none'}`)

  await quit(app)

  // 3. A long article starts as fast as a short one.
  const big = await boot(8)
  const long = await openInReader(big.term, site.url('long'), 'Paragraph 1 of the long report')
  await sleep(1500)
  const longDown = pressed('F')
  await sleep(2500)
  const longText = await flat(big.term)
  shot('speed-long-article')
  env.key('F')
  await waitPlaying(false, 4000)
  await sleep(600)
  const longRun = streams.speech().find(s => s.from > longDown.before)
  const longFirst = longRun ? since(longDown, longRun.from) : { least: -1, most: -1 }
  check('V7 an article of three thousand paragraphs starts as fast as one of five',
    long.ok && longFirst.most >= 0 && longFirst.most < 250 && /Reading aloud/.test(longText), `${range(longFirst)} from the key to the sound (five paragraphs: ${range(first)})`)
  await quit(big)

  // 4. The Mac path, with a voice list that takes three seconds to come back and has
  //    one better voice in it. Shift+F is pressed before the list has ever come back,
  //    then again once it has; then a better voice is "installed" while the app is open.
  const log = path.join(base, 'say-speed.log')
  const voices = path.join(base, 'voices.txt')
  fs.writeFileSync(log, '')
  fs.writeFileSync(voices, 'Samantha            en_US    # Hello! My name is Samantha.\nZoe (Enhanced)      en_US    # Hello! My name is Zoe.\n')
  const mac = await boot(7, { WIRECOPY_SPEECH_SAY: path.join(FIX, 'say-stand-in.sh'), SAY_STAND_IN_LOG: log, SAY_STAND_IN_LIST_DELAY: '3', SAY_STAND_IN_VOICES: voices })
  const spoken = () => fs.readFileSync(log, 'utf8').split('\n').filter(l => l && l !== '-v ?')
  await openInReader(mac.term, site.url('pace'), 'The old clock in the station', false)
  const earlyDown = pressed('F')
  const earlyText = (await pollTermText(mac.term, 'Reading aloud —', 6000)).txt.replace(/\s+/g, ' ')
  const tookOver = await pollTermText(mac.term, 'Now reading with Zoe (Enhanced)', 25000)
  await sleep(1000)
  shot('speed-mac-list-not-back-yet')
  env.key('F')
  await waitPlaying(false, 4000)
  await sleep(900)
  const earlyRun = streams.speech().find(s => s.from > earlyDown.before)
  const earlyFirst = earlyRun ? since(earlyDown, earlyRun.from) : { least: -1, most: -1 }
  const early = spoken()
  check('V8 Shift+F before the voice list has ever come back (it takes 3 s): the system voice starts within three quarters of a second, and the best voice takes over at the next paragraph, saying so',
    earlyFirst.most >= 0 && earlyFirst.most < 750 && /Reading aloud — the system voice/.test(earlyText) && tookOver.ok && early[0] === '-r 190' && early[early.length - 1] === '-r 190 -v Zoe (Enhanced)',
    `${range(earlyFirst)} from the key to the sound · say was run with: ${early.join(' | ')}`)

  const markKnown = spoken().length
  const macDown = pressed('F')
  await sleep(2200)
  const macText = await flat(mac.term)
  shot('speed-mac-slow-list')
  env.key('F')
  await waitPlaying(false, 4000)
  await sleep(900)
  const macRun = streams.speech().find(s => s.from > macDown.before)
  const macFirst = macRun ? since(macDown, macRun.from) : { least: -1, most: -1 }
  const known = spoken().slice(markKnown)
  check('V9 once the list is known it is not waited for again: the best voice in it is speaking within a quarter of a second of the key, though the list still takes 3 s',
    macFirst.most >= 0 && macFirst.most < 250 && /Reading aloud — Zoe \(Enhanced\)/.test(macText) && known.length >= 1 && known.every(a => a === '-r 190 -v Zoe (Enhanced)'),
    `${range(macFirst)} from the key to the sound · say was run with: ${[...new Set(known)].join(' | ')}`)

  fs.appendFileSync(voices, 'Ava (Premium)       en_US    # Hello! My name is Ava.\n')
  const mark = spoken().length
  const againDown = pressed('F')
  const switched = await pollTermText(mac.term, 'Now reading with Ava (Premium)', 25000)
  await sleep(1200)
  shot('speed-mac-better-voice')
  const onSecond = (await marked(mac.term))
  env.key('F')
  await waitPlaying(false, 4000)
  await sleep(600)
  const againRun = streams.speech().find(s => s.from > againDown.before)
  const againFirst = againRun ? since(againDown, againRun.from) : { least: -1, most: -1 }
  const ran = spoken().slice(mark)
  check('V10 a better voice installed while the app is open: the reading starts at once with the voice it knew, and changes to the better one at the next paragraph, saying so',
    againFirst.most >= 0 && againFirst.most < 250 && switched.ok && ran[0] === '-r 190 -v Zoe (Enhanced)' && ran[ran.length - 1] === '-r 190 -v Ava (Premium)',
    `${range(againFirst)} from the key to the sound · say was run with: ${ran.join(' | ')} · marked when it changed: "${onSecond.slice(0, 40)}"`)
  await quit(mac)
  streams.stop()
  await site.close()
}

const run = { read: stageRead, none: stageNone, mac: stageMac, document: stageDocument, speed: stageSpeed }
try {
  for (const s of stages) await run[s]()
} catch (err) {
  check('the probe ran to the end', false, String(err && err.stack ? err.stack.split('\n').slice(0, 3).join(' | ') : err))
} finally {
  try { env.down() } catch {}
  try { pulse.kill() } catch {}
}
console.log(`\nrecordings: ${base}`)
process.exit(summary() ? 1 : 0)
