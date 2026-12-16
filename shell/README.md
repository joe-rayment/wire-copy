# WireCopy Desktop — single-window shell

One real headful Chromium window (Electron) hosting the **unmodified WireCopy TUI** in an owned,
fully styleable terminal pane (xterm.js; ghostty-web-ready seam), with live pages as secondary
`WebContentsView` panes. Never headless. Plan/evidence: `docs/single-window-shell-plan.md`,
epic `workspace-pdp8`.

## Run

```bash
./run                   # builds the TUI (Release), installs the shell on first run, launches
```

Container/CI (no setuid sandbox): `WIRECOPY_SHELL_NO_SANDBOX=1 ./run` — packaged and
normal desktop runs keep the Chromium sandbox ON.

Env knobs: `WIRECOPY_SHELL_CDP_PORT` (default 9223, loopback CDP for the .NET driver and gates),
`WIRECOPY_SHELL_TUI_DLL`, `WIRECOPY_SHELL_DOTNET`.

## Design contracts (do not regress)

- **Reader-primary**: boots full-window TUI and the page pane **starts hidden** — a story list
  no longer reveals it. It comes out only when asked (`|`, or a click on the rail) at a fixed
  minority fraction — never dominant — and from then on stays the person's choice. When a page
  needs them (login, robot check, block) the app does not open the pane itself: it **cues** the
  `|` hint (see *Key cue* below).
- **Focus doctrine, three layers** (empirically derived — see `docs/qa/electron-shell-spike/`):
  bounce, enforcement loop, and **key forwarding** (a keystroke that lands on a page in reader
  mode is re-sent to the terminal, never dropped). Click into the pane = deliberate → browser
  mode; Esc returns to reader. Page JS cannot fake the click (no synthetic mouseDown arrives via
  `input-event`).
- **One instance** (`requestSingleInstanceLock`): the TUI owns a shared profile + wirecopy.db.
- **TUI exit ⇒ app exit**: the TUI is the app; the shell is a display surface.

## Projected HTML panes (`launcher/`, `linktree/`)

In shell mode the launcher and the story list are also drawn as real `WebContentsView` panes
laid over the terminal region. They are **display-only projections**: the TUI keeps every
piece of logic and all keyboard handling, and each page just paints whatever the last pushed
state message contained (`window.__renderLauncher` / `window.__renderLinkTree`, fed by the
`launcherState` / `linkTreeState` shell-channel methods). No key handlers, no links, no
focusable elements. Open either with `?demo=1` to render its fixture standalone.

Designs are imported from claude.ai design project `153674f7`; colours live in
`launcher/tokens.css`:

| Pane | Design |
|------|--------|
| `launcher/launcher.html` | `Wire Copy Launcher.dc.html` + `Launcher Responsive.dc.html` |
| `linktree/linktree.html` | `Link Tree.dc.html` (workspace-h2caq — replaced the denser `Link Tree Responsive.dc.html`) |

### Interactive chrome (`handle/`)

`handle/` is the ONE pane that sends. It draws the browser sidecar's pull — a vertical bar on
the dock edge while the drawer is shut, the same bar laid horizontally over the top of the live
page once it is open — and a click on it raises exactly one message, `wch:toggle`.

It still holds no state and decides nothing. `wch:toggle` becomes `state.ptyProc.write('|')`:
byte-identical to a real keystroke at every layer above the pty. It must NEVER call
`setPaneVisible` directly. .NET owns the dock state in a `(_userWantsDock, _isDocked)` pair and
reconciles it on effectively every navigation (`BrowserSession.MinimizeWindowAsync`,
`BrowserOrchestrator.EnsureSidecarEngagedAsync`), while `setPaneVisible` early-returns on a
same-state call — so a shell-local flip makes the next `|` a silent no-op, leaves the status bar
and this pane's own `⇉ docked` badge lying, stops the spotlight following the selection, and lets
the next background preload slam the drawer shut again.

The rail is up whenever `|` would do something: the lens holds a page, the TUI says the page on
screen can be summoned (`railState.summonable` — true from the first list on, before the lens
has ever loaded), or a cue names its key.

Two further rules the handle does not share with its siblings:

- Its focus/key handlers are **mode-guarded**, unlike `launcher/` and `linktree/`. Those two can
  only ever be visible in reader mode, so their unguarded `focusTerm()` bounce is safe. The
  handle stays live in browser mode, where the page rightly owns the keyboard.
- Its bar is drawn twice — here at rest, and as a proxy inside `overlay.html` for the duration of
  a transition (the opaque stage covers the real one). Both load `handle/handle.css`, and both
  clip the bar's bloom to the same 8px window, or the hand-off pops when the overlay drops.

The display-only rule still binds `launcher/` and `linktree/` — they render, they never talk back.

**The px-mirror contract — the one thing to get right when restyling.** Each pane's responsive
`clamp()`s exist twice: once in CSS, once as px arithmetic in C# that converts terminal cells to
design px (`PaneCellPx` 11.2 / `PaneLinePx` 21.0 in `LinkTreeRenderer`). Change one without the
other and the pane silently disagrees with the TUI:

