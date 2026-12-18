// Wire Copy pane script: what every pane does the same way, written once.
// A pane is display-only. It paints the state the app pushes and nothing else; these are
// the pieces of that painting the panes share. Styles for all of it: theme/frame.css.
;(function () {
  'use strict'

  const $ = id => document.getElementById(id)

  // HTML-escape for every value put into an innerHTML template (titles, addresses and hints
  // come from arbitrary web pages): the five significant characters, quotes included, so a
  // value is also safe inside a quoted attribute. null and undefined give ''.
  const ESC_MAP = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }
  const esc = s => String(s == null ? '' : s).replace(/[&<>"']/g, c => ESC_MAP[c])

  // A full-width rule: more box characters than any window is wide; the element clips it.
  const RULE = '─'.repeat(500)

  // A key and what it does, as the footer shows it: [Enter]:open
  const kbd = (key, label) =>
    `<span class="kbd"><span class="brk">[</span><span class="key">${esc(key)}</span><span class="brk">]</span>:${esc(label)}</span>`

  // Text being typed, with an inverse block cursor on the character at `cursor` (a trailing
  // space when the cursor is past the end).
  function typed (buffer, cursor) {
    const buf = String(buffer == null ? '' : buffer)
    const cur = Math.max(0, Math.min(cursor == null ? buf.length : cursor, buf.length))
    const at = cur < buf.length ? buf[cur] : ' '
    return `<span class="typed">${esc(buf.slice(0, cur))}</span>` +
      `<span class="cursor">${esc(at)}</span>` +
      `<span class="typed">${esc(buf.slice(cur + 1))}</span>`
  }

  // The masthead's small label, and the mode the app is in (routine pick mode recolours the page).
  function paintMode (state, eyebrow) {
    document.documentElement.dataset.mode = state.mode || 'normal'
    document.documentElement.dataset.variant = state.modeVariant || 'amber'
    $('eyebrow').innerHTML = `<span class="tick">▌</span> ${esc(state.eyebrow || eyebrow)}`
  }

  // The one line about things sent to audio, in the masthead's readout. A warning
  // ("⚠ …", "✗ …") takes the warning colour.
  function audioLine (text) {
    if (!text) return ''
    return `<div class="hr-audio${/^[⚠✗]/.test(text) ? ' warn' : ''}">${esc(text)}</div>`
  }

  // The ':' and '/' prompt. The app draws it on the terminal's bottom row, which a pane covers,
  // so it is mirrored as state.promptLine = { prefix, buffer, cursor } (null when none is open)
  // and takes the place of the footer's key row, pinned to that row's height so the grid above
  // never moves.
  function paintPromptLine (state) {
    const footer = $('footer')
    const line = $('promptline')
    const p = state.promptLine
    if (!p) {
      footer.classList.remove('prompting')
      line.textContent = ''
      return
    }
    if (!footer.classList.contains('prompting')) line.style.height = $('footer-row').offsetHeight + 'px'
    footer.classList.add('prompting')
    line.innerHTML = `<span class="prefix">${esc(p.prefix)}</span>` + typed(p.buffer, p.cursor)
  }

  // The rules above the grid and over the footer.
  function paintRules () {
    for (const id of ['toprule', 'footer-rule']) if ($(id)) $(id).textContent = RULE
  }

  // Zoom: the shell keeps a font size; a pane's design size is 18px, so zoom = px / 18.
  function applyFont (px) {
    document.documentElement.style.zoom = String((Number(px) || 18) / 18)
  }

  window.wcPane = { $, esc, RULE, kbd, typed, paintMode, audioLine, paintPromptLine, paintRules, applyFont }
})()
