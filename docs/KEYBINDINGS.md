# WireCopy — complete keyboard reference

Every binding in the app, by context. This is the exhaustive list (more than the
in-app `?` help). Bindings are **dispatched** in
`src/WireCopy.Infrastructure/Browser/UI/TerminalInputHandler.cs`; each screen's
handler decides which commands it honours, so a key can do different things in
different screens (the **Overloaded keys** section lists those).

> **Source of truth for key _labels_:**
> `src/WireCopy.Infrastructure/Browser/UI/KeyRegistry.cs` maps every command to its
> canonical key label (`workspace-9k27.14`). The in-app popup, status-bar hints, and
> per-command hints interpolate from it, and `KeyRegistryEnforcementTests` drives the
> real dispatch to prove every advertised key resolves to a live command (and that no
> KeyChar-switch capital shadows a `Shift+` binding — the trap that once killed
> `Shift+L`). If you change a binding, change it in the dispatch switch **and** the
> registry; a stale label is a failing test, not a shipped bug. This doc is hand-kept —
> update it too when a binding moves.

> **⟳ Changed in the keybinding pass (`workspace-1dmr`)** rows are flagged `⟳`.
> Design rules applied: prefer Helix overlap; a capital (`Shift+`) letter is only
> used when its lowercase does a *related* thing; no `Ctrl+` combo that fights a
> universal terminal convention.

---

## Motion & view — work in every list/tree/reader screen

| Key | Action | Helix |
|-----|--------|-------|
| `j` / `k` (or `↓` / `↑`) | Down / up | ✓ |
| `h` / `l` (or `←` / `→`) | Collapse / expand group (in reader: narrow / widen) | ✓ |
| `gg` / `G` | Jump to top / bottom | ✓ (`gg`; `G` is vim, Helix uses `ge`) |
| `Ctrl+D` / `Ctrl+U` | Half-page down / up | ✓ |
| `{` / `}` | Paragraph up / down | — |
| `5j`, `10G` | Count-prefixed motion | ✓ |
| `Enter` | Activate / open the selected item | — |
| `b` / `Backspace` / `Esc` | Go back (history) | — |
| `Shift+B` | Go forward (history) | — | ⟳ *was the dead `Shift+L`* |
| `v` / `Tab` | Switch view (tree ⇄ reader) | — |
| `r` / `t` | Reader view / tree view | — |
| `:` | Command line (see **Command line** below) | ✓ (`:`) |
| `/` · `n` · `N` | Search · next · prev match | ✓ |
| `?` | Help (this list, in-app) | — |
| `Ctrl+P` | Cycle theme | (collides w/ "previous"/print — left as-is) |
| `q` / `Ctrl+C` | Quit | ✓ (`Ctrl+C`) |

---

## Link tree (a site's links)

