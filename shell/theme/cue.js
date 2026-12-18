// Key cue beat (see cue.css). One helper, loaded by every pane that draws a cue.
//
// host(el, on) switches the beat on or off for everything under `el`. Switching ON
// starts the animation part-way through its cycle — by however far the wall clock is
// into the current period — so two panes that were switched on at different moments,
// in different pages, still rise and fall together. Idempotent: calling it again with
// the same value on every repaint does not restart anything.
window.wcCue = (() => {
  'use strict'
  function period () {
    const raw = getComputedStyle(document.documentElement).getPropertyValue('--wc-cue-period')
    const ms = parseFloat(raw)
    return Number.isFinite(ms) && ms > 0 ? ms : 1600
  }
  function host (el, on) {
    if (!el) return
    on = !!on
    if (el.classList.contains('wc-cue-host') === on) return
    el.style.animationDelay = on ? `-${Date.now() % period()}ms` : ''
    el.classList.toggle('wc-cue-host', on)
  }
  return { host }
})()
