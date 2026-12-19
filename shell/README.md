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

### One theme (`theme/`)

Every pane is drawn from one theme. A pane's own stylesheet holds only what that pane alone
draws; nothing in it, or in a pane's script, is a literal type size or a row height.

| file | what it is |
|------|------------|
| `theme/tokens.css` | every colour, type size and spacing, one variable per role: `--tr-type-title`, `--tr-type-headline` (a row's first line, on every screen), `--tr-type-meta`, `--tr-row-gap`, `--tr-row-pad-y` … The home screen overrides a few of them (the wordmark's size, a roomier masthead) and nothing else |
| `theme/frame.css` | the page around the grid: masthead, the rule under it, "more" marks, the grid, footer, key hints, the `:` prompt |
| `theme/rows.css` | a row (its tab, hairline, rail, name, other lines, the group it belongs to at the end of its name's line, a hint that reads as a warning), the one-line row, and the framed pair |
| `theme/pane.js` | what every pane's script does the same way: escaping, a key hint, typed text with its cursor, the prompt line, the mode, zoom |
| `theme/pane-metrics.js` | a pane measuring its own grid and rows for the app (below) |
| `theme/cue.css`, `theme/cue.js` | the key cue (below) |

**Changing the look in one place.** Make headlines bigger with `--tr-type-headline`, rows
roomier with `--tr-row-pad-y`, the black between rows with `--tr-row-gap`. A row's height is
`calc()`-ed from those (`rows.css`: its first line, which may wrap to `--row-head` lines, plus
`--row-sub` further lines), so the row grows, the pane measures the new row, and the app sends
fewer rows to the page. Nothing in C# changes.

**A new screen** is a state message for one of the two panes, not new styles: a list of tiles
goes to the launcher pane as a `TileScreen`, a list of stories under headers to the story pane
as a `LinkTreeViewState`.

**A question** is asked on the page the person is looking at, never in a box of the terminal's
that the pane would cover. The app has one way to ask each kind (`PaneAsk` in
`src/WireCopy.Infrastructure/Browser/CommandHandlers/`): a line to type, a field of a form, a
short form, a yes or no and a typed `DELETE` all go to the footer row of the pane that is
showing (`state.promptLine`; a secret is sent as dots). A wizard's card over a story list (the
site-layout setup on `g l`, "Which routine?" on `g s`) is the story pane's own box
(`state.chooser`, `WizardCardHost`), standing on the footer so the stories stay in view. In a
plain terminal each keeps the terminal's prompt or box.

**A screen that is not a view** (Settings) hands itself the page while it is open
(`CommandContext.SetScreenPainter`): everything that re-renders "the current page" repaints
that screen, so what one of its rows reports shows on it and not on the page underneath.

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

The display-only rule still binds `launcher/` and `linktree/`: they render, and the only thing
they say back is what they measured on themselves (below).

**Who knows how tall things are (`theme/pane-metrics.js`, `PaneGeometry`).** The app decides how
many rows a page holds; the stylesheet decides how tall a row is. The app no longer keeps a copy
of the stylesheet's sizes. After every paint a pane measures itself and reports:

| field | what it is |
|---|---|
| `gridPx` | the grid's height when no "more" mark is showing |
| `markTopPx`, `markBottomPx` | what each "more" mark takes from the grid when it shows |
| `rowMinPx`, `rowMaxPx` | the bounds a row is drawn between |
| `sectionPx` | what a section header takes (story list) |
| `key`, `cols`, `rows` | echoed from `state.geometry`: which screen and which terminal size the numbers are for |

It travels `wclau/wclt.reportMetrics` → `ipcMain 'wc:paneMetrics'` → the channel event
`paneMetrics` → `IShellChannel.PaneMetricsReported` → `PaneGeometry.Report`. The renderers ask
`PaneGeometry.For(pane, key, cols, rows)` and count rows from the answer
(`LauncherRenderer.PaneRows`, `LinkTreeRenderer.ShellPane`). A frame drawn before the pane has
reported for that screen and size uses an estimate (`LauncherRenderer.EstimatePane`, the
constants in `LinkTreeRenderer`); when the report then disagrees, the frame is drawn again
through the resize path (`IResizeDetector.Nudge`). So:

- **Restyling needs no change in C#.** Change a size in the theme and the row counts follow.
  `node shell/gates/probe-screens.mjs theme` shows it on the running app: it sets one theme
  variable (`PROBE_VAR`, default `--tr-type-headline=21px`) and prints the type and the row
  counts before and after on the launcher, a tile screen and a story list.
- **The estimates only matter for one frame.** If they drift far from the stylesheet the first
  frame on a screen is redrawn a moment later with a different row count; re-fit them from the
  probe's `metrics` lines when that becomes visible.
- **A row's lines are the app's.** It counts how many lines of text the fullest row of a screen
  carries (`TileScreenRenderer.ShapeOf`) and sends it as `state.rowLines`; the pane turns that
  into the row's height.
- **Columns are still the app's.** Tile grids are always two columns
  (`ResponsiveGrid.FixedColumns`); the pushed count *is* the rendered track count and the count
  arrow keys move through.
- **The story list still counts in lines.** Its admission loops price a row at
  `round(rowMinPx / 21.9)` lines and a header at two or three, inside a budget made from the
  measured grid (`LinkTreeRenderer.GridLinesFor`). The terminal draws the same window underneath.

## Key cue (`theme/cue.css`, `theme/cue.js`)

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
  window is; drop.js tells a link dragged in from outside from one dragged inside the app);
- declares on macOS that it opens web addresses (`build.mac.protocols`: `http`, `https`),
  which is what makes the Dock offer its icon an address dragged out of a browser; the
  address arrives as `open-url` and its page is read aloud. An address named on the
  command line, or sent by a second launch, is read the same way. (`./run` adds the same
  declaration to the two bundles it works with: `scripts/claim-web-addresses.js`.)

macOS artifacts (zip, arm64/x64, unsigned per the v1 install plan) build with the same
script **on a mac host** — cross-building from linux can't produce the native node-pty
or app bundle. The `./run` dev flow is untouched.
