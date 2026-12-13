// D2 gate: the live page STARTS HIDDEN, and the app says when it is needed.
//
// The story list gets the whole window; the dock key (|) brings the live page out, and it
// stays the person's choice from then on (sticky). What the old one-shot auto-reveal did
// for free — putting the browser in front of someone who has to log in or pass a robot
// check — is now done by the KEY CUE: when a site wants one of those, the | hint pulses in
// the highlight colour wherever it is drawn, until the live page is out.
//
//   A. hidden by default
//      1. list A renders with the pane HIDDEN and it stays hidden (no auto-reveal)
//      2. the rail is up anyway — "Show live page [|]", shut, NOT cued — although the pane
//         has never held a page, so the way to the live page is on screen from the start
//      3. | shows the pane and the LENS is really on list A; | hides it; list B does not
//         bring it back
//   B. the cue, for the page on screen
//      4. a story behind a robot check → the gate box; its | key is the cue and it PULSES
//         (the beat is sampled off the live style, twice); the rail is cued and says why
//      5. | → the live page is out ON THE GATE'S URL, the cue is out everywhere, and the box
//         is still the box (it used to fall back to a "Loading…" that never ended)
//      6. | again → hidden, the cue is back; b → the list, and the cue is gone with the gate
//   C. the cue, for a background fetch
//      7. a list whose story hits the robot check while pre-loading → the link-tree footer
//         leads with the pulsing [|] and the reason; the rail is cued too
//      8. | → out, and both cues go out
// Run from shell/: node gates/gate-d2-reveal.mjs
import http from 'node:http'
import { Env, attach, pollTermText, check, summary, buildTui, sleep, showLivePage } from './lib.mjs'

const FPORT = 8134
const story = (href, text) => `<li><a href="${href}">${text}</a></li>`
const listPage = (title, items) => `<!doctype html><meta charset="utf-8"><title>${title}</title><body>
<h1>${title}</h1><section><h2>Front Desk</h2><ul>${items.join('\n')}</ul></section>`
const prose = 'The wire desk filed a long and careful dispatch about the harbour that morning. '.repeat(50)
const fixture = http.createServer((req, res) => {
  res.setHeader('content-type', 'text/html; charset=utf-8')
  if (req.url.startsWith('/gated')) {
    // What a bot wall looks like to the app: a small 403 page carrying a vendor's markers.
    res.statusCode = 403
    res.end('<!doctype html><title>Just a moment...</title><body><div id="cf-challenge" class="g-recaptcha">Checking your browser before accessing the site.</div>')
    return
  }
  if (req.url.startsWith('/b')) {
    res.end(listPage('Second Wire', [
      story('/s3.html', 'Quiet harbors: the second desk kept its own ledger of arriving dispatches through the night'),
      story('/s4.html', 'Afternoon audit finds the relay tower repeating yesterday’s bulletins to an empty room')
    ]))
    return
  }
  if (req.url.startsWith('/c')) {
    res.end(listPage('Third Wire', [
      story('/s5.html', 'Lamplighters: the third desk files early and reads late, as it always has'),
      story('/gated-in-list.html', 'Harbour master: this dispatch sits behind a turnstile and will not come by itself')
    ]))
    return
  }
  if (req.url.startsWith('/s')) {
    res.end(`<!doctype html><meta charset="utf-8"><title>Dispatch</title><body><article><h1>Dispatch ${req.url}</h1><p>${prose}</p><p>${prose}</p></article>`)
    return
  }
  res.end(listPage('First Wire', [
    story('/s1.html', 'Opening bell: the first list of the morning decides which pane the reader wakes up to'),
    story('/s2.html', 'Charter renewed for the reading room after a season of carefully counted footnotes')
  ]))
})
await new Promise(r => fixture.listen(FPORT, '127.0.0.1', r))
const base = `http://127.0.0.1:${FPORT}`
const urlA = `${base}/a`
const urlB = `${base}/b`
const urlC = `${base}/c`
const urlGate = `${base}/gated.html`

buildTui('Release')
const env = new Env({ display: ':90', cdpPort: 9256 })
await env.up()
env.launchShell()

// 'o' is the go-to-URL flow ONLY on the launcher; from a page the : command line
// accepts a raw URL (SearchCommandHandler.HandleCommandLineInput) — typing a URL
// without a prompt would fire single-key commands instead.
async function gotoUrl (url, { fromPage = false } = {}) {
  env.activate()
  await sleep(300)
  env.type(fromPage ? ':' : 'o'); await sleep(400)
  env.type(url); await sleep(300)
  env.key('Return')
}
const paneState = term => term.eval('window.__wc.state()')
async function until (read, ok, timeoutMs = 20000, stepMs = 300) {
  const t0 = Date.now()
  let v = null
  while (Date.now() - t0 < timeoutMs) {
    v = await read().catch(() => null)
    if (ok(v)) return v
    await sleep(stepMs)
  }
  return v
}
// A cue that is merely MARKED would pass a presence check while sitting still. Read the
// beat off the live computed style several times: a pulsing key gives different values.
async function beats (read, n = 5, gapMs = 230) {
  const out = []
  for (let i = 0; i < n; i++) { out.push(await read().catch(() => null)); await sleep(gapMs) }
  return out.filter(v => typeof v === 'number' && !Number.isNaN(v))
}
const pulsing = bs => bs.length >= 3 && (Math.max(...bs) - Math.min(...bs)) > 0.08

