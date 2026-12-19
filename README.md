# WireCopy

A quiet, keyboard-driven reader for the web — one screen, no ads, no popovers, no noise.

<p align="center">
  <img src="docs/assets/title-card.gif" alt="Wire Copy — a quiet, keyboard-driven terminal reader for the web. No ads, no popups, no tracking." width="900" />
</p>
<p align="center"><sub><a href="https://cdn.jsdelivr.net/gh/joe-rayment/wire-copy@main/docs/assets/wirecopy.mp4">▶ Watch the demo (1m 10s)</a></sub></p>

## What you can do with it

- **Bookmark your favourite news sites and blogs** and jump straight back to them — no tab bar to wrangle, just a grid of named cards on the launcher.
- **Browse pages from the keyboard** — articles and link lists render as a clean tree without ads, cookie banners, share widgets, or layout chrome. Aggregators like Techmeme and Hacker News work too: outbound story links are treated as the content they are.
- **Keep the real page in view** — the sidecar docks a slim live browser beside the terminal that scrolls to and highlights whatever you select, so you never lose the page's visual context.
- **Let AI lay out a site for you** — press `g l` once per site and the setup wizard reads the page, asks only the questions it genuinely can't answer (each option lights up on the live page — you can click the answer in the browser window), and previews the resulting layout *as the actual link tree* before anything is saved.
- **Read articles in a focused reader view** — pick a comfortable width, search inside the page, tune the extraction visually when a site misbehaves, and turn on speed-reading when you want to skim.
- **Have an article read to you, now** — `Shift+F` in the reader and the computer's own voice reads from where you are, the marker following it paragraph by paragraph. Nothing is generated ahead of time and nothing is kept. See [Read aloud](#read-aloud-shiftf).
- **Have a web page read to you while you follow along in your browser** — drag the page's address from your browser onto Wire Copy and its voice reads the body of the page, headings included, skipping the navigation, sidebars, adverts and comments, like a deck read out while you turn the slides. See [Read a page aloud](#read-a-page-aloud-drop-its-address).
- **Save articles to reading lists** for later, with read / unread tracking and per-item caching so everything still works after you've closed the tab.
- **Send what you are reading to audio** — press `p` on a story, a marked handful, the article you are in, or a whole reading list, and carry on reading: it is narrated behind the page into an M4B with chapter markers and (when set up) published to your podcast feed. The page you are on says how far it is and when it is ready.
- **Schedule recurring episodes** — recipes pull named sections from your sites on a schedule (unattended), assemble an episode, and publish it, with a quality floor so you never get a near-empty one.
- **Save from your iPhone and hand over by AirDrop** — share a page in Safari and it is sealed and kept on the phone; near a computer, AirDrop what you saved and it lands in the Reading List and is deleted from the phone. No pages go through iCloud or over the internet. See [Save from your iPhone](#save-from-your-iphone).
- **Forward a newsletter and find it in your podcast app** — give Wire Copy a mail address you forward newsletters to, and while it is open it reads that mailbox by itself, keeps the words of each new mail, and narrates each one into your podcast feed. Nothing else needs to be running. See [Mail in](#mail-in-g-m).
- **Read a private document on a comfortable screen** — drop a PDF, Word or PowerPoint file on the app and read it in the reader as one uninterrupted flow, with page numbers and running headers stripped. It is held in memory only and is gone when you quit; nothing about it is saved, logged or sent anywhere, and it works with no network. See [Private documents](#private-documents-pdf-word-powerpoint).
- *(advanced)* **Anti-detection browsing** via patched Playwright for sites that block bots, and **paste-once login cookies** (encrypted at rest) for paywalled sources you already pay for.

<p align="center">
  <img src="docs/assets/wire-copy-june11.gif" alt="WireCopy in action — browsing a site's link tree and reading in the terminal." width="640" />
</p>

For the technically curious: a .NET 10 terminal browser with Helix-style keybindings (`j`/`k`/`h`/`l`/`gg`/`G`), a distraction-free reader view, and a pipeline that turns saved articles into M4B audiobooks with chapter markers and an optional podcast feed published through audio-engine.

> **Note:** When browsing websites with this tool, respect each site's robots.txt and Terms of Service. WireCopy is for educational and personal use.

## Quick Start

```bash
git clone https://github.com/joe-rayment/wire-copy.git
cd wire-copy
./run
```

`./run` is the one way to launch the app: it builds the .NET app (Release), installs the Electron desktop shell on first run (a one-time `npm install` that downloads Electron), and opens the shell window. It needs **Node.js** on your PATH. On Linux with no display it starts a virtual display (Xvfb, via `xvfb-run`) automatically; the browser is always headful, never headless. Running `./dotnet run --project src/WireCopy.API` directly is refused with "WireCopy is a desktop app — launch it with ./run".

The `./dotnet` wrapper bootstraps a workspace-local .NET 10 SDK into `./.dotnet/` on first use — no system-wide dotnet install required. If you'd rather type `dotnet` than `./dotnet`, add the repo root to your PATH: `export PATH="$PWD:$PATH"`.

Podcast generation additionally requires `ffmpeg` on your PATH (`apt install ffmpeg` / `brew install ffmpeg`).

See [docs/SETUP.md](docs/SETUP.md) for full setup, including credential configuration.

## Features

- **Launcher** — Bookmark grid with numbered quick-jump shortcuts, a URL bar, and a one-key Setup screen (`c`)
- **Link Tree** — Browse a page's links in a categorized, collapsible tree (content, navigation, external, footer), with aggregator-aware classification
- **Live browser sidecar** — A real browser docks beside the terminal showing the page zoomed out, in its desktop layout, so a whole run of stories is in view; it follows your selection, and the highlight travels from story to story as you move; `y` adopts whatever page you navigated it to. It starts hidden — `|` brings it out — and when a page needs you there (login, robot check, cookie wall) the `|` hint pulses in the highlight colour
- **AI site setup** (`g l`) — A preview-first wizard infers a durable, reusable layout per site; what you confirm is the real rendered tree, not a description of it
- **Private documents** — Drop a PDF, Word or PowerPoint file to read it as clean text, held in memory only (`g d` lists the ones open)
- **Reader View** — Distraction-free article reading with adjustable width, search, speed-reading, and a visual layout tuner (`Shift+E`) for stubborn sites
- **Read aloud** (`Shift+F`) — the computer's own voice reads the article in the reader, in real time; on a Mac, with the best voice installed
- **Read a page aloud** — drop a web address (or a `.webloc`) on the app: the page's body, found by how the page is laid out, is read aloud from its first line
- **Collections** — Save articles to reading lists with read/unread tracking and per-item caching
- **Save from iPhone** (`g p`) — pages sealed on the phone are handed over by AirDrop, filed in the Reading List, and deleted from the phone
- **Send to audio** — `p` turns a story, a selection, an article or a reading list into a narrated M4B with chapter markers; it never takes the screen, sends line up one behind another, and `Shift+P` opens the audio page
- **Scheduled recipes** — Recurring podcast episodes assembled from named site sections (`:schedule`)
- **Helix-style keybindings** (`j`/`k`, `h`/`l`, `gg`/`G`) and in-page search (`/`, `n`/`N`)
- **In-app log viewer** (`:logs`) — scroll, filter by level, search, and **copy** (OSC 52 clipboard) or **export to a file** the recent log entries, so you can capture a problem's exact details without leaving the app
- **Page caching** for instant back/forward navigation, plus background prefetch of likely next reads
- **Anti-detection browsing** via Patchright (patched Playwright) for sites with bot protection

## Private documents (PDF, Word, PowerPoint)

For the document you would rather not read on a laptop page view and cannot send to another device.

**Hand it to the app** — any of these:

- **Drop it on the window.** While a file is over the window the app says *Drop to read*. It does not matter which part you drop it on: a web page showing in the live pane never sees the file.
- **Drop it on the icon.** The packaged app takes PDF, Word and PowerPoint files on its Dock icon. When you run from the repo with `./run`, the Dock icon is Electron's own and refuses files, so `./run` makes a droplet for it — `shell/deps/<platform>/Wire Copy.app` on macOS (a `.desktop` launcher on Linux). Drag that into the Dock once and drop files on it; it starts the app, or hands the file to the app if it is already running.
- **Name it:** `./run report.pdf notes.docx`, or type a path (or a `file:` address) after `:open`.

**What you get.** One clean column of text in the reader: page numbers, running headers and footers and the table of contents are removed; a paragraph cut by a page break is joined back together and line-end hyphens are repaired; columns are read in order; a footnote follows the paragraph it belongs to as a *Note:*; tables read row by row. Search (`/`), speed-reading (`f`), width (`[` `]`) and themes work as for any article. `Shift+R` reads the file again.

**Presentations.** A PowerPoint file, or a PDF that is a slide deck (pages on their side, shaped like a screen or made by a slide program), is read slide by slide so you can listen while you page through the deck: each slide opens with a heading, *Slide 4: Costs*, numbered as PowerPoint numbers it, then its text in the order you would read it — a column's heading with the text under it, a group kept together, bullets with their depth (`•`, `–`, `·`) and numbers, a SmartArt diagram in its own hierarchy, tables row by row, then the speaker notes. Pictures are not described. Nothing is joined across two slides; slide numbers, footers and a stamp that repeats on most slides are left out. From a PowerPoint file the order comes from the boxes themselves; from a PDF it is worked out from where the text sits, so the lettering inside a chart can come through as loose figures.

Several documents can be open at once: `g d` lists them (Enter reads one, `x` forgets one immediately).

**What is kept: nothing.** A document lives in the app's memory and nowhere else.

- It is never written to the page cache, the article cache, a reading list, a bookmark or the log, and it is never narrated, sent to the AI layout service or shown in the live browser. The keys that would do any of that answer with one line instead (for example *Not saved — documents stay in memory only and are gone when you quit*).
- A log line that would mention a document — its path, file name, title or any five words running from its text — is replaced by `[withheld: this line mentioned a private document]`.
- Quitting the app is the end of it; `x` in the list forgets one sooner.
- Nothing here needs a network connection.

**What it cannot read.** Scans (pictures of pages with no text), password-protected files and the old `.doc` / `.ppt` formats are refused with the reason. Magazine-style pages (three columns with boxed tables) can come out in the wrong order.

The claims above are checked by `shell/gates/probe-documents.mjs` (`--open`, `--leaks`, `--arrive`, `--icon`, `--shelf`; add `--offline` to pull the network cable): it drives the real app, then searches every file the session wrote for strings planted in the documents.

## Mail in (`g m`)

Forward a newsletter to an address Wire Copy reads, and it is in your podcast feed by the time you open your podcast app.

**Set-up, once.** `g m`, then `s`: the mail address, its password (for Gmail and iCloud an *app password*, made in the account's security settings), and, for providers other than Gmail, iCloud, Fastmail, Yahoo and AOL, the name of the IMAP server. On the second step, a folder (a Gmail label is a folder) and, if you like, the senders to take mail from. An everyday inbox with neither set means every new message is taken: name a label, or your own address, so only what you forward is.

**What happens.** While Wire Copy is open it looks at the mailbox 20 seconds after it starts and every five minutes after that (`c` looks now). Mail that was already there when the account was set up is left alone. Each new message's words are kept (for a forwarded newsletter, the original sender and subject, without the forwarding header, the footer, the tracking pixel or the web addresses) and sent to audio by itself, one episode per mail. The Mail page lists what was kept, newest first, and says where each one stands: waiting, being narrated, in your podcast feed, too short to read aloud, or left alone and why. The home screen's footer says when new mail has arrived and when mail is not being read.

**On the Mail page.** `Enter` reads a mail in the reader, `p` sends it to audio again (the same episode, not a second one), `x` removes it from Wire Copy after a `y`. `Esc` in the reader comes back to the Mail page.

**What Wire Copy does with your mailbox.** It opens it read-only: it never marks, moves or deletes mail, and removing a mail in Wire Copy leaves it in the mailbox. The password is kept encrypted with the app's own key, never written to a log, and only sent over an encrypted connection whose certificate checks out (port 993, or STARTTLS on any other port); a server that offers no encryption is refused and told nothing. A mail's HTML is read for its words only: no picture, link or tracking pixel in it is fetched. Kept mail is never handed to the live browser, the page cache, a bookmark or a reading list; the keys that would do that answer with one line instead.

**Limits.** Wire Copy reads mail only while it is open: mail that arrives while it is closed is taken the next time it starts. One account, one folder. A message nested deeper than 256 tags, or one larger than 10 MB, is listed as left alone. It has been checked against a local mail server (smtp4dev behind a TLS front), not against Gmail or iCloud themselves.

Checked by `shell/gates/probe-mail.mjs` (`--arrive`, `--audio`, `--read`, or `--all`; `--feed` on its own with the real audio-engine): it types the account into the real app, sends mail over SMTP, and reads the Mail page, the reader, the files on disk, the mailbox and the podcast feed.

## Save from your iPhone

Save a page on the phone now, hand it to a computer later with AirDrop. Once it is handed over it is gone from the phone.

**How it works**

1. In Safari on the phone: Share → **Save to Wire Copy**. The page (its address, title and content) is sealed on the phone and kept there as a file.
2. Near a computer: run **Wire Copy Checkout** on the phone, tap the computer in the AirDrop list, then OK. The sealed pages go to that computer and are deleted from the phone.
3. Wire Copy finds them in Downloads, files them in the Reading List, removes the files, and says so in the status line. If it was closed, it does that the next time it starts.

There is nothing to scan and nothing to pair. `g p` (or **+ Save articles from iPhone** in the Reading List) shows these steps and what has arrived.

**Set-up, once.** The phone side is two iOS Shortcuts you build by hand, 11 actions in all — there is no app to install. Press `g p`, then Enter: the steps are shown on the computer, to read while you build on the phone. There is nothing to paste: the script the phone runs is a file Wire Copy keeps in the Shortcuts folder of your iCloud Drive.

**More than one computer.** Each computer has its own key and adds its own line to that file, so the phone seals every page for all of them. Which computer gets the pages is the one you tap in the AirDrop list. A page saved before a computer first ran Wire Copy is not sealed for it: AirDropped there, it is left in Downloads, and Wire Copy says so and says to AirDrop it on to the computer that can open it.

**What goes where**

- *Through iCloud:* one file, `Wire Copy/save-script.txt` in the Shortcuts folder of iCloud Drive: the script, with each computer's name and public key in it. Never a page.
- *On the phone:* the sealed pages, in a folder On My iPhone (not iCloud Drive), until checkout. A sealed page can be opened only by one of your computers' keys — not by the phone. If iCloud Backup is on, a backup made while pages are waiting includes them, sealed.
- *Between the phone and the computer:* AirDrop, device to device.
- *On the computer:* its own key (`phone/till.json` in the app's data folder) and the collected pages, which are ordinary Reading List items. In Downloads, Wire Copy reads only files named `wirecopy-…` and opens nothing else. Nothing listens on the network.

**Limits**

- None of the Apple side has been run. The two Shortcuts have never been run on an iPhone; neither has AirDrop, iCloud Drive carrying the file to a phone, or a macOS permission prompt; and the place Wire Copy looks for the iCloud Drive folder on a Mac (`~/Library/Mobile Documents/iCloud~is~workflow~my~workflows/Documents`) has not been checked on a Mac. If it is not there, `g p` says so and shows the code instead. What is checked is everything on the computer, with one folder standing in for iCloud Drive and another for Downloads, and the phone's script run in Chromium and in WebKit built for Linux (Safari's engine, not Safari).
- AirDrop gives Wire Copy no way to tell the phone that a page arrived, so the phone deletes on your OK, after AirDrop says it sent them.
- macOS asks before Wire Copy may read Downloads, and may ask about iCloud Drive. Without Downloads, Wire Copy says so in the status line and on the `g p` screen, and the pages stay in Downloads.
- Safari only, and `https` pages only.
- A computer with no iCloud Drive folder (Linux, or iCloud Drive off) shows a code on `g p` instead: the phone scans it and hands the pages over on the local network, where the computer listens only while that screen is open. That route uses a different pair of shortcuts, set out on the page the code opens.
- A private document on screen refuses `g p`, like every other key that is not reading.

Checked by `shell/gates/probe-phone.mjs` (`--airdrop`, `--collect`, `--guide`, `--entry`, `--webkit`; add `--offline` to pull the network cable): it drives the real app, runs the published script in a headed browser, drops the sealed file into the folder standing in for Downloads, and reads the screens. `--collect` and `--guide` cover the code route; `--webkit` runs the script in a headed WebKit window (`bash scripts/sandbox-x-env.sh --webkit` installs one).

## Site layout setup (`g l`)

Sites vary wildly in how they structure their pages. Press `g l` on any link-list page:

- **Unconfigured site** → a short entry card: *Let AI find the stories* (recommended), *Document order* (every link, no AI), or *Compare all strategies* (probe and preview Document Order / AI Curated / RSS side by side).
- **AI setup** → the model reads the page and proposes a reusable pattern. If it's genuinely unsure between concrete alternatives it asks — at most three questions, each option highlighted live on the sidecar page so you answer by looking (or by clicking the element in the browser window). Then it shows the **result**: the candidate layout applied to the real link tree, with per-section match counts and honest coverage ("124 of 187 story links covered"). `Enter` saves exactly what you see, `Space` adjusts (point at the lead story or steer with free text), `Esc` discards.
- **Self-test gate** — a proposal that matches (almost) none of the page's links is never shown; the wizard automatically retries once with the mismatch fed back, and failing that says so plainly instead of presenting garbage.
- **Already-configured site** → a compact summary with *Reconfigure with AI*, *Reset to document order*, and *Compare all strategies*.

Saved layouts are durable (CSS-selector / URL-pattern based, never tied to specific article URLs) so they keep working as the site's stories change. The AI strategy needs an OpenAI key and costs a few cents per setup; the result is cached per domain. Command-line equivalents: `:layout`, `:layout clear`.

## Read aloud (`Shift+F`)

A quick voice for what you are reading now. It is not the podcast: nothing is generated ahead of time, nothing is saved, and audio-engine is not involved.

- `Shift+F` in the reader starts it from the paragraph the marker is on (from the headline when you are at the top). The marker moves to each paragraph as it is spoken.
- `Shift+F` or `Space` stops it. `j` / `k` jump to the next / previous paragraph. `<` / `>` change the rate; the rate is remembered.
- Leaving the article, or quitting, stops it. Speed read (`f`) and reading aloud take turns: starting one stops the other.
- A private document can be read aloud too. Its text is handed to the speech program directly, never on a command line where another program could see it.

**The voice.** Wire Copy uses the computer's own speech program: `say` on a Mac, `espeak-ng` on Linux. On a Mac it picks the best voice installed for your language — a Premium one, then an Enhanced one — and otherwise uses the Mac's system voice. Settings (`c` on the launcher) has a **Read-aloud voice** row: Enter steps through *best installed*, *system voice*, and each installed voice. Choose *system voice* to hear a Siri voice: `say` only uses one when it is the Mac's system voice. Better voices are a free download in macOS: System Settings › Accessibility › Spoken Content (Read & Speak on newer versions) › System voice › Manage Voices. If a voice cannot be used, Wire Copy says so and carries on with the system voice.

**Speed.** The first word does not wait for anything it can do without, and neither does the next paragraph:

- While it reads, one more run of the speech program is kept started and waiting for its words, so the next paragraph, and `j` / `k`, go to a program that has already started. Nothing is kept waiting when nothing is being read: stopping ends it too.
- The list of installed voices (`say -v ?`) is asked for in the background when the reader first shows an article, and again behind the voice each time reading starts. `Shift+F` uses the list as remembered. When a better voice has been installed since, the next paragraph is read with it, and a line says so. Pressed before the list has ever come back, `Shift+F` waits 0.4 s at most, then starts in the system voice and changes to the best one at the next paragraph.
- A voice chosen by name in Settings, or the system voice, needs no list at all.
- Measured on Linux with `espeak-ng`: 60 to 80 ms from `Shift+F` going down to sound; about 10 ms between one paragraph's sound ending and the next one's beginning; under 30 ms from `j` or `k` to the paragraph skipped to, with 2 or 3 ms of silence. A change of rate still starts a new speech program: 60 to 85 ms.

**Limits**

- `say` itself has never been run: there is no Mac where this is built. What Wire Copy asks of `say`, and what it does when a voice fails or says nothing, is checked against a stand-in script; how the real voices sound, how quickly they start, and how much of that the waiting program saves, is not.
- A paragraph is the unit: starting again, skipping, or changing the rate begins a paragraph from its first word.
- Windows has no speech program wired up: the key answers with one line.

Checked by `shell/gates/probe-speak.mjs` (`--read`, `--none`, `--mac`, `--document`, `--speed`; add `--offline` to pull the network cable): it drives the real app with a real speech program, records what comes out of a sound server, and turns the recording back into words to compare with the paragraph the marker is on (`bash scripts/sandbox-x-env.sh --audio` installs what it needs).

## Read a page aloud (drop its address)

For reading along in your own browser: Wire Copy's voice reads the page while you look at it where you already are, the way a deck is read out while you turn the slides.

- **Drag the address onto the window.** In Safari, Chrome or Firefox, drag the little icon at the left of the address bar (or any link) onto Wire Copy. While it is over the window the app says *Drop to read aloud*.
- **Or drag it onto the icon.** The Wire Copy icon in the Dock takes the address too, so the window does not have to be in view: the icon of the running app, the `./run` droplet (which also starts the app when it is not running), and the packaged app's icon. On Linux the `Wire Copy.desktop` launcher takes it.
- **Or name it:** `./run https://example.com/story` starts the app, or hands the address to the app already running.
- **Or drop a saved address.** Dragging an address to the desktop or a Finder window makes a `.webloc` file. Drop it on the window, on the Dock icon of the packaged app, or on the `./run` droplet, or run `./run page.webloc`.
- The page opens in the reader and the voice starts with its headline. An address that points at a section (`…/page#install`) starts there. The keys are those of [Read aloud](#read-aloud-shiftf): `Space` or `Shift+F` stops, `j` / `k` skip, `<` / `>` change the rate.
- The live page stays hidden: you follow along in your own browser. When the page stops at a sign-in, a robot check or a cookie wall, the reader says so and the `|` key pulses; deal with it in the live page and the reading starts by itself as soon as the page gets through.

**What is read.** Wire Copy loads the page fresh in its own browser, scrolls through it once so text that only appears as you scroll is there, and finds the body the way your eye does: by where the text sits on the page. The column holding most of the running text is the body. Read: the paragraphs, section headings (as they are reached), lists, quotes and table rows (each row's cells with a pause between them). Left out: navigation, menus, page headers and footers, sidebars, breadcrumbs, adverts, sharing buttons, related stories, cookie and newsletter boxes, dialogs, code blocks, captions, and comments, unless the page is a discussion, when the comments are the body. The same finder stands in when the article finder finds nothing on a page you open in the reader.

**Limits**

- Wire Copy reads its own copy of the page. Being signed in to the site in your browser does not sign Wire Copy in: sign in once in the live page (`|`), as for any site.
- Wire Copy does not take the keyboard when something is dropped on its window, so you stay where you were. To use the keys, click its window first.
- What the icon and the window take is an *address*. Whether dragging a browser *tab* carries one is the browser's choice: Chrome and Firefox do not hand a dragged tab to anything outside themselves (the tab tears off into a window of its own), so with them drag the little icon at the left of the address bar. A browser that does put the tab's address on the drag is taken like any other address.
- For the Dock to offer an address to an icon, the app has to tell macOS that it opens web addresses (`http`, `https`), as a browser does. `./run` adds that to the two bundles it works with — Electron's own, whose icon wears the Wire Copy picture while the app runs, and the droplet — and the packaged app declares it. A side effect: macOS lists them among the apps that could be the default web browser. Nothing makes any of them the default.
- None of the Dock's side has been tried on a Mac (there is none where this is built): what is run here is everything after the address is handed over, the Linux launcher, and the step that adds the declaration, on copies of the Mac's files.

Checked by `shell/gates/probe-layout-body.mjs`, which runs the finder in Chromium on fixture pages shaped like a news article, a documentation page, a wiki article, a forum thread, a product page and an article behind a cookie wall, and compares what it finds with `shell/gates/fixtures/layout-body/expect.json`; and by `shell/gates/probe-read-page.mjs` (`--drop`, `--fragment`, `--webloc`, `--gate`), which drags a link from another app onto the real app with real pointer events and compares, passage by passage, what a stand-in speech program was asked to say with that body.

## Audio / Podcast Mode

Generate narrated M4B files from your saved articles. Narration and podcast publishing are done by [audio-engine](https://github.com/joe-rayment/audio-engine), a separate local service; Wire Copy only sends it the text. Set it up there, once:

1. **Start audio-engine** — in its checkout run `./run` (serves http://127.0.0.1:8080, no API key needed). Wire Copy also looks for a checkout itself (`~/audio-engine`, `AUDIO_ENGINE_HOME`, or a search of your home folder) and starts it when needed.
2. **Pick the narration engine and voice** in audio-engine's **Settings** (Chatterbox, local and free, is the default; OpenAI is the cloud option). Wire Copy has no narration engine, voice or sample settings.
3. **Publish as a podcast:** in audio-engine's **Settings**, under **Podcast feeds**, set the storage bucket and its key (see audio-engine's "Private podcast feeds"), create a feed in its **Feeds** tab, pick it as the **Default feed**, and use **Test publishing** to check the bucket. Subscribe in your podcast app with the feed's link. Wire Copy keeps none of this: in its Settings the **Podcast feed** row shows where episodes go, and Enter on it opens that page of audio-engine.

Every podcast is sent to audio-engine's default feed. When audio-engine would publish it, Wire Copy shows **Published** with the subscribe link. When it would not, the episode is saved on this computer only and Wire Copy says so as a warning, with the cause, everywhere the episode or its routine is shown:

| Where | What it says | What Enter (or the key shown) does |
|-------|--------------|-------------------------------------|
| Settings, **Podcast feed** | `NOT PUBLISHED: audio-engine has no storage bucket set` | opens audio-engine's podcast feed settings |
| A routine's page, **PODCAST** | `NOT published: …` (or `published to <feed>`) | opens the same page; `n` renames the podcast |
| A routine's card on Routines, and the launcher badge | `⚠ not published: … · Enter to fix` | opens the run |
| The run's page | **Saved, not published**, with the cause | **SET UP PUBLISHING** opens the same page |
| Anything sent with `p` | the page you are on: `⚠ audio saved, not published · Shift+P`; the audio page: **Saved, not published**, with the cause | **SET UP PUBLISHING** opens the same page |

The cause is audio-engine's own answer: no storage bucket set, a bucket it can't use (with its reason), no feed yet, or no default feed chosen. A run also says it at its start, in the log and on its publish tile, so it is known before the narration and not hours after. Checked by `shell/gates/probe-publish.mjs` against the real audio-engine and a local stand-in for the bucket.

### Sending to audio

`p` sends what you are looking at and leaves you where you are:

| Where | What `p` sends |
|-------|----------------|
| A page of stories | the stories marked with `Space`, or the lit story when none is marked |
| An article you are reading | that article |
| A reading list (or any list) that is open | the whole list |

One line says it was sent (`♫ Sent to audio: … · keep reading, Shift+P shows it`). From then on every view carries one line about audio — top right of the page, or in the status bar of the reader and the lists:

| The line | Meaning |
|----------|---------|
| `♫ narrating 40% · Shift+P` | it is being narrated behind the page (also `collecting`, `putting together`, `publishing`) |
| `… · 2 in line` | further sends wait their turn; a second `p` never has to wait for the first |
| `♫ audio ready · Shift+P` | an episode is ready; it stays until you look |
| `⚠ audio saved, not published · Shift+P` | saved on this computer; audio-engine has no feed to publish to |
| `✗ audio failed · Shift+P` | no episode was made |

`Shift+P` (or `:audio`) opens the **audio page**, drawn like a routine's run page. Nothing on it needs waiting for: `Esc` goes back and the narration keeps going.

| On the audio page | Action |
|-----|--------|
| `Enter` | what the lit tile says: **PLAY EPISODE**, **COPY FEED URL**, **SHOW FILE**, **SET UP PUBLISHING**, the fix for a failure, or another send |
| `r` | send the same stories again |
| `x` | stop the send that is under way, or take one out of the line (asks first) |
| `l` | the log |
| `Esc` | back to where you were |

Checked by `shell/gates/probe-send-to-audio.mjs`, which marks stories on a page, presses `p`, keeps browsing, and reads what the page says until the episode is ready.

### Setup

The fastest path is the in-app Setup screen — press `c` on the launcher and walk through the rows. Keys are stored encrypted (ASP.NET DataProtection) in `~/.local/share/WireCopy/settings.json` (`$LOCALAPPDATA/WireCopy` on Windows).

If you prefer `dotnet user-secrets` (e.g. during development), that path still works and is read on startup:

```bash
cd src/WireCopy.API
../../dotnet user-secrets init
../../dotnet user-secrets set "OpenAiTts:ApiKey" "sk-..."
```

In Setup, Wire Copy keeps exactly three audio-engine settings: its URL (`AudioEngineUrl`), the optional API key (`AudioEngineApiKey`, asked only if audio-engine answers 401), and the program or folder used to launch it (`AudioEngineProgram`).

### Cost management

Narration cost is handled by audio-engine. Wire Copy enforces a monthly token cap for the analyzer (`OpenAiHierarchy:MonthlyTokenBudget`). Before an unusually expensive send to audio (a price over the threshold, or many stories that have never been narrated), `p` asks in one line on the page you are on, using audio-engine's estimate: `y` sends it, any other key doesn't. Setup → **Always confirm cost** makes it ask every time. AI layouts are cached on disk to avoid regeneration.

## Keybindings

Press `?` on any screen for the full, current list.

### Launcher

| Key | Action |
|-----|--------|
| `Enter` | Open selected bookmark |
| `o` | Open URL bar |
| `a` / `d` | Add / delete bookmark |
| `Shift+J` / `Shift+K` | Reorder bookmarks |
| `c` | Setup / settings |
| `g p` | Collect the pages saved on your iPhone |
| `1`-`9` | Jump to bookmark by number |
| `Ctrl+P` | Cycle theme |

### Link Tree

| Key | Action |
|-----|--------|
| `j` / `k` or arrows | Navigate links |
| `h` / `l` | Collapse / expand sections |
| `Enter` | Follow selected link |
| `Space` | Toggle expand/collapse · toggle selection |
| `s` / `A` | Save to reading list / save all links |
| `v` / `t` | Reader / tree view |
| `g l` | Set up site layout (AI) — also `:layout` |
| `|` | Dock / undock the live browser sidecar (follows selection) |
| `y` | Open the sidecar's current page in the app |
| `Shift+R` | Force refresh (bypass cache) |
| `Shift+I` | Interactive refresh (log in by hand in the visible browser) |
| `\` | Prefetch progress panel |
| `/` `n` `N` | Search · next / previous match |
| `b` / `Shift+B` | Go back / forward (also `Backspace` = back) |

### Reader View

| Key | Action |
|-----|--------|
| `j` / `k`, `Ctrl+D` / `Ctrl+U` | Scroll · page down / up |
| `[` / `]` / `0` | Narrow / widen / reset content width |
| `e` | Regenerate article layout (re-run the AI extractor) |
| `Shift+E` | Tune article layout visually (headline / body / ignore, confirmed on the live page) |
| `f`, `<` / `>` | Speed reading on/off · slower / faster |
| `Shift+F` | Read aloud on/off (`Space` stops it too) · `j` / `k` next / previous paragraph · `<` / `>` slower / faster |
| `s` / `o` | Save to reading list / open in system browser |
| `|` | Dock / undock the live browser sidecar |
| `v` | Back to link view |

### Reading List

| Key | Action |
|-----|--------|
| `Enter` / `d` | Open / remove item |
| `Shift+J` / `Shift+K` | Reorder items |
| `Shift+X` | Clear list (with confirmation) |
| `p` | Send the list to audio (keep reading) |
| `g p` | Collect the pages saved on your iPhone |
| `Shift+P` | The audio page: narrating, in line, ready |

### Everywhere

| Key | Action |
|-----|--------|
| `gg` / `G` | Jump to top / bottom |
| `:` | Command line (`:layout`, `:schedule`, `:config`, `:cred`, `:podcast`, `:collections`, `:logs`, …) |
| `Ctrl+P` | Cycle theme |
| `?` | Help |
| `q` / `Ctrl+C` | Quit |

## Themes

WireCopy ships with four color themes, all built on ANSI 256 colors:

| Theme | Description |
|-------|-------------|
| **Phosphor** (default) | Green-on-black CRT aesthetic |
| **Amber** | Warm amber/gold monochrome |
| **Dracula** | Cool gray with cyan and pink accents |
| **Light** | Dark text on light background |

## Configuration

Configuration is loaded from `appsettings.json` and can be overridden with environment variables, `dotnet user-secrets`, or a local `secrets.json` (gitignored — see [`secrets.json.example`](secrets.json.example)).

**Runtime overrides.** The in-app Setup screen (`c` on the launcher) and the `:set <key> <value>` command write to `~/.local/share/WireCopy/settings.json`, which takes precedence over `appsettings.json` for the keys it covers (API keys, audio-engine URL, etc.).

| Setting | Description | Default |
|---------|-------------|---------|
| `OpenAiTts:ApiKey` | OpenAI API key — used for AI page layout and article extraction (podcast narration is configured in audio-engine) | (required for AI setup) |
| `OpenAiHierarchy:JudgeModel` | Model for the AI-layout **judge** (returns link indices only; selectors are derived in code) | `gpt-5-nano` |
| `OpenAiHierarchy:VerifyModel` | Model for the optional vision lead-tiebreak | `gpt-5-nano` |
| `OpenAiHierarchy:ArticleModel` | Model for article extraction (HTML→JSON, strict schema + self-test; stays on the API) | `gpt-5-nano` |
| `OpenAiHierarchy:LayoutEndpoint` | Optional OpenAI-compatible base URL for the judge/verify calls — set to a local Ollama (`http://localhost:11434/v1`) running a small VLM to run the **judge offline**. Opt-in, capable machines only; only the small judge runs locally (selectors are code, article stays on the API). Switch it from Setup (`c` → **Layout model**) | (empty = OpenAI API) |
| `OpenAiHierarchy:LayoutApiKey` | Token sent when `LayoutEndpoint` is set (Ollama ignores it; the client needs a non-empty value) | `ollama` |
| `OpenAiHierarchy:ReasoningEffort` | Reasoning tier for the judge / cheap revisit-classification calls (`minimal` / `low` / `medium`) | `minimal` |
| `OpenAiHierarchy:SetupReasoningEffort` | Reasoning tier for the one-time `g l` site setup (higher = more consistent layouts; revisits never call the model) | `medium` |
| `OpenAiHierarchy:MonthlyTokenBudget` | Per-month cap on analyzer tokens (0 = disabled) | `200000` |
| `Browser:Visibility` | Legacy — **ignored**. The browser is always headful (headless is bot-blocked on the sites this targets); display-less hosts run under a virtual display via the `run` script. Kept only so old settings files still bind | (ignored) |
| `Browser:Sidecar` | Auto-dock the live browser beside the terminal on every page (off = the browser stays parked out of the way; <code>&#124;</code> docks on demand) | `false` |
| `Browser:ParkMode` | Where the un-docked browser sits — it always keeps rendering, never steals focus, and honors a manual minimize. `Corner` tucks it into a small bottom-right tile; `Offscreen` moves it off-screen and minimizes it; `Auto` picks `Corner` on macOS (which pulls off-screen windows back into view, so hiding them leaves an ugly sliver) and `Offscreen` elsewhere | `Auto` |
| `Browser:CornerParkWidth` / `Browser:CornerParkHeight` / `Browser:CornerParkMargin` | Size and edge gap (px) of the `Corner` park tile | `800` / `600` / `8` |
| `Browser:DockSide` | Which edge the sidecar docks to | `Right` |
| `Browser:TileTerminalWithSidecar` | macOS side-by-side: docking also resizes the terminal to the other half; dismiss restores it. Needs Accessibility permission | `false` |
| `Podcast:Title` | Podcast feed title | `WireCopy Podcast` |
| `AudioEngineUrl` | audio-engine address | `http://127.0.0.1:8080` |
| `AudioEngineApiKey` | audio-engine API key (only if it answers 401) | (unset) |
| `AudioEngineProgram` | Program or folder used to launch audio-engine | (auto-detected) |

### When this computer can't look up website names

Wire Copy checks, as it starts and before each page it loads, that website names are being looked up (DNS). If this computer's own lookup stops answering while connections by address still work — a VPN's name server going quiet does this — Wire Copy looks names up itself over HTTPS at Cloudflare (`1.1.1.1`) and Google (`8.8.8.8`) until the computer's own lookup answers again, then goes back to it. The start screen says so for as long as it lasts: *This computer's name lookups aren't answering. Using a public one.* Nothing is sent to those services while the computer's own lookup works.

- With no working lookup at all, a page shows its failure box and loads by itself once websites can be reached again.
- A routine that comes due while websites cannot be reached waits for up to an hour instead of failing, and says so on its run page (`WIRECOPY_ROUTINE_NETWORK_WAIT_SECONDS` changes the hour; `0` never waits).
- `WIRECOPY_OTHER_LOOKUP=off` never uses a public lookup. Any other value is the list of DNS-over-HTTPS addresses to use instead, e.g. `https://9.9.9.9/dns-query`.

This covers pages loaded in the desktop app's own browser, routines included. Mail, and `./run run-recipe` outside the app, still use only the computer's lookup.

## Authentication for paywalled sites

For sites requiring login, WireCopy supports paste-once session cookies that are encrypted at rest with ASP.NET DataProtection (`:cred add <domain>`), plus `Shift+I` to log in by hand in the visible browser — the session persists in the shared browser profile. See [docs/cookie-encryption.md](docs/cookie-encryption.md) for the flow.

## Project Structure

```
src/
├── WireCopy.Domain/          # Entities (Bookmarks, Browser, Collections, Credentials, Scheduling)
├── WireCopy.Application/     # Service interfaces and DTOs
├── WireCopy.Persistence/     # EF Core DbContext, repositories, UnitOfWork
├── WireCopy.Infrastructure/  # External integrations
│   ├── Browser/                # Patchright automation, link extraction, reader view
│   │   ├── UI/                 # Terminal renderer, input handler
│   │   └── Cache/              # Page cache + background prefetch
│   ├── Podcast/                # audio-engine client, FFmpeg, M4B chapter markers
│   ├── Scheduling/             # Recurring podcast recipes, durable section resolution
│   └── Configuration/          # Options classes and validators
└── WireCopy.API/             # Console application entry point

tests/
└── WireCopy.Tests/           # Unit and integration tests, organized by feature area

shell/                          # Electron single-window desktop shell (see shell/README.md)
├── launcher/ · linktree/       # Display-only HTML panes projecting pushed TUI state
└── gates/                      # Headful end-to-end gates (Xvfb + xdotool, never headless)
scripts/                        # Test runner + legacy tmux-driven live gates (see Development)
docs/                           # Setup, testing, architecture, cookie encryption, design
```

## Development

```bash
# Build (workspace-vendored .NET 10 SDK, bootstrapped on first call)
./dotnet build

# Full test suite (~90s)
./scripts/test.sh

# Subsets
./scripts/test.sh --filter "SetupWizard"
./scripts/test.sh --browser
./scripts/test.sh --podcast

# Format
./dotnet format
```

Live end-to-end gates drive the real desktop shell headfully (Xvfb + xdotool, never headless) and live in `shell/gates/*.mjs`; run one with `cd shell && node gates/<gate>.mjs` (each gate's header says what it asserts; see [shell/README.md](shell/README.md)).

The older tmux-driven gates in `scripts/` (e.g. `test_6yb7_techmeme_live.py`, `test_vkhr_detach_restore.py`) are **legacy**: they run the TUI directly in a tmux pane, outside the shell, which the app now refuses to start in, so they no longer work as-is. They are kept for reference.

See [CONTRIBUTING.md](CONTRIBUTING.md) for development conventions.

## Docker

```bash
docker build -t wirecopy:latest .
docker run --rm \
  -e OpenAiTts__ApiKey="sk-..." \
  -v $(pwd)/output:/app/output \
  wirecopy:latest
```

## Issue Tracking

Please use [GitHub Issues](../../issues) to report bugs or request features.

## Technology Stack

- **.NET 10.0** with C# 14
- **[Patchright](https://github.com/Kaliiiiiiiiii-Vinyzu/patchright-dotnet)** — patched Playwright for .NET (CDP-leak patched, ARM64-native)
- **HtmlAgilityPack** for HTML parsing and content extraction
- **OpenAI .NET SDK** — AI site setup, and article extraction (`gpt-5-mini`)
- **FFMpegCore** for audio processing (requires `ffmpeg` on PATH)
- **z440.atl.core** (ATL.NET) for M4B chapter markers
- **Entity Framework Core 10** + **SQLite** for local persistence
- **ASP.NET DataProtection** for cookie / credential encryption at rest
- **Custom ANSI terminal renderer** (`Browser/UI/`) for the reader UI, hosted in an **Electron** desktop shell (`shell/`, xterm.js)
- **Serilog** for structured logging

## License

[MIT](LICENSE) — see the LICENSE file.
