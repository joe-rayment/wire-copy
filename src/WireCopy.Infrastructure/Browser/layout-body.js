// Wire Copy: the body of a page, found the way a reader's eye finds it.
//
// Runs in the rendered page, after it has loaded, and marks the blocks of text that are
// the page's substance, in reading order, so the HTML snapshot taken next carries them:
//   data-wc-body="<n>"     the n-th block of the body
//   data-wc-body-t="…"     its text as it reads (list items numbered or bulleted, table
//                          cells joined with " · ")
//   data-wc-body-h="<1-6>" the block is a section heading, of that level
//   data-wc-body-start     reading starts here (the block the address's #fragment names)
//   <html data-wc-body-title="…">  the page's headline
// LayoutBody.Read (C#) turns the marks back into paragraphs.
//
// How: every visible run of text belongs to its nearest block (paragraph, heading, list
// item, table row). Long, mostly-unlinked blocks are prose; prose blocks are grouped by
// where their left edge sits, and the group with the most words is the main column. The
// innermost element holding most of that column is the content root; the body is every
// block inside it, in document order, less what is plainly not substance: navigation,
// sidebars, banners, dialogs, menus, link lists, sharing, related stories, comments
// (unless the page IS its comments), cookie and newsletter boxes, code, captions, and
// blocks outside the column. Nothing here leaves the page; it returns how many blocks
// it marked.
//
// opts.readThrough: scroll through the page once first, so text that only arrives as it
// scrolls into view is there to be found. Only when the page is to be read aloud.
async (opts) => {
  const o = opts || {}
  const doc = document
  if (!doc.body) return 0
  const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))

  if (o.readThrough) {
    const began = Date.now()
    const step = Math.max(400, window.innerHeight || 800)
    let y = 0
    for (let i = 0; i < 16 && Date.now() - began < 4000; i++) {
      const height = Math.max(doc.documentElement.scrollHeight, doc.body.scrollHeight)
      if (y + step >= height) break
      y += step
      window.scrollTo(0, y)
      await sleep(150)
    }
    window.scrollTo(0, 0)
    await sleep(80)
  }

  for (const el of doc.querySelectorAll('[data-wc-body]')) {
    for (const a of ['data-wc-body', 'data-wc-body-t', 'data-wc-body-h', 'data-wc-body-start']) el.removeAttribute(a)
  }
  doc.documentElement.removeAttribute('data-wc-body-title')

  // ── Text, block by block ─────────────────────────────────────────────────────────
  const SKIP = new Set(['script', 'style', 'noscript', 'template', 'svg', 'math', 'button', 'select', 'option',
    'textarea', 'input', 'iframe', 'canvas', 'video', 'audio', 'object', 'embed', 'figcaption', 'head', 'pre'])
  // Wikipedia's "[edit]" links and footnote marks sit inside the text; they are not read.
  const SKIP_CLASS = /(^|\s)(mw-editsection|reference|noprint)(\s|$)/
  const skipped = el => SKIP.has(el.localName) || el.hidden ||
    el.getAttribute('aria-hidden') === 'true' || el.getAttribute('role') === 'button' ||
    SKIP_CLASS.test(typeof el.className === 'string' ? el.className : '')

  const shown = new Map()
  const visible = el => {
    let v = shown.get(el)
    if (v === undefined) {
      v = true
      try { if (el.checkVisibility && !el.checkVisibility({ checkVisibilityCSS: true })) v = false } catch {}
      if (v) {
        const r = el.getBoundingClientRect()
        // One pixel or less: text kept for screen readers only. Off the page's left or
        // top edge: moved out of sight.
        if (r.width <= 1 || r.height <= 1 || r.right + window.scrollX < 0 || r.bottom + window.scrollY < 0) v = false
      }
      shown.set(el, v)
    }
    return v
  }

  const displays = new Map()
  const displayOf = el => {
    let d = displays.get(el)
    if (d === undefined) { d = getComputedStyle(el).display; displays.set(el, d) }
    return d
  }
  const inlineLevel = d => d.startsWith('inline') || d === 'contents' || d.startsWith('ruby')
  const NESTED_BLOCKS = 'p,div,table,ul,ol,li,h1,h2,h3,h4,h5,h6,blockquote,section,article'
  const blockOf = el => {
    for (let e = el; e && e !== doc.body; e = e.parentElement) {
      const name = e.localName
      if (name === 'td' || name === 'th' || displayOf(e) === 'table-cell') {
        // A data table reads a row at a time; a table used for layout, a cell at a time.
        const row = e.closest('tr')
        return row && !row.querySelector(NESTED_BLOCKS) ? row : e
      }
      if (!inlineLevel(displayOf(e))) return e
    }
    return doc.body
  }

  const blocks = []
  const byElement = new Map()
  const walker = doc.createTreeWalker(doc.body, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
    acceptNode (n) {
      if (n.nodeType === 1) {
        if (skipped(n)) return NodeFilter.FILTER_REJECT
        return n.localName === 'br' ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP
      }
      return NodeFilter.FILTER_ACCEPT
    }
  })
  const linkTo = el => {
    const a = el.closest('a[href]')
    if (!a) return false
    const href = a.getAttribute('href') || ''
    return !href.startsWith('#') // a link to a place on this page is not a way off it
  }
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    const parent = n.nodeType === 1 ? n : n.parentElement
    if (!parent) continue
    const block = blockOf(parent)
    let it = byElement.get(block)
    if (n.nodeType === 1 || !/\S/.test(n.data)) { // <br>, or the space between two words' elements
      if (it) it.parts.push(' ')
      continue
    }
    if (!visible(parent)) continue
    if (!it) {
      it = { el: block, parts: [], chars: 0, linkChars: 0 }
      byElement.set(block, it)
      blocks.push(it)
    }
    it.parts.push(n.data)
    const len = n.data.trim().length
    it.chars += len
    if (linkTo(parent)) it.linkChars += len
  }
  if (!blocks.length) return 0

  // ── What each block is ───────────────────────────────────────────────────────────
  const tidy = s => s.replace(/[\s ]+/g, ' ').trim()
  const wordsIn = s => (s.match(/\S+/g) || []).length
  const LANDMARK = 'nav,aside,dialog,[role=navigation],[role=complementary],[role=dialog],[role=alertdialog],' +
    '[role=search],[role=menu],[role=menubar],[role=toolbar],[role=tablist],[aria-modal=true]'
  const OUTER = 'header,footer,[role=banner],[role=contentinfo]'
  const landmarkBetween = (el, top) => {
    for (let e = el; e && e !== top; e = e.parentElement) {
      if (e.matches(LANDMARK)) return true
      // A page's header and footer; not an article's own (its headline, its byline).
      if (e.matches(OUTER) && !e.parentElement?.closest('article,main,[role=main]')) return true
    }
    return false
  }
  const HINT_START = /^(related|recommend|sidebar|comment|share|sharing|social|newsletter|subscribe|cookie|consent|promo|advert|sponsor|breadcrumb|footer|navbar|navigation|navbox|infobox|pagination|outbrain|taboola|paywall|popup|modal|toolbar|signup|disqus)/
  const HINT_EXACT = /^(nav|menu|ad|ads|pager|gdpr|more|trending|popular|tags)$/
  const hints = new Map()
  const hintedEl = el => {
    let v = hints.get(el)
    if (v === undefined) {
      const cls = typeof el.className === 'string' ? el.className : (el.getAttribute('class') || '')
      v = (el.id + ' ' + cls).toLowerCase().split(/[^a-z0-9]+/).some(t => t && (HINT_START.test(t) || HINT_EXACT.test(t)))
      hints.set(el, v)
    }
    return v
  }
  const hintedBetween = (el, top) => {
    for (let e = el; e && e !== top && e !== doc.body; e = e.parentElement) if (hintedEl(e)) return true
    return false
  }

  for (const b of blocks) {
    const el = b.el
    b.text = el.localName === 'tr'
      ? Array.from(el.cells).map(c => tidy(c.innerText || '')).filter(Boolean).join(' · ')
      : tidy(b.parts.join(''))
    b.words = wordsIn(b.text)
    const r = el.getBoundingClientRect()
    b.x = r.left + window.scrollX
    b.w = r.width
    const style = getComputedStyle(el)
    b.font = parseFloat(style.fontSize) || 16
    b.weight = parseInt(style.fontWeight, 10) || (style.fontWeight === 'bold' ? 700 : 400)
    const h = el.closest('h1,h2,h3,h4,h5,h6,[role=heading]')
    b.level = !h ? 0 : (/^h[1-6]$/.test(h.localName) ? +h.localName[1] : (+h.getAttribute('aria-level') || 2))
    b.links = b.chars ? b.linkChars / b.chars : 0
    b.landmark = landmarkBetween(el, null)
    b.hinted = hintedBetween(el, null)
    b.prose = !b.level && b.words >= 8 && b.links <= 0.35 && !b.landmark && b.w > 120
  }

  // ── The main column ──────────────────────────────────────────────────────────────
  // Comments, related stories and the like are left out of the search for it, unless
  // they are most of the page's prose: then the page is its comments (a forum thread).
  let prose = blocks.filter(b => b.prose)
  const plainWords = prose.filter(b => !b.hinted).reduce((s, b) => s + b.words, 0)
  const allWords = prose.reduce((s, b) => s + b.words, 0)
  const useHints = plainWords >= 250 || plainWords >= 0.3 * allWords
  if (useHints) prose = prose.filter(b => !b.hinted)
  if (!prose.length) return 0

  const columns = []
  for (const b of prose.slice().sort((p, q) => p.x - q.x)) {
    const c = columns.find(c => Math.abs(c.x - b.x) <= 24)
    if (c) { c.words += b.words; c.items.push(b) } else columns.push({ x: b.x, words: b.words, items: [b] })
  }
  columns.sort((p, q) => q.words - p.words)
  const main = columns[0]
  const left = Math.min(...main.items.map(b => b.x))
  const right = Math.max(...main.items.map(b => b.x + b.w))

  // The content root: the innermost element that holds most of the prose. (All of it, not
  // only the column's: a product page's description, details and reviews sit at
  // different indents, and an article's lists and quotes are indented too.)
  const proseWords = prose.reduce((s, b) => s + b.words, 0)
  const held = new Map()
  for (const b of prose) {
    for (let e = b.el.parentElement; e; e = e.parentElement) held.set(e, (held.get(e) || 0) + b.words)
  }
  const depth = el => { let d = 0; for (let e = el; e; e = e.parentElement) d++; return d }
  let root = doc.body
  let rootDepth = 0
  for (const [el, words] of held) {
    if (words < 0.8 * proseWords) continue
    const d = depth(el)
    if (d > rootDepth) { root = el; rootDepth = d }
  }

  // Headings drawn as big bold text rather than marked as headings.
  const proseFonts = main.items.map(b => b.font).sort((p, q) => p - q)
  const bodyFont = proseFonts[Math.floor(proseFonts.length / 2)] || 16

  // ── The body ─────────────────────────────────────────────────────────────────────
  let body = []
  for (const b of blocks) {
    if (!b.text || (b.el !== root && !root.contains(b.el))) continue
    if (landmarkBetween(b.el, root) || (useHints && hintedBetween(b.el, root))) continue
    const name = b.el.localName
    if (!b.level && b.words >= 2 && b.words <= 14 && /\p{L}/u.test(b.text) && !/[.!?:;,…"”’)]$/.test(b.text) &&
        ((b.font >= 1.2 * bodyFont && b.weight >= 600) || b.font >= 1.45 * bodyFont)) {
      b.level = 3
    }
    const item = name === 'li' || name === 'tr' || name === 'dt' || name === 'dd'
    if (!b.level && b.links > 0.5 && b.words < 40) continue // a list of links
    if (!b.level && !item && b.words < 3) continue // a label: "Advertisement", "Share", a time
    if (b.level && b.links > 0.9 && b.words >= 4) continue // a teaser's linked headline
    if (b.w > 0) {
      const overlap = Math.min(b.x + b.w, right) - Math.max(b.x, left)
      if (overlap / Math.min(b.w, right - left) < 0.5) continue // beside the column, not in it
    }
    // A heading's own link mark ("#", "¶", "§") is not part of its words.
    if (b.level) b.text = b.text.replace(/^[#¶§]\s*|\s*[#¶§]$/gu, '')
    if (!b.text) continue
    b.spoken = b.text
    if (name === 'li') {
      const list = b.el.parentElement
      if (list && list.localName === 'ol') {
        const start = parseInt(list.getAttribute('start'), 10)
        const index = Array.from(list.children).filter(c => c.localName === 'li').indexOf(b.el)
        b.spoken = ((Number.isFinite(start) ? start : 1) + index) + '. ' + b.text
      } else {
        b.spoken = '• ' + b.text
      }
    }
    body.push(b)
  }
  if (!body.length) return 0

  // The headline: the page's main heading, in the body or just before it.
  const tops = blocks.filter(b => b.level === 1 && !b.landmark && b.text)
  const headline = tops.find(b => body.includes(b)) ||
    tops.filter(b => b.el.compareDocumentPosition(body[0].el) & Node.DOCUMENT_POSITION_FOLLOWING).pop() ||
    tops[0]
  const title = headline ? headline.text : tidy(doc.title || '')
  // What comes before the headline (a kicker, breadcrumbs) is not read, nor the headline
  // itself: it is said as the title.
  const at = headline ? body.indexOf(headline) : -1
  if (at >= 0) {
    const before = body.slice(0, at).reduce((s, b) => s + b.words, 0)
    const total = body.reduce((s, b) => s + b.words, 0)
    body = (before < 0.25 * total ? body.slice(at + 1) : body.filter(b => b !== headline))
  } else if (body[0] && body[0].level && body[0].text.toLowerCase() === title.toLowerCase()) {
    body = body.slice(1)
  }
  // A heading with nothing under it (its section was all links: "References", "Related")
  // is not read.
  for (let i = body.length - 1; i >= 0; i--) {
    const next = body[i + 1]
    if (body[i].level && (!next || (next.level && next.level <= body[i].level))) body.splice(i, 1)
  }
  if (!body.length) return 0

  // Where the address points (example.com/page#section): reading starts there.
  let start = 0
  let hash = ''
  try { hash = decodeURIComponent((window.location.hash || '').slice(1)) } catch {}
  if (hash) {
    const target = doc.getElementById(hash) || doc.getElementsByName(hash)[0]
    if (target) {
      const i = body.findIndex(b => b.el === target || b.el.contains(target) || target.contains(b.el) ||
        (target.compareDocumentPosition(b.el) & Node.DOCUMENT_POSITION_FOLLOWING))
      if (i > 0) start = i
    }
  }

  body.forEach((b, i) => {
    b.el.setAttribute('data-wc-body', String(i))
    b.el.setAttribute('data-wc-body-t', b.spoken)
    if (b.level) b.el.setAttribute('data-wc-body-h', String(b.level))
    if (i === start && start > 0) b.el.setAttribute('data-wc-body-start', '')
  })
  if (title) doc.documentElement.setAttribute('data-wc-body-title', title)
  return body.length
}