try {
  const term = await attach(env.cdpPort, 'term.html', 'terminal pane')
  check('D2.0 TUI booted', (await pollTermText(term, 'Go to URL', 30000)).ok)
  const lt = await attach(env.cdpPort, 'linktree.html', 'link-tree pane')
  const hp = await attach(env.cdpPort, 'handle.html', 'drawer rail')
  const rail = async () => JSON.parse(await hp.eval('JSON.stringify(window.__handle())'))
  const st0 = await paneState(term)
  check('D2.1 boots FULL, with no rail at the launcher', st0.revealed === false && st0.handleShown === false,
    `revealed=${st0.revealed} handleShown=${st0.handleShown}`)

  // ── A. hidden by default ────────────────────────────────────────────────────────
  console.log('\n== A: the live page starts hidden ==')
  await gotoUrl(urlA)
  check('D2.2 list A rendered', (await pollTermText(term, 'Opening bell', 40000)).ok)
  await sleep(6000) // generous window for a would-be auto-reveal to fire
  let st = await paneState(term)
  check('D2.3 the first list leaves the pane HIDDEN — nothing reveals it unasked', st.revealed === false)
  check('D2.4 the story list has the whole window but the rail',
    st.termBounds.width === st.contentSize[0] - st.handleBounds.width && st.linkTreeBounds.width === st.termBounds.width,
    `term=${st.termBounds.width} linktree=${st.linkTreeBounds.width} content=${st.contentSize[0]} rail=${st.handleBounds.width}`)
  let r = await rail()
  check('D2.5 the rail is up before the pane has ever held a page: "Show live page [|]", shut, not cued',
    st.handleShown === true && r.orient === 'vertical' && /show live page/i.test(r.label) && /\[\|\]/.test(r.label) && r.cue === false,
    `handleShown=${st.handleShown} rail=${JSON.stringify(r)}`)
  check('D2.5b with nothing asking for the live page, nothing is cued',
    st.railCue === null && (await lt.eval('window.__cue()')) === null,
    `railCue=${JSON.stringify(st.railCue)}`)
  env.shot('d2-a-list-hidden')

  st = await showLivePage(env, term)
  check('D2.6 | shows the pane (reader stays primary)', !!st?.revealed && st.termBounds.width > st.pageBounds.width,
    st ? `term=${st.termBounds.width} page=${st.pageBounds.width}` : '')
  const lensA = await until(() => term.eval(`window.__wc.lensEval('location.href')`), v => typeof v === 'string' && v.startsWith(urlA), 20000)
  check('D2.7 the lens is showing list A', typeof lensA === 'string' && lensA.startsWith(urlA), `lens=${lensA}`)
  env.shot('d2-a-shown')

  env.type('|')
  st = await until(() => paneState(term), s => s && s.revealed === false, 10000)
  check('D2.8 | hides the pane', st.revealed === false)
  await gotoUrl(urlB, { fromPage: true })
  check('D2.9 list B rendered', (await pollTermText(term, 'Quiet harbors', 40000)).ok)
  await sleep(5000)
  st = await paneState(term)
  check('D2.10 a second list leaves it hidden too', st.revealed === false)

  // ── B. the cue, for the page on screen ──────────────────────────────────────────
  console.log('\n== B: a page that stops at a robot check cues the live-page key ==')
  await gotoUrl(urlGate, { fromPage: true })
  const box = await pollTermText(term, 'CAPTCHA', 40000)
  check('D2.11 the gate box is on screen and offers the live-page key', box.ok && /\|\s*:open/.test(box.txt),
    box.ok ? '' : box.txt.slice(-300))
  const termCue = await until(() => term.eval('window.__cue()'), v => !!v, 10000)
  check('D2.12 the box draws its | as the cue — a block in the highlight colour, not a plain key',
    !!termCue && termCue.text.trim() === '|' && /rgb/.test(termCue.background) && termCue.background !== 'rgba(0, 0, 0, 0)',
    JSON.stringify(termCue))
  const tb = await beats(() => term.eval('window.__cue().beat'))
  check('D2.13 and it PULSES (the beat moves between samples)', pulsing(tb), `beats=${tb.map(b => b.toFixed(2)).join(',')}`)
  st = await paneState(term)
  r = await rail()
  check('D2.14 the rail is cued for the same key and says why',
    st.revealed === false && st.handleShown === true && st.railCue && st.railCue.key === '|' &&
    r.cue === true && /robot check at 127\.0\.0\.1/i.test(r.label) && /show live page/i.test(r.label),
    `railCue=${JSON.stringify(st.railCue)} label="${r.label}"`)
  const rb = await beats(async () => Number((await rail()).cueBeat))
  check('D2.15 the rail pulses too', pulsing(rb), `beats=${rb.map(b => b.toFixed(2)).join(',')}`)
  env.shot('d2-b-gate-cued')

  st = await showLivePage(env, term)
  check('D2.16 | brings the live page out', !!st?.revealed)
  const lensGate = await until(() => term.eval(`window.__wc.lensEval('location.href')`), v => typeof v === 'string' && v.startsWith(urlGate), 20000)
  check('D2.17 on the page that needs the person — the gate itself', typeof lensGate === 'string' && lensGate.startsWith(urlGate), `lens=${lensGate}`)
  const out = await until(async () => ({ st: await paneState(term), cue: await term.eval('window.__cue()'), rail: await rail() }),
    v => v && v.st.railCue === null && v.cue === null && v.rail.cue === false, 10000)
  check('D2.18 with the live page out the cue is out — box and rail',
    out.st.railCue === null && out.cue === null && out.rail.cue === false,
    `railCue=${JSON.stringify(out.st.railCue)} termCue=${JSON.stringify(out.cue)} rail.cue=${out.rail.cue}`)
  await sleep(2500) // any re-render the reveal provokes has landed by now
  const still = await term.eval('window.__termText()')
  check('D2.19 the gate box is STILL the screen (not a "Loading…" that never ends)',
    /CAPTCHA/.test(still) && out.st.linkTreeShown === false && (await paneState(term)).linkTreeShown === false,
    still.split('\n').filter(l => l.trim()).slice(0, 4).join(' / '))
  env.shot('d2-b-gate-live-page-out')

  env.activate(); await sleep(200)
  env.type('|')
  st = await until(() => paneState(term), s => s && s.revealed === false && s.railCue, 10000)
  check('D2.20 hidden again, the key is needed again: the cue is back',
    st.revealed === false && !!st.railCue && !!(await until(() => term.eval('window.__cue()'), v => !!v, 5000)),
    `revealed=${st.revealed} railCue=${JSON.stringify(st.railCue)}`)

  env.type('b')
  check('D2.21 b goes back to the list', (await pollTermText(term, 'Quiet harbors', 20000)).ok)
  st = await until(() => paneState(term), s => s && s.railCue === null, 10000)
  r = await rail()
  check('D2.22 and the cue goes with the gate: rail quiet, footer quiet',
    st.railCue === null && r.cue === false && (await lt.eval('window.__cue()')) === null,
    `railCue=${JSON.stringify(st.railCue)} rail.cue=${r.cue}`)

  // ── C. the cue, for a background fetch ──────────────────────────────────────────
  console.log('\n== C: a story that hits the robot check while pre-loading cues the key on the list ==')
  await gotoUrl(urlC, { fromPage: true })
  check('D2.23 list C rendered', (await pollTermText(term, 'Lamplighters', 40000)).ok)
  const footCue = await until(() => lt.eval('window.__cue()'), v => !!v, 40000, 500)
  check('D2.24 the footer leads with the cued key and the reason',
    !!footCue && footCue.key === '[|]' && /live page/.test(footCue.text) && /robot check at 127\.0\.0\.1/.test(footCue.text) && footCue.hostOn === true,
    JSON.stringify(footCue))
  const fb = await beats(() => lt.eval('window.__cue().beat'))
  check('D2.25 and it pulses', pulsing(fb), `beats=${fb.map(b => b.toFixed(2)).join(',')}`)
  st = await paneState(term)
  r = await rail()
  check('D2.26 the rail is cued alongside it, and the pane is still hidden — the app points, it does not grab',
    st.revealed === false && !!st.railCue && r.cue === true, `revealed=${st.revealed} railCue=${JSON.stringify(st.railCue)}`)
  env.shot('d2-c-list-cued')

  st = await showLivePage(env, term)
  const quiet = await until(async () => ({ st: await paneState(term), cue: await lt.eval('window.__cue()'), rail: await rail(), docked: await lt.eval(`document.getElementById('footer-right').textContent`) }),
    v => v && v.st.revealed && v.st.railCue === null && v.cue === null && v.rail.cue === false, 15000)
  check('D2.27 | brings the live page out and both cues go out',
    !!quiet.st.revealed && quiet.st.railCue === null && quiet.cue === null && quiet.rail.cue === false && /docked/.test(quiet.docked),
    `revealed=${quiet.st.revealed} railCue=${JSON.stringify(quiet.st.railCue)} footCue=${JSON.stringify(quiet.cue)} footer-right="${quiet.docked}"`)
  env.shot('d2-c-live-page-out')
  term.close(); lt.close(); hp.close()
} catch (err) {
  console.error('GATE ERROR:', err)
  check('D2 gate completed without error', false, String(err))
  try { env.shot('d2-error') } catch {}
} finally {
  env.down()
  fixture.close()
}
process.exit(summary())
