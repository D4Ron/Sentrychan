# Sentrychan — work plan

Sentrychan is a .NET 9 + Avalonia 11 (ReactiveUI, EF Core SQLite) desktop app that tracks anime, manga
and novels, downloads new episodes/chapters and files them into a library. This file is the brief. Read
all of it before changing anything, and keep the **Progress log** at the bottom current — a later
session (or a human) continues from it.

**There is one app.** Phase 0 below made a separate "Preview"; since 2026-12-24 it's merged back (see the
log). Where the phases or older log entries say *preview*, *stable* or `Flavor`, read them as history.

**Picking up where the last session stopped?** `HANDOFF.md` in the root says what was just done, why, and what to do
next, in order.

## Ground rules

- **Branch:** work on a branch of its own (`claude/…`). **Never push to `main`**; the developer merges.
- **Build stays green:** `dotnet build Sentrychan.sln` — all projects target `net9.0` and build on
  Linux. Windows-only APIs (DPAPI, user32) compile with CA1416 warnings; that's expected. Don't
  disable features to silence warnings.
- **Tests:** `Sentrychan.Tests` (xUnit). Everything that can be tested headlessly must be: parsers, planners,
  renamers, API clients (against recorded responses), migrations, and every screen loading
  (`UiSmoke`; `SENTRYCHAN_SCREENSHOTS=<folder>` saves pictures). The app itself runs on Linux under Xvfb with
  `SENTRYCHAN_DATA_DIR`; say in the log what needs a check on Windows or a Mac.
- **Small, reviewable commits**, each building. Message style: a plain summary line, then *why*.
- **Every user-visible change gets a line in `Sentrychan.UI/Assets/changelog.json`** (newest entry on top; id =
  the date, `2026-10-11b` for a second one that day). The app shows
  the new notes once, on the first start after an update (`Core/Updates/Changelog`, AppConfig `ChangelogSeen`), and
  all of them from Settings → About → What's new. Plain language for users, no site names. A test checks the file
  parses and stays in order.
- **Comments explain why, not what.** Match the density of the surrounding code.
- **Never move/rewrite .cs files through anything that re-encodes them**; files are UTF-8.

### Hard constraints (non-negotiable)

1. **This repository contains no content sources, and must not start to.** Sources are plugins loaded at
   runtime from a separately distributed pack (`IMangaSourceService`, `IReleaseProvider` in
   `Sentrychan.Core/Interfaces`). Do **not** add scrapers, site-specific code, site names, or default
   URLs of any content site or extension repository — not in code, comments, tests, fixtures or docs.
   Test fixtures use invented hosts (`example.test`).
2. **Plugin contracts must stay backward compatible.** Packs are built outside this repo against these
   interfaces. New interface members get **default implementations** so an older pack still loads.
3. The public build (`-p:IncludeSources=false`) must still connect to nothing on its own.
4. Don't commit secrets, and don't touch release packaging/publishing (`pack.ps1`, Velopack upload,
   GitHub Releases) or the website in `docs/` — that's done on Windows, outside this plan. The one
   exception is the website section of Phase 6.

### Codebase orientation

| Project | Role |
|---|---|
| `Sentrychan.Core` | Services, EF Core (`Data/AppDbContext`, migrations), models, interfaces, `Vault/` |
| `Sentrychan.UI` | Avalonia views (`Views/`) + view-models (`ViewModels/`), controls, styles (`Assets/Styles/GlobalStyles.axaml`) |
| `Sentrychan.App` | Composition root: `Program.cs` (DI, plugin loading, `db.Database.Migrate()`), Velopack update service |

Things that will bite you:
- `command.Execute().Subscribe()` crashes on unobserved errors — `RxApp.DefaultExceptionHandler` guards it; keep it.
- Resources declared in `Styles` aren't found through `Application.Current.Resources`; use `Application.Current.TryGetResource(key, theme, out v)`.
- `<Run Text="{Binding}">` inline bindings don't work in Avalonia here; use a control.
- A closed `ComboBox` changes value on mouse wheel; `<ComboBoxItem>` children bound via `SelectedItem` store the control, not the text — use `<x:String>` items.
- Shared styles: pill tabs `TabControl.pills`, status chips `Border.chip` (`.good`/`.bad`), buttons `.accent`/`.ghost`.
- The library files downloads as `Library/<Title>/Season N/<file>` (`FileMovementPipeline`, `VideoFileLocator`).
- `MangaDownloadService` owns the manga download queue (2 slots) and raises `StatusChanged`; UI rows only mirror it.
- Downloads go through one gate (`DownloadQueueManager`): it alone starts, holds and orders them. Don't start a torrent past it.
- Downloaded and watched are separate: `EpisodeLedger` says what's here, coming or declined; `WatchProgress` what's been seen.
- A dialog is an `AppDialog` drawn inside the window by `DialogHost`, not a `Window`. Short messages go through `ShowToast`.
- The look: flat fills, 2px ink outlines, hard shadows (`Border.panel`, `.bubble`, `.bar`), `TextBlock.h1/h2/label/hint`,
  `controls:SentryState` for loading, empty and error states, `controls:PixelSprite` for the character
  (`tools/sprites` draws the sheets). No emoji or arrow glyphs in buttons: `PathIcon` or words.
- `MainWindowViewModel` is split by subject: `.Startup`, `.Library`, `.Pages`, `.Notices`.
- `MangaService.SyncChaptersAsync` updates chapter rows **in place** keyed on `SourceId` — chapter ids must stay stable.

---

## Phase 0 — Foundation: a preview flavour that can't hurt a stable install

Preview installs **side by side** with stable as a separate app with separate data.

1. **`AppPaths`** (Core): one place for the data directory. Today `%AppData%/Sentrychan` is built by hand in
   ~17 files (`grep -rn '"Sentrychan"' --include=*.cs`). Replace them all. Honour an env override
   `SENTRYCHAN_DATA_DIR` (tests and manual testing need it — .NET ignores `%APPDATA%` redirection).
2. **Build flavour:** MSBuild property `Flavor` (`Stable` default, `Preview`) → a generated
   `BuildInfo.IsPreview`. Preview: data dir `%AppData%/Sentrychan Preview`, window/app name
   "Sentrychan Preview", a small "Preview" badge beside the logo (sidebar + top bar).
3. **Updates:** `VelopackUpdateService` — stable unchanged (`GithubSource(..., prerelease: false)`);
   preview uses `prerelease: true` and `UpdateOptions.ExplicitChannel = "preview"`. Packaging itself is
   done on Windows; just make the flavour select the right source/channel.
4. **Never both at once:** a named, cross-flavour mutex. If stable is running when preview starts (or
   vice versa), the second app starts with **RSS monitoring and downloads paused** and a clear banner
   ("Sentrychan is already running — monitoring is paused here so nothing downloads twice").
5. **Vault separation:** the vault root defaults to `<LibraryPath>/.cache`. The preview must default to
   its own root (e.g. `.cache-preview`) so two apps never write one encrypted index.
6. **First run of preview:** offer "Copy my library from Sentrychan" — copies the stable database and
   settings into the preview data dir (one way; stable is never written). Don't copy the vault key, and
   reset `VaultRoot` so preview gets its own vault. Explain that in the dialog.
7. **`Sentrychan.Tests`** (xUnit) added to the solution, with a first test for `AppPaths`.

Done when: both flavours build; tests pass; the log lists what needs checking on Windows.

## Phase 1 — Tidy library (Jellyfin-friendly naming)

A naming **template** used when new downloads are filed, plus a **Tidy library** tool for what's there.

- **Presets:** `Jellyfin/Plex` (**default**): `<Title> (<Year>)/Season 01/<Title> S01E01.mkv` ·
  `Minimal`: `<Title>/Season 1/01.mkv` · `Custom` with tokens `{Title} {Year} {Season:00} {Episode:00}
  {Group} {Quality} {Version}`. Specials/OVAs → `Season 00`; movies → `<Title> (<Year>)/<Title> (<Year>).ext`.
- **Folder names** lose release-group tags, resolution, ranges, `v2` etc.; the title comes from the
  series' own metadata (the `Series` row), falling back to a cleaned folder name. Use the existing
  AnitomySharp dependency for parsing file names.
- **Season numbering:** handle shows that continue episode numbers across seasons (ep 13 = S02E01) using
  the season information the app already has; when unsure, leave the file alone and report it.
- **Plan → preview → apply → undo:** the tool builds a plan (old path → new path) shown as a before/after
  list with per-item untick; nothing moves until confirmed. Each run writes a **journal** so
  "Undo last tidy" restores exactly. Collisions are reported, never overwritten.