- **Columns** — `LauncherRenderer.ShellPaneColumns` / `LinkTreeRenderer.ShellPaneColumns` mirror
  the grid's `auto-fill` track. The pushed count *is* the rendered track count, and it is the
  same count arrow keys move through, so a mismatch sends the selection to a card the user isn't
  looking at. The link tree's track is `clamp(420px,40vw,700px)`: one wide column in the docked
  split, two on a laptop window, three only past ~2250px.
- **Rows** — `ShellPaneCardStridePx` / `ShellPaneChromePx` / `ShellPaneCellHeight` /
  `ShellPaneGridLines` feed `LinkTreeLayout.PaneBudgetLines`, the ceiling both admission loops
  honour. The pane spends 240–320px on its CRT masthead, rules and footer where the terminal
  spends five lines, and its cards are a fixed 165–242px, so a window budgeted in terminal lines
  alone admits a row the pane then slices in half at its clipping edge.

`gate-linktree-html.mjs` pins all of it against the running app — including that no card is
clipped (A11, D*d) and that the C# px estimate still tracks the real pane (A12).

## Key cue (`launcher/cue.css`, `launcher/cue.js`)

A **key cue** is how the app says "you probably need this shortcut now": the key is drawn as a
solid block in the highlight colour (`--tr-cue`, amber) with a slow pulse, next to a few words
of why. It is the one element allowed to ask for attention, so it is reserved for moments the
app cannot get past by itself. Today there is one: a page that needs the person in the live
page — robot check, login, cookie banner, 2FA code, paywall, redirect loop — cues `|`.

- **Who decides**: the TUI (`BrowserOrchestrator.LivePageCue`). It sends `railState
  { summonable, cue: { key, action, reason } | null }` and carries the same cue on
  `linkTreeState.cue`. The shell never invents one. No cue while the live page is already out
  (the request has been answered), none for a region block (the live page cannot fix it), none
  for an unclassified background failure (its fix is `Shift+R`).
- **Where it draws**: the rail (`body[data-cue]`), the link-tree footer (`.f-cue`), and the
  terminal itself — the status-line alert and the gate box. The TUI marks cued cells with
  **SGR 53 (overline)**, which it uses for nothing else; `term.html` restyles
  `.xterm-overline` as the cue. In a plain terminal the same cells are simply a solid
  warning-colour block, no pulse.
- **One beat**: `.wc-cue-host` animates the inherited custom property `--wc-cue-beat` (0→1→0
  every `--wc-cue-period`); `.wc-cue` children derive colour and bloom from it, and
  `wcCue.host(el, on)` phase-locks the animation to the wall clock so three separate panes
  pulse together. `prefers-reduced-motion` holds it at full strength, unanimated.
- **Adding a cue for another key**: return a `KeyCue` with that key from the orchestrator; the
  status line and footer draw any key, the rail only its own.

`gate-d2-reveal.mjs` pins the hidden start and the cue end to end.

## Gates

`gates/` — outcome-asserted, headful under Xvfb, OS-level keys via xdotool (CDP key dispatch
would bypass focus routing and fake results). Each gate builds what it needs and owns its
display/port. Run e.g. `node gates/gate-p1.mjs` from `shell/` (see each gate's header).

Host packages the harness shells out to: `Xvfb`, `openbox`, `xdotool`, and ImageMagick's
`import` (screenshots) — `apt install xvfb openbox xdotool imagemagick`.

## Packaging (workspace-mwer)

```bash
shell/build-desktop.sh          # full artifacts for THIS host (AppImage/tar.gz on linux, unsigned zip on mac)
shell/build-desktop.sh --dir    # fast unpacked dir target (what gate-p7-packaged verifies)
```

The script stages into a throwaway `/tmp` dir (the repo is a shared volume — platform
binaries never persist here), publishes the **self-contained** WireCopy.API for the host
RID (folder publish, untrimmed — the Playwright node driver is loose content), installs
runtime deps, and runs electron-builder. The package:

- bundles the API under `resources/api` (no .NET on the machine), spawned as its own apphost;
- needs **no Playwright browser download** — shell mode attaches to the app's own Chromium;
- ships **no second Node**: the page driver runs on the app's own executable started as
  plain Node (`driver-node.sh`, put where the driver's 116 MB Node was). Dev runs the
  same way (the shell sets `PLAYWRIGHT_NODEJS_PATH`). The build runs the driver from
  where it landed and fails if it cannot find the app. Needs Electron's RunAsNode fuse,
  which is on by default; a build that turns it off must ship the driver's Node again;
- keeps the **Chromium sandbox ON** (a bare launch in a sandbox-less container aborts; the
  `--no-sandbox` argv is strictly container/CI launch input, never baked);
- writes logs + TUI state under the OS userData dir instead of the repo;
- declares PDF, Word, PowerPoint and `.webloc` files, so the Dock icon / file manager hands
  them over; a `.webloc` is read by `link-file.js` (XML and binary property lists) and its
  page is read aloud (`readPage` on the control channel, as a web address dropped on the
  window is; drop.js tells a link dragged in from outside from one dragged inside the app).

macOS artifacts (zip, arm64/x64, unsigned per the v1 install plan) build with the same
script **on a mac host** — cross-building from linux can't produce the native node-pty
or app bundle. The `./run` dev flow is untouched.
