// The body finder (src/WireCopy.Infrastructure/Browser/layout-body.js) on fixture pages
// shaped like the pages people drop to have read aloud: a news article with a sidebar,
// comments, an advert and a cookie bar; a documentation page with a contents sidebar,
// code and a table; a wiki article with an infobox, edit links and footnotes; a forum
// thread; a product page; an article behind a cookie wall. Each must give exactly the
// headline, paragraphs and headings in fixtures/layout-body/expect.json, and a #fragment
// must start reading where it points.
//
// Runs the script in a real Chromium page (Playwright's), as PageLoader runs it in the
// app's. No app, no window.
//
//   node gates/probe-layout-body.mjs            check every fixture
//   node gates/probe-layout-body.mjs --print    show what it finds, check nothing
import fs from 'node:fs'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath, pathToFileURL } from 'node:url'

const here = path.dirname(fileURLToPath(import.meta.url))
const fixtures = path.join(here, 'fixtures', 'layout-body')
const source = fs.readFileSync(path.join(here, '..', '..', 'src', 'WireCopy.Infrastructure', 'Browser', 'layout-body.js'), 'utf8')
const finder = source.slice(source.indexOf('async (opts)')) // as LayoutBody.Script hands it over
const expected = JSON.parse(fs.readFileSync(path.join(fixtures, 'expect.json'), 'utf8'))
const print = process.argv.includes('--print')

let chromium
try {
  ({ chromium } = createRequire(import.meta.url)('playwright'))
} catch {
  console.error('probe-layout-body needs Playwright (npm i -g playwright, or run where it is installed)')
  process.exit(2)
}

const browser = await chromium.launch()
const page = await browser.newPage({ viewport: { width: 1280, height: 900 } })
let failed = 0
for (const [name, want] of Object.entries(expected)) {
  const [file, fragment] = name.split('#')
  await page.goto(pathToFileURL(path.join(fixtures, file)).href + (fragment ? '#' + fragment : ''))
  const marked = await page.evaluate(([s, o]) => (0, eval)(s)(o), [finder, { readThrough: true }])
  const got = await page.evaluate(() => ({
    title: document.documentElement.getAttribute('data-wc-body-title'),
    body: Array.from(document.querySelectorAll('[data-wc-body]'))
      .sort((a, b) => a.dataset.wcBody - b.dataset.wcBody)
      .map(e => (e.hasAttribute('data-wc-body-start') ? '>> ' : '') + (e.dataset.wcBodyH ? 'H' + e.dataset.wcBodyH + ' ' : '') + e.dataset.wcBodyT),
  }))
  if (print) {
    console.log(`== ${name}: ${marked} blocks, title ${JSON.stringify(got.title)}`)
    for (const line of got.body) console.log('   ' + line)
    continue
  }
  const problems = []
  if (got.title !== want.title) problems.push(`title ${JSON.stringify(got.title)}, wanted ${JSON.stringify(want.title)}`)
  const n = Math.max(got.body.length, want.body.length)
  for (let i = 0; i < n; i++) {
    if (got.body[i] !== want.body[i]) problems.push(`block ${i}: ${JSON.stringify(got.body[i] ?? null)}\n      wanted ${JSON.stringify(want.body[i] ?? null)}`)
  }
  console.log(`${problems.length ? 'FAIL' : 'PASS'} ${name} (${got.body.length} blocks)`)
  for (const p of problems) console.log('    ' + p)
  if (problems.length) failed++
}
await browser.close()
if (!print) console.log(failed ? `${failed} of ${Object.keys(expected).length} fixtures wrong` : `all ${Object.keys(expected).length} fixtures right`)
process.exit(failed ? 1 : 0)