| Key | Action | |
|-----|--------|--|
| `Enter` | Follow the selected link | |
| `Space` | Select / deselect the current item (multi-select) | |
| `s` / `Shift+S` | Save selected to default list / to a chosen list | |
| `p` / `Shift+P` | Send the marked stories (or the lit one) to audio and keep reading / the audio page | `workspace-ifd19` |
| `A` | Save **all** visible links to a list | *(capital kept: in the `s`/`S` save family)* |
| `g l` | Set up site layout (AI wizard) — also `:layout` | ⟳ *was `Ctrl+L`* |
| `g s` | **Add to routine** — pick a routine (or `+ New routine`), then choose sections / positions in pick mode (see below) | |
| `|` | Dock / undock the live browser sidecar — hidden to start; this hint pulses in the highlight colour when a page needs you there (login, robot check, block) | ⟳ *was `Shift+O`* |
| `y` | Adopt the sidecar's current page into the app | |
| `Shift+R` | Force refresh (bypass cache) | |
| `Shift+I` | Interactive refresh (log in by hand in the browser) | |
| `\` | Prefetch progress panel | |

## Reader view (an article)

| Key | Action | |
|-----|--------|--|
| `j` / `k`, `Ctrl+D` / `Ctrl+U` | Scroll · page | |
| `[` / `]` / `0` | Narrow / widen / reset width | |
| `e` | Regenerate article layout (re-run AI extractor) | ⟳ *was `Shift+E`* |
| `Shift+E` | Tune article layout visually (headline / body / ignore) | ⟳ *was `L`* — now an `e`/`E` pair |
| `f` · `<` / `>` | Speed-read on/off · slower / faster | |
| `Shift+F` | Read aloud on/off: the computer's own voice (`workspace-76pwr`). While it reads: `Space` stops · `j` / `k` next / previous paragraph · `<` / `>` slower / faster | new — the capital of `f`: both read on for you, one at a time |
| `s` / `o` | Save to list / open in system browser | |
| `p` / `Shift+P` | Send this article to audio and keep reading / the audio page | `workspace-ifd19` |
| `|` | Dock / undock the live browser sidecar | ⟳ |

## Reading list

| Key | Action |
|-----|--------|
| `Enter` / `d` | Open / remove item |
| `Shift+J` / `Shift+K` | Reorder items (pairs with `j`/`k`) |
| `Shift+X` | Clear the whole list (with confirmation) |
| `p` / `Shift+P` | Send to audio (a story, a marked selection, the article, or the open list) and keep reading / the audio page |

## Launcher (bookmark grid)

| Key | Action |
|-----|--------|
| `Enter` | Open the selected bookmark |
| `1`–`9` | Jump to bookmark by number |
| `o` | Open the URL bar |
| `a` / `d` | Add / delete bookmark |
| `Shift+J` / `Shift+K` | Reorder bookmarks |
| `c` | Setup / settings (**not** Collections here — see overloads) |
| `:rename` | Rename the selected bookmark |
| `Ctrl+P` | Cycle theme |

The launcher's top-right cell is split: READING LIST on the left and ROUTINES (amber) on the right, side by side on the one line; `Left` / `Right` (`h` / `l`) move between the two. Select ROUTINES and press `Enter` (or jump to it with its digit, e.g. `3`) to open the Routines home. `:routines` opens the same screen from anywhere.

## Routines home (`:routines`, or the ROUTINES half of the launcher)

Amber "routine mode"; one tile per routine sorted by name. `?` lists these keys in the pane.

| Key | Action |
|-----|--------|
| `Enter` | Open the routine |
| `1`-`9` | Jump to a routine |
| `n` | Name a new routine |
| `r` | Run the selected routine now |
| `Space` | Turn it on or off |
| `d` | Delete it (`y` / `n` to confirm) |
| `e` | See its last run (listed under `?` only) |
| Arrows / `h` `j` `k` `l` | Move |
| `Esc` | Back to the launcher |

## Routine page (Enter on a routine in the Routines home)

| Key | Action |
|-----|--------|
| `Enter` | Open or change what is lit |
| `1`-`9` | Jump to a tile |
| `a` | Add a site |
| `d` | Remove the lit site (`x` is reserved for cancelling a run) |
| `J` / `K` | Move the lit site later / earlier |
| `r` | Run now |
| `Space` | Turn the routine on or off |
| `↑` | To the bar, then type a site's address |
| `Esc` | Back to Routines |

## Schedule (SCHEDULE tile on the routine page)

| Key | Action |
|-----|--------|
| `Enter` | Choose a preset or flip a day |
| `Space` | Flip a day |
| `t` | Type the time |
| `Esc` | Done |

## Add a site (`a` on the routine page)

| Key | Action |
|-----|--------|
| `Enter` | Pick the lit site |
| `1`-`9` | Jump to a site |
| `o` | Type an address |
| `Esc` | Back |

## Pick mode (choosing a routine's sections and positions)

Opened from the routine page, or from `g s` on a link list. The list looks like the normal article list, but a routine follows **sections and positions, not specific links**. `?` lists these keys in the pane.

| Key | Action |
|-----|--------|
| `Space` | On a section header: add / remove the whole section · on a story: add / remove that story's **position** (e.g. #1, #3). The one key — "top 3" is Space on stories 1, 2, 3 |
| `Enter` | On a section's name: open it · on a story: does nothing (it never opens the article) |
| Arrows / `h` `l` | Move · close or open a section |
| `Ctrl+U` / `Ctrl+D`, `gg` / `G` | Page up / down · top / bottom |
| `Esc` | Save and go back (from `g s` you return to the same list position in normal colours) |

---

## Mail (`g m` from any screen, or `:mail`)

Wire Copy reads one mail account by itself while it is open (every five minutes, and at once
with `c`) and keeps the text of each new message here. It never changes or deletes mail. Each
mail that arrives is sent to audio by itself, one episode per mail, and its line says where it
stands: waiting, being narrated, in your podcast feed, too short to read aloud, left alone. The
home footer shows `g m` with "mail", "2 new mail" or "mail is not being read".

| Key | Action |
|-----|--------|
| `Enter` | Read the lit mail in the reader (`Esc` there comes back here, with that mail lit) |
| `p` | Send the lit mail to audio again (the same episode, not a second one) |
| `x` | Remove the lit mail from Wire Copy, after a `y` (it stays in your mailbox; an episode already made stays in the feed) |
| `Shift+P` | The audio page: narrating, in line, ready |
| `s` | Set up or change the mail account (address, password, server, folder, senders to take) |
| `c` | Look at the mailbox now |
| `1`-`9`, `↑` / `↓` | Jump to a mail / move |
| `?` | The page's keys |
| `Esc` | Back |

In the account form, `Enter` on an empty Password keeps the saved one; an empty Mail server
picks the provider's own (Gmail, iCloud, Fastmail, Yahoo, AOL); `Esc` steps back a field.

A mail open in the reader reads like any article (`/` find, `f` speed-read, `[` `]` width,
`Shift+F` read aloud) and `p` sends it to audio, the same episode as `p` on its tile. A kept mail
has no web address, so the keys that need one (`F5`, `Shift+R`, `o`, `|`, `a`, `s`, `v`, and `:`
commands such as `:add` or `:dump`) answer with one line saying why instead.

## Setup wizard (after `g l`)

| Key | Action |
|-----|--------|
| `↑` / `↓` (or `k` / `j`) | Preview the previous / next section |
| `Enter` | Save the layout exactly as shown |
| `Space` | Refine — point at the lead, or type a plain-English change |
| `z` | Undo the last refine (restore the previous layout) |
| `Esc` | Discard, leave the site unconfigured |

## Article-layout tuner (after `Shift+E`)

| Key | Action |
|-----|--------|
| `j` / `k` (or `↓` / `↑`) | Next / previous candidate element |
| `Space` | Cycle the element's role (headline / body / ignore) |
| `Enter` | Confirm and save |
| `Esc` / `q` | Cancel |

---

## Command line (`:` …)

Open with `:`. Available everywhere.

| Command | Action |
|---------|--------|
| `:<url>` or `:open <url>` / `:go` / `:o` | Open a URL |
| `:back` / `:b`, `:forward` / `:f`, `:home` | History back / forward / home |
| `:add` | Add the current page as a bookmark |
| `:rename <name>` | Rename the selected bookmark |
| `:collections` / `:readlater` | Open reading lists |
| `:new <name>` | Create a reading list |
| `:clear`, `:export`, `:cache` | Clear / export a list · cache controls |
| `:podcast` | Podcast generation |
| `:mail` | Mail Wire Copy took in — same as `g m` |
| `:routines` (alias `:schedules`) | Routines home — recurring episodes |
| `:layout` | Set up site layout (AI) — same as `g l` |
| `:layout clear` | Forget the saved link-list layout for this site |
| `:layout reset` | Forget the tuned/AI **article** selectors for this site |
| `:reanalyze` | Re-run layout analysis |
| `:dump` / `:dump-html` | Dump raw page HTML (debug) | ⟳ *was the `D` key* |
| `:config`, `:set <k> <v>`, `:settings` | Configuration |
| `:cred` / `:credentials`, `:cookies` | Paywall login credentials / cookies |
| `:logs` / `:log` | In-app log viewer (see below) |
| `:help` / `:h`, `:quit` / `:q` | Help · quit |

---

## Log viewer (`:logs`)

| Key | Action |
|-----|--------|
| `j` / `k` (or `↓` / `↑`) | Scroll one line |
| `Ctrl+D` / `Ctrl+U` | Half-page down / up |
| `gg` / `G` | Top / bottom (`G` re-enables tail-follow) |
| `f` | Cycle the minimum level filter (all → Debug → … → Error → Critical → all) |
| `/` | Filter to lines matching a search (message or source); empty clears |
| `c` | Copy the shown lines to the system clipboard (OSC 52) |
| `e` | Export the shown lines to `logs/wirecopy-export-<time>.txt` |
| `Esc` / `q` | Back to the previous screen |

> **Clipboard note:** `c` uses the OSC 52 escape, so the copy happens in your
> terminal emulator (works over SSH). It needs OSC 52 enabled, and under tmux
> `set -g set-clipboard on`. If your terminal blocks it, use `e` to export —
> that always works.

---

## Mouse

| Action | Effect |
|--------|--------|
| Scroll wheel | Scroll / move selection (SGR mouse sequences) |

---

## Overloaded keys (same key, context-dependent)

| Key | Meaning by screen |
|-----|-------------------|
| `c` | **Launcher** → Setup/settings · **elsewhere** → open Collections |
| `d` | **Launcher** → delete bookmark · **list** → delete collection · **items** → remove item |
| `h` / `l` | **tree** → collapse/expand · **reader** → narrow/widen width · **launcher** → grid left/right |
| `Space` | **tree** → select/deselect · **reader** → toggle speed-read (stops reading aloud when that is on) · **wizard** → refine |
| `o` | **launcher** → URL bar · **tree** → open selected link · **reader** → open page in system browser |

---

## Notes / known rough edges

- `c` doing two different things (Setup vs Collections) is a genuine overload — left
  unchanged in this pass; worth a future split.
- `Ctrl+P` = cycle theme keeps the "previous/print" connotation; left as-is.
- `Shift+R` / `Shift+I` (refresh / interactive-refresh) are a mutually-related
  capital pair, so they satisfy the "capital only if paired" rule; `A` (save-all)
  lives in the `s`/`S` save family.
- The app has **no user-remappable keybinding config** — all bindings are in code.