- **Sidecars move with their video** (`.ass .srt .ssa .vtt .nfo`, `-thumb.jpg`), keeping language suffixes.
- **Skip** files that are open, still downloading, or owned by an unfinished torrent job.
- **Keep the app's records right:** update every stored path (search the models/DB for file and folder
  paths — episodes, download jobs, series folders). Store the **original file name** so episode repair
  (which finds a file's torrent by its original name) still works after a rename.
- **Exceptions:** per series "Don't tidy" and "Keep full file names".
- **UI:** Settings → Library: naming preset/template with a live example; a "Tidy library…" dialog
  (plan list, counts, Apply, Undo last tidy).
- **Tests:** planner on synthetic trees (temp dirs), sidecars, collisions, undo round-trip, record updates.

## Phase 2 — Manga source contract v2 (filters, popular, latest)

Extend `IMangaSourceService` — **all new members with defaults**:
- `SourceInfo`: stable id, language, `IsNsfw`, `SupportsLatest`.
- `GetPopularAsync(page)`, `GetLatestAsync(page)`, `SearchAsync(query, page, FilterList)` → a page
  result with `HasNextPage`. Defaults fall back to the existing search.
- **Filters modelled on Mihon's `FilterList`** so a bridged Mihon source maps 1:1: `Header`, `Separator`,
  `Select`, `Text`, `CheckBox`, `TriState` (include/exclude/ignore), `Sort` (index + ascending),
  `Group`. `GetFilterList()` returns the source's filters; the UI renders them generically.
- `LocalMangaSourceService` implements what applies. Document the contract in XML docs — pack authors
  work from them.

## Phase 3 — Mihon-style manga UI (opt-in)

Setting `MangaUiStyle` = `Classic` (default) | `Mihon`, in Settings → Appearance. **Share view-models**
with the classic UI where possible; only views differ. Plan to make it the default later and delete Classic.

- **Library:** categories (create/rename/reorder/assign), display modes (comfortable grid, compact grid,
  list, cover-only), filters (downloaded, unread, started, completed), sorts (title, last read, latest
  chapter, unread count, date added), unread + downloaded badges.
- **Updates:** new chapters across the library, newest first, grouped by day.
- **History:** recently read with resume; remove entries.
- **Browse:** a **Sources** list (language, pinned, last used) — a list you pick from, not a dropdown and not
  a page-filling grid — then per source **Popular / Latest / Filter** (a filter sheet from Phase 2) and
  **global search** across sources.
- **Title page:** chapter multi-select (select all/range), "Download next 1/5/10/unread/all", chapter
  filters (unread, downloaded, bookmarked) and sort (source order, number, upload date), bookmarks,
  "Mark previous as read", **migrate** to another source.
- **Download queue page** for manga: reorder, pause/resume all, cancel — built on `MangaDownloadService`
  (add pause and reordering there).
- New tables (categories, manga↔category, chapter bookmarks, reading history) via **EF migrations**.

## Phase 4 — Mihon extension bridge (opt-in)

Mihon extensions are Android APKs of compiled JVM code; they can't run in .NET. **Suwayomi-Server**
(MPL-2.0) runs them on desktop and exposes an API — Sentrychan manages it as a local helper process.
**Read Suwayomi's own documentation/source for its API and settings; don't assume endpoint shapes.**

- **Opt-in** in Settings → Sources: "Mihon extensions". Enabling downloads a **pinned** Suwayomi release
  that bundles its Java runtime (verify a pinned SHA-256) into `AppPaths/mihon-bridge`.
- **Process:** start on demand, bound to `127.0.0.1` on a free port, health-checked, stopped with the
  app. Put process management behind an interface; the Windows specifics (a job object so it dies with
  the app) will be verified on Windows — note it in the log.
- **Repos:** the user adds repo URLs themselves. **Ship none, suggest none, pre-fill none.**
- **Extensions:** list (language, NSFW, installed/update available), install, update, uninstall.
- **Each installed source is a Sentrychan source:** one generic `BridgedMangaSource : IMangaSourceService`
  per source — popular/latest/search/filters (Phase 2 maps directly), details, chapters, pages. Page
  images through the server's image endpoint.
- **Source preferences:** render a source's settings generically.
- **Failure modes surfaced plainly:** server not running, extension needs a web check the server can't
  pass, login required.
- **Tests:** client against recorded responses; if the container allows, an integration test against a
  real Suwayomi run on Linux.

## Phase 5 — Mihon backup import

Import a Mihon backup (`.tachibk`: gzip-compressed protobuf; schema in Mihon's source): library
entries, categories, read chapters, history. Match source ids to bridged sources (Phase 4); list what
couldn't be matched. Works without the bridge for categories/reading state of titles already present.

## Phase 6 — macOS and Linux

The UI (Avalonia) and runtime (.NET 9) are cross-platform already; the work is the Windows-only edges.
Find them with `grep -rn "ProtectedData\|DllImport\|user32\|FileAttributes.Hidden\|\.exe\"\|Registry" --include=*.cs`.

- **Paths:** `AppPaths` (Phase 0) resolves per OS — `%AppData%` on Windows,
  `~/Library/Application Support` on macOS, `$XDG_DATA_HOME` (or `~/.local/share`) on Linux.
- **Secrets:** an `ISecretStore` for everything DPAPI protects today (vault key, sign-in session):
  DPAPI on Windows, Keychain on macOS, the Secret Service (libsecret) on Linux, with a clear error — not
  a silent plaintext fallback — when none is available. Existing Windows data must keep opening.
- **Video:** LibVLC per OS (`VideoLAN.LibVLC.Mac` on macOS; the system libvlc on Linux — detect it and
  explain how to install it if missing).
- **Notifications and tray:** keep the Windows toasts; add macOS and Linux implementations (or Avalonia's
  own where it suffices) behind the existing notification interface.
- **Everything else Windows-specific** (hidden/system attributes, bundled `.exe` helpers such as the
  tunnel client, `Process.Start` of URLs/folders) gets a per-OS path or a graceful "not available on
  this OS" — never a crash. The Mihon bridge (Phase 4) downloads the matching Suwayomi build per OS.
- **Builds:** a GitHub Actions workflow (on `preview`) that builds and packs unsigned macOS (arm64 and
  x64) and Linux (x64 AppImage) artifacts with Velopack and uploads them as **workflow artifacts only** —
  it must not create or edit GitHub Releases. Apple Silicon binaries need at least ad-hoc signing to run.
- **macOS signing is not funded.** Without Apple's paid Developer ID the app is unsigned and
  unnotarised: macOS will block the first launch until the user allows it in System Settings →
  Privacy & Security → "Open Anyway". Don't try to work around Gatekeeper; document it.
- **Website — the one exception to "no website changes", and only once this phase works:** on `preview`
  (it goes live when merged at release time), in `docs/index.html`:
  - Download buttons per OS (detect the visitor's OS; always show links to the other two). Stable-only
    until a stable release carries Mac/Linux assets — the preview card lists what the preview has.
  - Wording that says "on Windows" (tagline, meta description, Installing) covers all three.
  - In **Installing**, a **macOS notice**: the Mac version works but is unsigned, so macOS warns on first
    launch (with the Open Anyway steps); signing and notarising it needs an Apple developer membership,
    which needs **further funding** — link it with the page's existing funding link (class `js-fund`).
    State plainly that funding is what stands between the Mac build and a warning-free install.
  - A **Linux notice**: AppImage, how to make it executable, the libvlc dependency for video.
- **Tests:** `AppPaths` per OS, the secret-store selection, and that the build runs on Linux in CI.

## Not for the cloud session (done on Windows)

Preview packaging and release, website changes other than the Phase 6 section above, process-lifetime
checks on Windows, filter support inside the external source pack, and a visual pass over every new view.

---

## Progress log

_Newest first. Date, phase, what's done, what's next, and anything that needs checking on Windows._

- 2026-12-27 — **The vault's pictures, two ways, and a manga reader that keeps up.**
  - **Reader:** the black pages were time-outs, "too many requests" and expired addresses, shown as nothing. `AsyncImage` waits 120 ms when
    pages fly by, drops loads nobody waits for, shares one fetch between display and `Prefetch`, tries again (`Retries`) and says `HasFailed`.
    `RetryPageCommand` asks the source for the page list again. The place is saved behind (`KeepPlaceSoon`), the latest only.
  - **Vault pictures:** Shelves (a row per title, opened on request) and Wall (every picture, `VaultViewModel.Pictures.cs`), with one set of filters;
    the viewer over the page is `VaultViewModel.Viewer.cs`. `RowsPanel` builds only the rows near the screen and needs each row's `Height` up front.
  - Small copies: `VaultService.Shrink` (set in `Program.cs`), made at first sight, encrypted in `thumbs`, never written readable.
  - Measured on 420 made-up albums, 12,600 pictures: first layout 9.9 s to 2.8 s (1.5 s of both is the test starting up), controls 9,178 to 714, memory 812 to 148 MB.
  - `PartyPlanner` dates a new plan with its own clock: a test with a fixed date failed from the 27th on.
  - In tests, a command that awaits in the background needs `RxApp.MainThreadScheduler = AvaloniaScheduler.Instance`, or it finishes off the UI thread.
  - **Needs checking in the app:** a real vault of thousands of pictures (first scroll makes the small copies), a source that limits requests.

- 2026-12-26 — **v1.2.0 is public** (Windows), and Mac test build 20 of it went to the tester. Started off screen on a library from
  the 1.0 days and on an empty folder first; the delta from 1.1.0 gives the same files as the full package. Next: 1.2.1 or 1.3.0.
  Two tests had kept CI from packing since the planned parties: look at "Desktop builds" after each push to `main`.

- 2026-12-26 — **Your own character, episode pictures, offline novels.**
  - `Services/OwnCharacter` (look `Own`): takes GIF/WebP, strips, a 9 x 8 sheet, numbered frames, folders, zips; names decide the pose
    (`PoseOf`), "south/front/down" wins among eight sides, a plain background is cleared from the edges in. Kept as one strip per pose in
    `<data>/character`; idling stands in for missing ones; guests keep the built-in sheets. "Take out" moves the folder aside.
  - `Services/EpisodeStills` + `SeriesDetailViewModel.Stills.cs`: made one at a time while the page is open (`OnScreen`, set by the main
    window), cached in `cache/stills` under size and time, so tidying doesn't make them anew. Never for censored series. Up to 60 episodes by default.
  - Novels: `MangaDownloadService.DownloadTextAsync`, `Novels/<title>/<chapter>/chapter.txt`, same queue; 0.7 s between chapters. Not for adult titles.
  - Whoever's downloads went to `SystemDefault` gets the built-in downloader back, once per library (`ReturnedToBuiltInDownloader`).
  - Colours a view-model needs: `Application.Current.TryGetResource`, not `.Styles.TryGetResource`. The palette lives in the app's resources.
  - **Needs checking in the app:** real exports of drawing services, stills over a big season, a whole book from a real source.

- 2026-12-26 — **Core review, planned parties, a host's copy without a VPN, four looks.**
  - **Downloads look after themselves:** `Library/CatchUp` searches for missed episodes (at most 26 behind, 4 a check, growing waits);
    `DeadDownloads` swaps a release nobody shares after 24 h; failed starts are retried; nothing starts under 2 GB free; the
    pipeline files one download at a time and never overwrites. `Library/AirInfo` says what has aired (`Series.NextEpisode/NextEpisodeAt`).
  - **Planned parties:** `Party/PartyPlanner` (hosted service) keeps `PartyPlans`, gets the episodes, tells `Ready/Missing/Soon/Starting`
    once each. `PartyInvite` is the pasted text ("SENTRYPLAN."). Friends see plans through `watch_rooms` rows marked `planned:<id>`; no
    schema change, and older versions pass them over. A planned room doesn't start for the host alone (`needsCompany`).
  - **The host's copy:** `PartyShare` offers it in sealed pieces, `PartyShareStream` reads it from whichever address answers first;
    `PartyDoor` asks the router (UPnP/NAT-PMP) and closes again; `PartyReach` names this computer's addresses. In online rooms it's
    off until asked for. **Hole punching isn't built**: where the router says no or the provider shares addresses, it takes a VPN.
  - **Looks:** `Services/AppLook`, `ThemeService.ApplyLook`; sheets `*-edge.png`, `*-grown.png` from `tools/sprites`; Serious draws
    `PixelSprite.Plain` and swaps fonts, dots and shadows in `Palette.Build(…, plain)`. Use `DynamicResource` for `DisplayFont`.
  - **Radio buttons: no `GroupName` on pages.** The names reach across windows; two pages on one view-model looped forever.
  - **Needs two computers:** the router's way in from outside, a plan shown to a friend, a whole planned evening.

- 2026-12-26 — **Releases that were taken down.** Two downloads failed with a 404: the "Prefer my groups" wait took the link it had
  stored 12 hours earlier, and the uploads were gone by then. The engine itself was fine.
  - `ReleaseLink.IsGoneAsync` asks before a stored link is used (404/410 only; no answer proves nothing). Gone: the monitor
    searches for that episode (`SearchForEpisodeAsync`), and with nothing else out the wait starts afresh with the next release.
  - `ReleaseGoneException` from a backend's `AddAsync` puts its own reason on the failed job. `EpisodeLedger` then holds back
    only that link, not the episode, for the 6 hours after a failure.
  - Backends are offered built-in first.
- 2026-12-25 — **Mac test build 16 of 1.1.0: video on Apple Silicon.** The VLC package before 3.1.3.2 was Intel only, and LibVLCSharp
  only looks in the Intel folder, so the player never worked there. `VideoSupport.UseBundledMacLibVlc` picks the folder.
  - The Mac build now installs its package, starts the app and plays a video, and fails unless pictures reach the screen. Virtual
    Macs have no OpenGL card, which VLC insists on (black window, "Failure to create CGL context!" in its log), so the build loads
    `packaging/test/software_gl.c`. That's never part of the app.
  - The player logs `[Player] After 8 s: … pictures shown`; `SENTRYCHAN_VLC_LOG=<file>` writes VLC's own log.
  - "Not acquired by Runner" on the arm64 job means GitHub had no machine free: run that job again.

- 2026-12-25 — **v1.1.0 is public** (Windows). Started off screen on a September database and on an empty folder first; the
  delta from 1.0.6 gives the same files as the full package. Next version: 1.1.1 or 1.2.0, with a new changelog entry.

- 2026-12-25 — **Watch party, second round.**
  - `PartySession`: the host role can move (`Crown`, `HandOverAsync`; leaving hands over unless `OutlivesHost` is off; never in a
    direct room), an episode ends (`FinishAsync`, `IsOver`), the next one starts by itself (`ChangeMediaAsync(…, startsIn)`: once
    all have it, two minutes over time at most), a guest's own copy can be shifted (`Correct(at, shift)`), deeds are announced.
    The messages gained fields, so both sides need this version (no release has had the page yet).
  - `PartyOverlay` is the `VideoView`'s Content, which LibVLCSharp puts in **a window of its own**: it follows only the VideoView's
    own `IsVisible` (hence `ShowVideo` asks whether the page is shown and the app isn't in the tray), doesn't inherit the
    DataContext, and keys pressed there never reach the main window. `PartyRemote` is the same bar under the picture and over it.
  - VLC can't seek once a file has ended: `PartyPlayer` opens it again and jumps. The end is judged by the room's clock.
  - Tests: `One_episode_leads_to_the_next` plays two short silent files with the real VLC (skipped where there is none).
  - **Needs checking in the app:** the layer over a real picture (full screen, second monitor, minimising, tray), subtitles of a
    real release. **Between two computers:** handing over, lining up two different releases.

- 2026-12-25 — **Downloads, Search, Novels, Seasonal, News, and the website.** 572 tests pass on Windows.
  - **Downloads:** `Core/Cleanup/DownloadRecords` decides which records are over and no longer needed (Quick clean); a deleted
    record that was the only sign of an episode leaves a note, so the feeds don't fetch it again.
  - **Search:** `ReleaseCovers`: library or title index first, then a lookup per show, ten at most.
  - **Seasonal:** `AnimeApiService.Season.cs` + `SeasonDetector`; the stored copy shows first. Air times are local
    (`AirTimes`). Background AniList work leaves 8 requests a minute free. One add dialog, one maker of library rows (`Library/NewSeries`).
  - **News:** `Core/News`: `NewsReader` (parsing), `NewsStories` (one entry per story, your shows), `NewsDesk` (fetching, keeping).
    Its sources are news sites and publishers, not content sources; the ground rule about site names is about the latter.
  - **Novels:** `MangaLibrary/NovelText` keeps the place in thousandths of the text, in `LastReadPage`; `NovelReaderView`,
    `MangaReaderViewModel.Novel.cs`. A novel's list only builds the chapters on screen. Novels can't be saved for offline yet.
  - **Website:** `docs/index.html` wears the app's palettes (copied from `Palette.cs`: change both), fonts and sprites
    (`docs/fonts`, `docs/img`). The scene under the headline is one canvas, drawn at a third of its size. macOS and
    Linux still appear only once a release carries them. The text says what the app does now, so **it describes more than v1.0.6 has**.
  - **Needs checking in the app:** the novel reader with a real source, the news page over a few days, Quick clean on real records.

- 2026-12-25 — **Chapter names, the vault, and a clean-up tool.**
  - `MangaLibrary/ChapterName` reads volume, chapter, range and title from a name; `ChapterOrder` sorts, finds gaps and
    steps to the next number; `ComicArchive` opens .cbz/.zip (pages unpacked to `cache/comics`, newest 12 kept).
    Local manga, the reader, the importer and the title pages all use them. `SyncChaptersAsync` removes nothing when a
    source answers with an empty or cut-short list, and follows chapters whose id changed.
  - Vault: saves go to disk in order, a key backup must open the vault to be accepted, deletes write the list first.
    `VaultService.Care.cs`: check, recover, leftovers, duplicates, copies out, renaming. **Deletes there are for good**, so a
    duplicate is only what matches byte for byte (a cut-off file shares its size and start with the whole one).
  - Video stills: `VideoFrameGrabber` has VLC draw into memory (its own snapshot writes a readable file), one at a time while
    the page is open; kept encrypted in `<vault>/thumbs`, a cache outside the index. About 1 s per episode.
  - Videos are cards grouped by the show their name gives (`VaultViewModel.Videos.cs`). "Finished" needs a position above zero:
    lengths are known from the stills now, and a clip under 30 s counted as finished unopened.
  - The player loops videos up to 3 minutes (`VideoPlayerViewModel.LoopsByDefault`), not an episode with another after it.
  - `Core/Cleanup/CleanupService`: scan, then clean by key; Settings → Library → Clean up. Adult titles are never listed.
  - Reset library keeps `VaultRoot` and `UiLockHash`: without them the vault opened empty, with the built-in code.
  - The vault stays out of the release notes, like the mode it belongs to.
  - **Needs checking in the app:** drag and drop onto the vault page, the menus, saving copies, the full check on a big
    vault, Clean up on a real library, real comics as local manga.

- 2026-12-25 — **The one-app work, checked on Windows with a copy of a real library.** 477 tests pass on Windows.
  - **Which library:** with a Preview library and one of its own, the app worked on its own (possibly months old) while the
    question was still open. `InstanceGuard.Paused` now also covers that (`LibraryChoice`); `--bring-preview-library` answers it at startup.
  - **Straight-through numbers under a named season** ("Show Season 2 - 179" = episode 9 after 170):
    `ReleaseMatcher.CountsFromTheStart`. `EpisodeNumberRepair` (in the airing-status refresh, before auto-removal)
    corrects progress and jobs recorded wrongly before; `TrackWatching` no longer ticks episodes past a season's end.
  - `TitleResolverService.Normalize`: a title in another script left only "season 2", which matched an unrelated show. Now no key.
  - Source packs: `BatchContainsEpisode` and `System.Text.Json` 10 are back, because packs built earlier use them.
    **Before removing something public from Core as unused, or a package, think of the packs.**
  - Downloads handed to another program that never arrived fail after 30 days (`OtherProgramWait`).
  - `pack.ps1` packs one app; a version with a dash is an early one. The website speaks of early versions.

- 2026-12-24 — **One app, a look of its own, and the reports from Discord.**
  - **One app:** `Flavor`/`BuildInfo.IsPreview` are gone. `PreviewLibraryImport` offers once to bring a Preview's library,
    settings and vault over (what it replaces goes to `before-preview-import-*`). `InstanceGuard` still pauses beside an old
    Preview that's running. Early versions are a setting (`EarlyVersionsKey`), and an install packed as
    `SentrychanPreview` stays on its own update channel.
  - **Downloads:** `DownloadQueueManager` is the one gate (default 3 at once; a stalled one steps aside; the reason is kept).
    The limit "didn't work" for two reasons: five ways past it, and Settings starting from `SystemDefault`, so
    saving anything handed downloads to another program. Delete all, own torrents/magnets (`OwnTorrents`,
    `AddTorrentsDialog`), entries of the user's own.
  - **Episodes:** `ReleaseNameShapes` settles the odd name shapes before any of the three parsers; `EpisodeLedger` and
    `WatchProgress` replace the one number that meant both downloaded and watched. Old ticks can't be told apart,
    so they start empty ("Watched up to here" sets them).
  - **Watch party** (`Core/Party`): one code per room. Online rooms use the account service's realtime server as a relay
    that reads nothing; direct rooms run on the host's computer and can play the host's file. The voice, tunnel and
    cloud-browser code went with the old page; `frpc.exe` is no longer used.
  - **Look:** see "Things that will bite you". Themes redrawn, pop-ups inside the window, the pixel character everywhere.
  - **Secret mode:** switching reloads every page both ways at once; Settings hides everything tagged `[AI]`. It's left out of the
    release notes on purpose, like the mode itself.
  - **Discord:** `tools/discord/feedback.py` (see its README) brings new posts into `Feedback and logs/discord/`. Not into issues:
    the repository is public and posts carry people's names.
  - **CI:** `.github/workflows/desktop-builds.yml` (main and `claude/**`). It had failed since November because the vault
    tests needed a keyring; tests now use a key held in memory.
  - **Needs checking on Windows:** the player's drawn controls and party video (VLC inside the window), bringing over a real
    Preview library, sign-in start replacing the Preview's, toasts, a big library in all four themes.
  - **Needs checking between two computers:** a direct party with the host's file, and an online room (the account
    project must allow public realtime channels), friends' requests and "join".
  - **Needs checking on a Mac:** the Keychain part of bringing a Preview over, Mihon's download bubble.

- 2026-11-05 — **Shows with seasons inside them.**
  - A show is the rows sharing `LibraryShows.ShowKey`, the key that names its folder, so a card and a folder can't
    disagree and no migration is needed (`Library/ShowLibrary.cs`). One library card per show (`ShowGroup.Lead()`: the
    season asked for, airing, just added, latest), with a badge ("3 seasons", "S4 new").
  - Show page: tabs from `ShowLibrary.Seasons` (the season chain + tracked rows + the show's folders), plus Specials,
    Extras and other folders as file lists. A tab for a season not in the library adds it, unfollowed.
  - Filing: a file's season comes from its name or folder; a later season the database knows joins its show as a
    `Paused` row (`NewSeason`), through the watcher, batches and hand-picked single files. The folder can name the show
    when the files don't. Other programs' folders wait until quiet (`FolderQuietTime`).
  - Search: `ShowSearch` — punctuation-blind, any season's name; a season in the query opens that season. The Download
    Hub's library check and Latest's title match use it. The file locator and library scan skip side folders, whose numbers
    aren't episodes (`BatchFiling.IsSideFolder`).
  - Show page styled after Jellyfin: hero with AniList banner art, season poster cards, breadcrumb, a season page with
    the episode tiles, and the technical sections under one expander.
  - **Needs checking on Windows:** the show page and cards with a big library; the light themes; a real season detected
    end to end.

- 2026-10-11 — **"What's new" after updates.** `Assets/changelog.json` + `Core/Updates/Changelog` (which notes are
  new: ids newer than AppConfig `ChangelogSeen`; a fresh install remembers the newest and shows nothing; an install
  used before the notes existed sees the latest few) + `WhatsNewDialog`, shown once at startup after the first-run
  steps, and on demand from Settings → About. Seeded with three entries (10-06, 10-07, 10-11).

- 2026-10-11 — **Downloads that stop for good: the torrent engine now recovers by itself.**
  - **Found in a Mac tester's report:** three times the same pattern — every torrent sat still (0–99%) with a
    frozen "peers available" count for hours, and restarting the app finished them within minutes. The last time
    the engine had been up 2½ days across sleeps; new torrents never left 0% while the feeds were still read fine.
  - `MonoTorrentBackend`: a stalled torrent (5 min without progress) is restarted on its own; stalled again while
    no download anywhere has moved, the engine is rebuilt (`RestartEngineAsync`: stop all — saving fast-resume —,
    dispose, new engine, `RestoreAsync` re-adds every unfinished job, paused ones re-paused). Also rebuilt after a
    sleep (a poll tick > 90 s late) and after a network change with nothing moving for 60 s. At most once per
    15 min, and not more than 3 times in a row without progress (a swarm nobody seeds stays stalled).
    The STALLED log line now says connected peers, seeds/leechers, DHT state and engine uptime.
  - Live check on Windows (a public, well-seeded installer image): 18% at ~6 MB/s → engine rebuilt → resumed from
    18%, back to ~6 MB/s within 15 s. The sleep/network triggers need checking on a Mac.
  - `RssFeedProbe`: a link ending in `/torrent` (no extension) counts as a download link — the check called a
    working feed useless.

- 2026-10-10 — **AniList as the anime-info source; the library's show info refreshed.**
  - **Why:** the offline anime database's project was archived (last update 2026-07-04), so shows that started
    after it were missing or stuck as "upcoming" with a one-episode placeholder; and Jikan's requests were timing
    out (15 s) by the dozen a day. Show details, search and new-show matching all suffered.
  - `Core/Services/AniList/`: `AniListClient` (GraphQL, one gate for the whole app: reads `X-RateLimit-*`, waits out
    a 429 up to 3 times, foreground requests go ahead of background ones; limit is 30/min while AniList is degraded),
    `AniListMapper` (to Jikan's `AnimeResult` and status words, and to the database's vocabulary), `AniListCatalog`
    (everything started since the snapshot − 90 days, everything airing, what finished since, and — by AniList id —
    the ~900 entries the database still had as airing/upcoming; ~1,200 shows, ~70 requests, background, at most twice
    a day, `anilist-catalog.json`; finished ones are carried over instead of re-asked), `AniListShows` (MAL id ↔
    AniList show: database links, then AniList's `idMal` when nothing else claims it, then a title search checked by
    name similarity, learned links in `anilist-links.json`).
  - **AniList's MAL ids aren't always right**: it gives a split show's later parts the first part's id. The resolver
    trusts an `idMal` only when the database doesn't tie that MAL id to another AniList show and the batch doesn't
    share it; otherwise it matches the show to a MAL-only entry of the same kind and year by names (Jaccard ≥ 0.75,
    seasons agree, clear margin).
  - `TitleResolverService.ApplySupplement` merges the catalog into the index (status, placeholder lengths — a finished
    length from the database is kept, it may be MAL's split —, season, extra names, new entries), on copies swapped in
    whole. AniList's SEQUEL/PREQUEL links (`SeasonMal`) join season families even for a one-episode first part (the
    ≤2-episode filter is for the database's untyped links). The database is no longer re-downloaded when unchanged.
  - `AnimeApiService`: details, search, seasons and recommendations from AniList first, Jikan behind it. Schedule:
    `AniListAiringScheduleService` (exact airing times; library shows first, then the most popular; Japanese, not
    shorts, unless in the library) before the MAL schedule. Season families: AniList relations first.
  - **Library refresh** (`AiringStatusRefreshService`): the whole library in one or two AniList requests, at startup,
    every 12 h, from Settings → Library → Show info → Refresh now, and on opening a show page. Status always; episode
    count unless the show was already finished with a count; year and kind only when never set (they name folders).
  - Real data (copies): all 13 library shows placed; the airing 3rd season of a long show went 1 → 12 episodes and
    "Not yet aired" → airing; a two-part ONA whose AniList entry carries the first part's MAL id was linked by name and
    its releases ("… - 04", counted from the one-episode first part) now match. 869-pair regression unchanged with and
    without the top-up. 297 tests.

- 2026-10-06 — **Season families (step 2: library layout) + the show page.**
  - `Library/SeasonLayout` places a series in its show's folder: parts ("Part 2", or a cour sharing the
    chain key) **continue their season** (offset = the earlier FINISHED parts of that season; an unknown length →
    the file is left alone and reported). An entry named apart from the show (`LibraryShows.ShowKey`: base title
    cut at " - ") gets its own show folder counted from season 1 there, with the arc's first year. Per show
    `Series.SeparateParts` (migration `AddSeparateParts`) = one season per entry; the show page's Library Files
    shows the switch only when it changes anything. Filing, Tidy (`TidyPlanner.MatcherPlacement`), the locator
    and the library scan all read the same placement; `SeasonLayout.Resolver` is set in Program.cs.
  - Show page (`d3a51f8`): opens at once on long shows (episode grid from the DB first, one folder pass for all
    episodes, details load in the background with a status line instead of a spinner over the page).
  - Dry run on the real library: only straight-through names in an already-right season folder are renamed
    (13–24 → S02E01–12); already-tidied shows don't move.
  - **Per-show numbering (`09af89c`):** `Series.EpisodeNumberOffset` (migration `AddEpisodeNumberOffset`; show page →
    Release Groups → "Groups release episode 1 as", empty = automatic, 1 = groups restart). When set,
    `ReleaseMatcher` uses it instead of the chain: a release named after an earlier season (or, with seasons the
    database doesn't link, the same show's title) counts straight through; one named after this season is its
    own number unless past the season's length. Also `AbsoluteForms` (catch-up/Fill Gaps queries, the locator),
    the monitor's title-match fallback (`WithUserOffset`) and Tidy (`TidySeries.NumberingOffset`, for rows
    with and without a season chain). Episode tiles show "#N" under their number; the progress line too.

- 2026-10-06 — **Season families (step 1 of 2: matching).** `SeasonFamilyService` links a show's seasons through MAL
  sequel/prequel relations (Jikan `/anime/{id}/relations`, paced, `season-families.json`, refreshed from the monitor
  in the background); without it, `TitleResolverService` walks the offline DB's `relatedAnime` links between entries
  of the same type, keeping >2-episode entries named after the show, combined with the title chain.
  `ReleaseMatcher` counts a straight-through number from the entry the release names, and a named season from
  the entry its title names alone; parts share their season (`SeasonsOf`), a title stating its season wins.
  Used by the monitor (+ `AbsoluteForms` catch-up queries), the downloads watcher, Latest's add, the library scan,
  the episode locator and Fill Gaps. Regression over 869 real release/show pairs unchanged; real names checked
  (straight-through third season, season split in parts, cours under an older series, a 170-episode show's sequel).
  **Step 2 (open):** library season folders for parts (separate by default, per-show merge switch), a per-show
  episode offset, both numbers shown.

- 2026-10-06 — **Release-group rule; failing feeds back off instead of switching off.**
  - `ReleaseGroupPolicy` (Core): one preferred-groups list + a mode — **Prefer my groups** (default: wait
    up to 12 h for a preferred group, then take another), **Only my groups**, **Any group** — each overridable per
    series (`Series.GroupMode`, `Series.PreferredGroups`, migration `AddSeriesGroupRule`; the show page's "Release
    Groups"). Applies to automatic downloads only (the feed monitor and its catch-up search), never to what the user
    picks in Search or Latest. The first release seen from another group is stored with its link
    (AppConfig `ReleaseGroupSightings`), so the fallback works after a busy feed has moved past it.
    "Auto-download only from" (`AutoDownloadGroups`) is merged into the preferred list at startup and retired.
    Latest has a "My groups only" view filter.
  - `FeedBackoff`: a failing feed is retried after 30 min, 2 h, then 6 h — no longer switched off for good after 10
    failures (a short outage left a main feed off for days). Feeds the old rule switched off are turned back on once.
  - Logging: EF Core's per-command lines are overridden in Serilog (AddSerilog passes every category through).

- 2026-10-05 — **First Mac tester's feedback.**
  - **All builds:** one sidebar toggle (a panel icon, not an arrow — the "‹" and the edge "⟩" were both on
    screen and read like "Back"). Sources import takes any shape (`SourcesInput`: the .scsources, it renamed or
    re-zipped, the folder a Mac unpacks it to, `sources.json`, a bare pack; skips `__MACOSX`/`._*`; a DLL must
    reference Sentrychan.Core to count as a pack), by drag and drop too; packs load from bytes (file stays
    unlocked) and a new one is live at once (`ISourcePackHost`); preferred groups merge instead of "only if unset";
    a "Check my sources" (`SourcesChecker`, live tests of feeds, search, each manga source) follows every import;
    things dropped into the sources folder by hand are taken in at startup (`TidySourcesFolderAsync`, kept in
    `sources/.imported`). A deleted anime folder is created again (`LibraryFolder.Ensure`, not on a disconnected
    drive) — the filer used to give up on every download — and the library scan offers "Recreate folder".
    Settings: "Show advanced settings" hides engines, interval, other programs' paths, the danger zone; Startup
    section (open at login, macOS); OS-fitting labels and examples. First-run folders are pre-filled. Windows are
    kept inside the screen's work area (`WindowFit`). The macOS app menu says the app's name.
  - **Test builds** (`-p:TestBuild=true`, the Mac/Linux CI packs): Debug logging, console lines in the log, every
    window logged and screenshotted (`logs/screens`), a self-check report on the first start of each version and
    "Report a problem" (`DiagnosticReport`: folders + write test, series vs folders, recent downloads, settings with
    secrets removed, sources check, warnings, logs, screenshots → a zip on the Desktop).
  - **Mac installer:** CI strips the app launch from Velopack's postinstall, adds a conclusion page, and installs the
    package on the runner to check nothing starts. First start asks about open at login (LaunchAgent).
  - **Needs checking on a Mac:** all of the above on the tester's machine; their first-start report should say why
    the UI overlapped on first boot.

- 2026-10-01 — **Sources file + "Add your sources" guide** (no phase; for public builds, which ship sourceless).
  - `Core/Sources`: `SourcesFile` (`.scsources` = zip of `sources.json` + `packs/*.dll`; a bare JSON manifest
    reads too; pack entries can only land in the sources folder), `SourcesTransferService` (export; import only
    adds — feeds by URL, groups only if unset, packs copied, Mihon repositories queued in AppConfig
    `MihonBridge.PendingRepositories` and added when the server runs), `RssFeedProbe` (is a pasted link a feed,
    with items that carry a .torrent/magnet link — names no site).
  - Settings → Sources → Sources file: Import / Export / How to add sources…. The guide (`SourcesGuideDialog`)
    opens at launch while there are no feeds, no packs and Mihon is off, until "Don't show" (`SourcesGuideDismissed`).
  - Mihon section: the Repositories box shows whenever the bridge is on (adding one starts the server), with a
    line on what a repository address looks like; "Turn on" skips the download explanation when installed.

- 2026-09-30 — **More Windows checks**, on a placeholder copy of a real library (own data dir).
  - **Tidy library:** a real first run mangled scene-named folders (`Show.S02.COMPLETE.1080p…-GRP[tag]`)
    and filed a creditless `ED2` as episode 2. Fixed (`FolderNameCleaner` scene rule, `ReleaseName.IsExtra`);
    a second run repairs the folders. Move + Undo round-trip files, sidecars and records. New:
    **per-folder "leave alone"** (row ⋯ menu → AppConfig `TidyLeaveAlone`; "Include again" in the dialog) for
    folders with no series record, where "Don't tidy" isn't available.
  - **Mihon bridge:** download (≈330 MB, pinned hash), unpack, start in ~6 s, listens on 127.0.0.1 only, no
    firewall prompt, and the job object ends java when the app is killed. Extension install not tried (needs a
    repository the user adds).
  - **Mihon-style screens:** Library, Updates, History, Browse, Downloads and the title page all render with a
    real library. History starts empty (nothing back-filled from older reading progress).
  - **Tray footprint:** endless animations now pause while hidden, `BackgroundTrim` frees memory, and Windows
    renders through the redirection surface (the WinUI compositor woke every frame while hidden).

- 2026-09-29 — **Checked on Windows** (the preview is now the developer's everyday app; `preview` was
  merged into `main` as PR #1). 200 tests pass on Windows (+3 opt-in).
  - **Works:** the preview beside a running stable (banner, "Paused — other app running", RSS checks and
    the download watcher skipped); copying a real library (11 series, a 1,190-item vault) with the
    automatic restart and both migrations; the top bar and sidebar badge.
  - **Fixed:** the copy dialog never closed after a successful copy (its busy guard cancelled its own
    close), so the restart never happened; the sidebar "Preview" badge ran past the edge (now under the
    name); startup ran twice (constructor + window) so first-run dialogs appeared twice — on `main` too;
    a local-source test that tied on Windows.
  - **Added:** "I'm replacing Sentrychan with the preview — bring everything" in the copy dialog
    (`StableLibraryCopy.Stage(…, switchingForGood)`): vault key + pinned vault root + unfinished downloads
    come along.
  - **Website:** the merge put the macOS/Linux copy live before any release had those builds. The page
    now says Windows and reveals macOS/Linux (copy, "Also for" links, install notes) only when stable or
    the current preview carries their installers. Meta descriptions stay "Windows" until then — update
    them by hand at that release.
  - **Still to check on Windows:** the Mihon bridge end to end (download, java.exe firewall prompt, job
    object), Tidy library on a copy of a real library, the Mihon-style screens with a big library,
    Mihon backup import with a real phone backup, preview packaging and the preview update channel.

- 2026-09-29 — **Phase 6 done** (macOS and Linux, plus the website section). 198 tests pass (+3 opt-in).
  **The app now starts and runs on Linux** (launched under Xvfb, both from the build output and from
  the packed AppImage: welcome screen, second launch hands over and exits). CI workflow ran on GitHub.
  - **Startup blocker fixed:** the show-window listener created a named `EventWaitHandle` (Windows-only)
    on a background thread → crash elsewhere. `Core/ShowWindowSignal`: Windows keeps the event (same
    names); macOS/Linux use a per-user named pipe, next instance created before the current one is
    released (back-to-back launches aren't lost; stale socket file from a crash is fine).
  - **Paths:** `AppPaths.PlatformRoot` — Windows `%AppData%` (unchanged), macOS
    `~/Library/Application Support`, Linux `$XDG_DATA_HOME` (absolute only) or `~/.local/share`.
  - **Secrets:** `Core/Secrets` — `ISecretStore`, `SecretStores.Current`. Windows: `DpapiSecretStore`
    (same entropy → existing vault key, session and `enc:v1:` values open unchanged). macOS/Linux:
    `KeyWrappingSecretStore` (AES-256-GCM, "SCS1" | nonce | tag | cipher, entropy as AAD) under a
    per-app master key in the Keychain (`KeychainVault`, Security.framework P/Invoke, service = app
    name, account "master-key") or the Secret Service (`LibSecretVault`, libsecret `*v_sync` via
    runtime-bound delegates, schema `app.sentrychan.MasterKey`). No store → `UnavailableSecretStore`
    throws `SecretStoreUnavailableException` with install instructions — the old plaintext fallback
    in `SecretProtector` is gone. Callers: vault key, Supabase session (not remembered, logged),
    qBittorrent password (Settings shows the message; router logs and uses none). libsecret tested
    against a real gnome-keyring (`SENTRYCHAN_KEYRING_TEST=1` under `dbus-run-session`, "session"
    collection). The vault opens at startup, so the first start touches the keyring (on a bare
    session gnome-keyring asks to create a default keyring; normal desktops have one unlocked).
  - **Video:** `UI/Services/VideoSupport` — Linux probes `libvlc.so.5`; missing → the player shows how
    to install VLC per distro. `VideoLAN.LibVLC.Mac` for `osx-*` RIDs, `.Windows` otherwise except
    `linux-*`/`osx-*` (a no-RID build is unchanged).
  - **Notifications/tray:** `App/DesktopNotificationServices.cs` — macOS `osascript` (texts as argv),
    Linux `notify-send`; secret mode respected. Closing the window: Linux minimises (tray needs a
    StatusNotifier host many desktops lack), macOS hides and the Dock icon reopens it
    (`IActivatableLifetime` Reopen).
  - **Other edges:** `UI/Services/ShellLauncher` (Explorer / `open -R` / `xdg-open`) replaces five
    `explorer.exe` calls (Windows keeps `/select,"path"`). Tunnel helper: `frpc` per OS, and a plain
    "not available on this system yet" off Windows (only the Windows package carries it). External
    players already fall back to the internal one. Vault hidden attribute: already guarded; dot-folder.
  - **Found on the way (all OSes):** the download-backend router read AppConfigs before migrations —
    every first run logged errors; now initialised after them.
  - **Updates:** preview channels per build: `preview` (Windows, unchanged), `preview-linux`,
    `preview-osx-arm64`, `preview-osx-x64` (`VelopackUpdateService.PreviewChannelFor`). Pack id
    `SentrychanPreview`, version `<Version>-preview.<run>`.
  - **CI:** `.github/workflows/preview-desktop.yml` (push to `preview` + manual): build both flavours
    and test on ubuntu, then publish self-contained source-less (`-p:IncludeSources=false`) and pack
    with vpk 1.2.0 (needs .NET 10 to run; AppImage needs `squashfs-tools`): linux-x64 AppImage
    (ubuntu-22.04), osx-arm64 (macos-15), osx-x64 (macos-15-intel) via `vpk bundle` → ad-hoc
    `codesign -s -` → `vpk pack`. Uploaded as workflow artifacts (30 days) only — no Releases.
    Both runs green on GitHub: tests, linux-x64, osx-arm64 and osx-x64 packs (Linux also run locally).
  - **Website (`docs/index.html`, live when preview merges):** "Windows, macOS and Linux" in tagline and
    meta; main button follows the visitor's OS (stable asset → preview asset → install notes), "Also
    for" the other two; release cards list their systems; Installing has a macOS notice (unsigned,
    Open Anyway steps, funding link `js-fund`, funding is what stands between it and a clean install)
    and a Linux notice (AppImage, chmod +x, VLC, keyring). Rendered in headless Chromium.
  - **Needs checking on a Mac:** first launch + Open Anyway on both architectures, Keychain key creation
    (no prompt expected for the app's own item), notifications permission, Dock reopen, menu-bar tray,
    VLC playback from the bundled library, Finder reveal, the Mihon bridge's macOS bundle.
  - **Needs checking on Linux desktops:** GNOME (no tray without the AppIndicator extension → minimise
    path) and KDE (tray), KWallet via libsecret, notify-send, a real window manager, playback with
    system VLC, AppImage on an older distro.
  - **Needs checking on Windows:** nothing should change — DPAPI data opens, show-window event, toasts,
    Explorer select; the router-after-migrations reorder on a first run.
  - **Known limits:** the tunnel helper (internet watch parties) and PotPlayer are Windows-only; stable
    Mac/Linux packages need a release pipeline decision (the workflow only makes previews); no
    Developer ID signing/notarisation (unfunded); the AppImage uses system VLC.

- 2026-09-29 — **Phase 5 done** (Mihon backup import). 180 tests pass (+2 opt-in real-server tests, both pass here).
  - **Reader:** `Core/MihonBackup/TachibkReader` — gzip (or raw) protobuf, hand-rolled wire reader, no new
    dependency. Field numbers from Mihon's `data/backup/models` (listed in the class doc). Reads manga
    (source id, url, title, description, status, cover, dateAdded, chapters, category *orders*, favorite,
    history), categories (name, order), sources (name, id); skips the rest (tracking, prefs, stores).
    Tests write backups with their own protobuf writer (`Tests/MihonBackup/TachibkWriter`), incl. packed
    lists, negative ids and fields to skip.
  - **Importer:** `MihonBackupImporter.PlanAsync` (no writes) → `ApplyAsync`. Only favourites are library
    entries; a non-favourite already in the library still gets its reading state.
    - Bridged source installed (`BridgedMangaSource.Source.Id` = backup source id): exact match by URL
      (`mangas(condition:{sourceId,url})`). Unknown to the server → the whole file goes to its
      `restoreBackup` (GraphQL multipart; flags: manga + chapters only), then looked up again. Chapters
      come from the server's DB (`chapters(condition:{mangaId})`, no site request), synced in place, and
      matched by URL.
    - Otherwise: by normalised title among library titles (several → only if one is on a source with the
      backup's source name), chapters by number (scanlator breaks ties) then name. Works with the bridge off.
    - Categories created by name (existing reused), linked additively; reads only forward
      (`SetReadAsync(read: true)`); bookmarks added; history upserted if newer. Re-import is a no-op.
    - Unmatched: reason per title + "sources of the titles that couldn't be matched: X (n)".
  - **Bridge:** now also started with `globalUpdateInterval=0` (the server's own timed library updates
    would hit sites; the app runs its own update checks — verified the server accepts 0).
  - **UI:** Settings → Library → Backup → "Import Mihon backup…" → `MihonImportDialog` (plan, Import,
    progress, Stop, result).
  - **Needs checking on Windows:** a real Mihon backup from a phone (size, speed, odd titles), the dialog
    visually, the file picker filter (`*.tachibk`).
  - **Known limits:** tracking, per-title reader settings, excluded scanlators and notes aren't imported;
    history keeps one row per chapter (the app's model), so read durations are dropped.
  - **Next:** Phase 6 (macOS and Linux).

- 2026-09-29 — **Phase 4 done** (Mihon extension bridge, opt-in). 168 tests pass (+1 opt-in integration test).
  - **Server:** Suwayomi-Server **v2.3.2243** pinned in `Core/MihonBridge/BridgeRelease.cs` with SHA-256 per
    bundle (win-x64 zip, linux-x64 / osx-x64 / osx-arm64 tar.gz — hashed from the published files here).
    No bundle → the section says "not available on this system" (e.g. Windows on ARM). Installed to
    `AppPaths.MihonBridge/server/<version>` (the `electron/` launcher shell is dropped); the server's own
    data (its DB, extensions, source settings) lives in `mihon-bridge/data` and survives upgrades.
    Upgrading = re-read the new tag's GraphQL schema, re-record fixtures, pin new hashes.
  - **API:** GraphQL `/api/graphql` only (REST v1 is deprecated upstream; only image URLs point there).
    Read from the tag's source: `fetchSourceManga` (POPULAR/LATEST/SEARCH + `FilterChangeInput`),
    `fetchManga`, `fetchChapters`, `fetchChapterPages`, `source{filters,preferences}`,
    `updateSourcePreference`, `extensions`, `fetchExtensions`, `updateExtension`, and repositories as
    `addExtensionStore`/`removeExtensionStore`/`extensionStores` (the `extensionRepos` setting is
    deprecated at this tag). Ids are `LongString` (text). Union fields are aliased (`selectDefault:` …).
  - **Process:** `IBridgeProcessLauncher` → `JavaBridgeProcessLauncher` (bundled `jre/bin/java -jar
    bin/Suwayomi-Server.jar`, `LD_PRELOAD` of the bundle's `catch_abort.so` on Linux like its own script).
    `-Dsuwayomi.tachidesk.config.server.*` overrides: `rootDir`, `ip=127.0.0.1`, `port`, `webUIEnabled=false`,
    `initialOpenInBrowserEnabled=false`, `systemTrayEnabled=false`, `backupInterval=0`, `kcefEnabled`
    (= "Allow web checks", off by default: it downloads a browser runtime). Port: last one if free, else
    any free one. Health check = `aboutServer`, 2 min budget. `MihonBridgeService` is a hosted service
    (stopped with the host) and starts the server on first use (a bridged source, a cover, Settings'
    Start). A pid file lets the next start kill a server a crash orphaned (only if it's a `java` process).
    Windows: kill-on-close **job object** (`WindowsJob`) — **needs checking on Windows**.
  - **Sources:** `BridgedMangaSource : IMangaSourceService` per installed source (Mihon's local source
    id 0 is left out). Manga/chapter `SourceId` = the server's ids. Covers are stored as
    `mihon-bridge:/api/v1/manga/<id>/thumbnail` and resolved by `AsyncImage.UrlResolver` (the port may
    change; the disk cache keys on the stable URL). Pages are absolute URLs on the running server.
    Names in the app are picked once and cached (`MihonBridge.Sources`), with " (Mihon)" on a clash, so
    library entries keep resolving; the registry gets them at startup without starting the server.
    Contract: `GetFilterListAsync` (default → `GetFilterList`); registry `Remove` (default no-op), copy-on-write.
  - **Errors:** `BridgeException` (`NotRunning` / `WebCheck` / `LoginRequired` / `Source`) — the server's
    message without its Java stack; classified on the message only (every stack passes the server's
    Cloudflare interceptor).
  - **UI:** Settings → **Sources** tab (Local manga + Source packs moved there) → Mihon extensions:
    explain-then-download, progress/cancel, retry, Start/Stop/Turn off, Allow web checks, repositories
    (user-typed only — none shipped, suggested or pre-filled), extensions (language, 18+, installed,
    update, obsolete; install/update/uninstall; adult ones only in secret mode), per-source Settings dialog
    (`SourcePreferencesDialog`: switch, checkbox, text, list, multi-select). Acts at once (not Save).
  - **Tests:** client/filters/source/installer/service against `Sentrychan.Tests/Fixtures/Suwayomi` (see its
    README: recorded vs hand-written). `SuwayomiIntegrationTests` runs the whole thing against a real
    server when `SENTRYCHAN_SUWAYOMI_DIR` points at an unpacked bundle — passed here on Linux.
  - **Needs checking on Windows:** install from the real release (zip, hash), first start (Windows
    Defender/firewall prompt for java.exe on loopback?), job object kills java when Sentrychan is killed
    from Task Manager, the Sources tab and settings dialog visually, reading/downloading a bridged
    chapter end to end, and whether the system proxy (if any) bypasses 127.0.0.1 for page downloads.
  - **Known limits:** no auth on the loopback server (another local user could reach it while it runs);
    extension install/uninstall only refreshes sources afterwards (a title from an uninstalled source
    stays in the library, unreadable, until reinstalled); "Allow web checks" applies on the next start.
  - **Next:** Phase 5 (Mihon backup import).

- 2026-09-29 — **Phase 3 done** (Mihon-style manga UI, opt-in). 127 tests pass.
  - **Setting:** `MangaUiStyle` (`Classic` default | `Mihon`), Settings → Appearance → Manga screens; the
    main window swaps the Manga, Novels and title-page views (`IsMihonMangaUi`).
  - **Data:** migration `AddMangaLibrary` — `MangaCategories`, `MangaCategoryLinks`, `MangaChapterBookmarks`,
    `MangaReadingHistory` (one row per chapter), `MangaChapter.FetchedAt` (set only for chapters found on a
    title already synced — the first sync isn't "news") and `.SourceOrder`. `MangaService` writes history on
    every reader position save.
  - **Core:** `Sentrychan.Core/MangaLibrary/` — `MangaLibraryService` (categories, entries, updates, history,
    bookmarks, bulk read/unread keeping progress consistent, mark-previous, **migration** matching chapters
    by number and carrying read state/bookmarks/history/categories), `LibraryQuery`/`ChapterQuery`/`UpdatesQuery`.
    A chapter counts as read if its flag is set *or* it's ≤ the title's progress (classic "mark read" only
    moved progress).
  - **Download queue:** `MangaDownloadService` is now an ordered queue (2 slots) with `PauseAll`/`ResumeAll`
    (running chapters keep their place and pages), `Move`, `CancelEverything`, `Queue`, `QueueChanged` —
    interface members default-implemented.
  - **UI:** `ViewModels/Mihon/*`, `Views/Mihon/*`, dialogs `MangaCategoriesDialog` (edit + pick mode) and
    `MangaMigrateDialog`. `MangaDetailViewModel` is shared (partial `.Mihon.cs` adds filters/sort/selection/
    bookmarks/download-next/migrate); new screens (Updates, History, Browse, Queue, Mihon library) have
    their own VMs since classic has no counterpart. Browse reuses `MangaResultVm` and the preview dialog.
  - **Headless UI smoke tests** (`Sentrychan.Tests/UiSmoke`, Avalonia.Headless + Skia): every Mihon tab, the
    Mihon title page and the Tidy dialog load with real VMs over a seeded DB. Set `SENTRYCHAN_SCREENSHOTS`
    to a folder to get PNGs — a first visual check; they looked right after one fix (cards shrank to
    their title width).
  - **Needs checking on Windows:** everything visually with real covers and a big library (hundreds of
    titles: the library grid isn't virtualised; the title page's chapter list is); flyouts/context menus;
    the reader opened from History/Updates returns to the title page; category pick dialog; migrate with
    two real sources; pause/resume with real downloads.
  - **Not done / follow-ups:** the queue isn't persisted across restarts; per-category display settings are
    global (Mihon has per-category); library "update" runs the existing `MangaUpdateService` for everything.

- 2026-09-29 — **Phase 2 done** (manga source contract v2). 106 tests pass.
  - `IMangaSourceService` gains, all default-implemented: `Info` (`MangaSourceInfo`: stable id, name,
    language, `IsNsfw`, `SupportsLatest`), `GetPopularAsync(page)`, `GetLatestAsync(page)`,
    `GetFilterList()`, `SearchAsync(query, page, FilterList)` → `MangaPage(Items, HasNextPage)`.
    Defaults fall back to `BrowseAsync`/the v1 `SearchAsync` (page size 24; a full page ⇒ `HasNextPage`).
    The XML docs on the interface are the pack authors' reference.
  - Filters (`Interfaces/MangaFilters.cs`) mirror Mihon: Header, Separator, Select, Text, CheckBox,
    TriState (Ignore/Include/Exclude, `Cycle()`), Sort (`SortSelection(Index, Ascending)`), Group.
    Mutable state, `Clone()`/`Reset()`/`IsChanged`; the app always edits a clone.
  - `LocalMangaSourceService`: Popular (by title), Latest (most recently changed folder), a "Sort by"
    filter, real paging. `IMangaSourceRegistry.Find(idOrName)` (default-implemented, no fallback).
  - **Compatibility verified:** a pack compiled against `main`'s Core loads with the new Core and gets
    Info/Popular/filters through the defaults (checked by hand in the container; not a committed test).

- 2026-09-29 — **Phase 1 done** (Tidy library). 94 tests pass; both flavours build.
  - **Core (`Sentrychan.Core/Library/`):** `NamingTemplate` (presets + tokens; empty tokens vanish with
    their brackets; Windows-illegal chars dropped like the old folder names), `ReleaseNameParser`
    (AnitomySharp + bare "05" + strict SxxEyy), `FolderNameCleaner`, `EpisodeNumbering` (continued counts →
    season-relative only when every earlier season's total is known; otherwise *unsure*), `LibraryShows`
    (seasons sharing a base title share a folder; folder keys match "Show", "Show (2020)", tagged names),
    `TidyPlanner`, `TidyExecutor` (journal in `AppPaths/tidy-journals`, each move recorded *before* it
    happens; undo reverses only what it can see happened), `TidyRecords`, `LibraryFiling`,
    `LibraryMetadata`, `LibraryTidyService`.
  - **Data:** migration `AddLibraryTidy` — `Series.Year/MediaType/TidyExcluded/KeepFileNames`, table
    `LibraryFileOrigins` (current path → name it downloaded as; path NOCASE unique).
  - **App behaviour changes:** new downloads are filed by the template (default Jellyfin/Plex), season
    from the RSS title or the series title; uncertain numbers keep the release name in the template's
    folders; "Don't tidy" keeps the old layout. Repair/fill-gaps use the original name (cached-torrent
    lookup *and* re-staging). Locator/library scan understand both layouts and original names.
    `ITitleResolverService.GetByMalId` (default `null`) gives year/type from the offline DB.
  - **UI:** Settings → Library → File naming (preset, custom template, live example, "Tidy library…");
    `TidyLibraryDialog` (before → after list, problems first, ticks, counts, Move, Undo last tidy;
    playback positions follow); series page → "Library Files" (Don't tidy / Keep full file names).
  - **Needs checking on Windows:** the dialog and settings visually; a real tidy + undo on a copy of a
    library (incl. a case-only rename, which goes via a temp name); the open-file check (`FileShare.None`)
    against a file playing in the internal player and in an external one; repair of a renamed episode
    end to end.
  - **Heads-up:** stable (main) doesn't know the new layout — its locator won't find episodes the
    preview filed as "Show (2023)/Season 01/Show S01E05.mkv", so a stable run on the same library could
    re-download them (Minimal's bare "05" isn't recognised by stable either). While both are used on one
    library, either set "Don't tidy" on the series or port the locator/normaliser change to stable.

- 2026-09-29 — **Phase 0 done** (branch `preview`). Both flavours build (`dotnet build Sentrychan.sln`,
  add `-p:Flavor=Preview`; also with `-p:IncludeSources=false`); `dotnet test Sentrychan.Tests` → 27 pass.
  Warning count unchanged from `main` (26).
  - **Build fix first:** `Assets/frpc.exe` is git-ignored, so a fresh clone failed MSB3030. It's now
    copied only if present (`FrpTunnelService` already reports a missing binary).
  - **`AppPaths`** (Core) replaces every hand-built `%AppData%/Sentrychan`; `SENTRYCHAN_DATA_DIR`
    overrides. `AppPaths.StableDataDir` is stable's folder whatever the build (the copy source).
  - **Flavour:** `Directory.Build.props` → `Flavor` (Stable|Preview, anything else fails the build);
    Core generates `obj/.../BuildInfo.g.cs` (`BuildInfo.Flavor`, `.IsPreview`, `.AppName`). Preview:
    data in `Sentrychan Preview`, title/tray/product name "Sentrychan Preview", `Border.chip.preview`
    badge beside the logo (sidebar + top bar).
  - **Updates:** `VelopackUpdateService` — stable unchanged; preview `prerelease: true` +
    `ExplicitChannel = "preview"`. Preview packages must be packed with `--channel preview` (Windows).
  - **Never both at once:** `InstanceGuard` (Core). Single-instance mutex/show-event names are now per
    flavour (stable keeps the old names); at startup each probes the other's mutex (by taking it —
    stale named mutexes survive crashes on Unix). If held: RSS checks (incl. manual/tray), torrent
    enqueue, pending promotion + startup torrent resume, download-folder watcher, manga chapter
    downloads and the manga update check are skipped for the session, and a banner shows
    `InstanceGuard.PausedMessage`. Not persisted — the user's own Start/Stop survives. Decided once at
    startup; restart to resume. Verified across real processes on Linux (held/released/crashed).
  - **Vault:** `VaultService.DefaultRoot` → `<Library>/.cache-preview` for preview. A pinned
    `VaultRoot` is left alone (the copy clears it).
  - **First run of preview:** `StableLibraryCopy` + `CopyFromStableDialog`, offered when the preview
    library is empty, stable has a DB and it hasn't been answered (`StableCopyOffered`). Only while
    stable isn't running (checked on click). Stages a file copy (db + leftover -wal, `sources/`,
    `Covers/`, `ImageCache/`, `playback.json`) into `import-from-stable`, fixes it up with plain SQL
    (drop `VaultRoot`, repoint `Series.PosterPath`/`Manga.CoverPath`, drop Pending/Downloading jobs,
    mark offered), then restarts (`--restarted` makes the new process wait for the old one's mutex).
    `Program` swaps it in before the DB opens; what it replaces goes to `before-import-from-stable-<ts>`.
    Not copied: `vault.key`, `Auth/` (session), logs, caches.
  - **Needs checking on Windows:** badge + banner + copy dialog visually (both layouts, secret mode);
    two flavours side by side (either order) → banner, nothing downloads in the second, stable's
    window isn't surfaced by a preview launch; the copy end-to-end incl. the automatic restart from an
    installed (Velopack) preview; preview toasts — `WindowsNotificationService` still uses the
    `'Sentrychan'` notifier id, which may need the preview's own AUMID once it's packed; Velopack
    preview channel against a real prerelease; that a stable build from before this change is
    detected by the preview (same mutex name, should just work). The reverse (an old stable noticing
    a running preview) can't work until stable carries `InstanceGuard`.
  - **Known limits / follow-ups:** the pause doesn't lift if the other app quits (restart needed);
    no Settings entry to re-offer the copy after "Start fresh"; if stable's DB is from a *newer*
    schema than the preview knows, the copy is used as-is. The app doesn't start on Linux yet (named
    `EventWaitHandle` is Windows-only) — Phase 6.
  - **Cloud container note:** the default .NET download host is blocked here. The SDK was installed by
    extracting the Debian 12 `dotnet-sdk-9.0` debs from packages.microsoft.com into `/root/.dotnet`
    (host, hostfxr, runtime, aspnetcore-runtime, targeting/apphost packs); run built apps with
    `DOTNET_ROOT=/root/.dotnet`.
  - **Next:** Phase 1 (Tidy library).

- 2026-09-29 — Phase 6 (macOS and Linux, plus its website section) added.
- 2026-09-29 — Plan written. Nothing started.
