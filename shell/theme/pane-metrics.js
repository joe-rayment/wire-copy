// Pane metrics (workspace-knw9x.1). After it paints, a pane settles its rows, then measures
// its own grid and rows and tells the app, which counts how many rows a page holds from these
// numbers — so a size changed in the stylesheet is followed by itself, with nothing to copy
// into the app.
//
//   gridPx        height the grid has when no "more" mark is showing
//   markTopPx     what the "more above" mark takes from the grid when it shows
//   markBottomPx  the same for "more below"
//   rowMinPx      the shortest a row is drawn (its content at its fullest, or the stylesheet's floor)
//   rowMaxPx      the tallest a row is drawn
//   sectionPx     what a section header takes (0 where the page has none)
//
// Everything is read with getBoundingClientRect, so all of it is in one space whatever the
// zoom, and only ratios leave this file. key / cols / rows are echoed from state.geometry:
// they say which screen and which window size the numbers belong to.
;(function () {
  'use strict'
  const H = el => el.getBoundingClientRect().height

  // cfg: { pane, send(report), stage, column, grid, marks: { top, bottom }, rows(mount) -> { rowMinPx, rowMaxPx, sectionPx } }
  // rows() builds its sample rows with mount(html, widthPx): the html is laid out, unseen, inside
  // the column (so every rule that styles a row styles the sample) and removed afterwards.
  function create (cfg) {
    let echo = null
    let shown = false
    let last = ''
    let frame = 0
    let timer = 0

    const host = document.createElement('div')
    host.setAttribute('aria-hidden', 'true')
    host.style.cssText = 'position:absolute;left:0;top:0;visibility:hidden;pointer-events:none;'
    cfg.column.appendChild(host)

    function mount (html, widthPx) {
      const box = document.createElement('div')
      box.style.display = 'flow-root' // wraps its child's margins, so its height is the child's whole footprint
      if (widthPx) box.style.width = widthPx + 'px'
      box.innerHTML = html
      host.appendChild(box)
      return box
    }

    // What a "more" mark takes when it shows, whether or not it is showing now.
    function markPx (el) {
      if (!el) return 0
      const copy = el.cloneNode(true)
      copy.classList.remove('hidden')
      if (!copy.textContent) copy.textContent = '▼ 8 more'
      const box = mount('')
      box.appendChild(copy)
      return H(box)
    }

    // Rows stretch to meet the footer (rows.css). A list too short to reach it even when
    // stretched keeps its rows at their natural height instead: #grid.sparse.
    function settle () {
      const grid = cfg.grid
      grid.classList.remove('sparse')
      const last = grid.lastElementChild
      if (last && last.getBoundingClientRect().bottom < grid.getBoundingClientRect().bottom - 1) grid.classList.add('sparse')
    }

    function measure () {
      frame = 0
      settle()
      if (!echo || !shown) return
      const stagePx = H(cfg.stage)
      if (!(stagePx > 0)) return
      try {
        const markTopPx = markPx(cfg.marks.top)
        const markBottomPx = markPx(cfg.marks.bottom)
        const up = el => (el && !el.classList.contains('hidden'))
        // Everything on the page that is not the grid, then what is left of the window for the
        // grid: right whether the page fits the window or has overflowed it.
        const around = H(cfg.column) - H(cfg.grid)
        const gridPx = stagePx - around + (up(cfg.marks.top) ? markTopPx : 0) + (up(cfg.marks.bottom) ? markBottomPx : 0)
        const rows = cfg.rows(mount)
        const report = Object.assign({ pane: cfg.pane, key: echo.key, cols: echo.cols, rows: echo.rows, gridPx, markTopPx, markBottomPx }, rows)
        const said = JSON.stringify(report, (k, v) => (typeof v === 'number' ? Math.round(v * 2) / 2 : v))
        if (said === last) return
        last = said
        api.last = report
        cfg.send(report)
      } finally {
        host.textContent = ''
      }
    }

    function soon () {
      if (!frame) frame = requestAnimationFrame(measure)
    }

    const api = {
      last: null,
      // Call at the end of every paint, with the state just painted and whether the pane is on screen.
      painted (state, visible) {
        echo = state && state.geometry ? state.geometry : null
        shown = !!visible
        settle()
        soon()
      },
      now: soon
    }

    // The window changed size by less than a terminal cell (no new state will come), a font
    // arrived, or a size was changed on <html> (zoom, a theme variable): measure again.
    new ResizeObserver(() => { clearTimeout(timer); timer = setTimeout(soon, 150) }).observe(cfg.stage)
    new MutationObserver(soon).observe(document.documentElement, { attributes: true, attributeFilter: ['style', 'class'] })
    if (document.fonts && document.fonts.ready) document.fonts.ready.then(soon)
    return api
  }

  window.wcMetrics = { create, height: H }
})()
