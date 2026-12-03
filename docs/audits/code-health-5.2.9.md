# Code health audit, 5.2.9 (2026-12-03)

Read-only audit of size, complexity, architecture and hygiene, made on the 5.2.9 working tree after the crash review
(`crash-issue-7.md`, CHANGELOG 5.2.9). Nothing in this document has been changed in the code yet: it is the evidence and
the proposed order of work. Counts come from regex / brace-matching scripts and are approximate (about ±5%).
Earlier audits: `audit-coupling.md`, `audit-code-hygiene.md` (both 2026-11-18, 5.0.8).

## 1. Headline findings

1. **`MainWindow` grows faster than it is split.** Since the coupling audit (2026-11-18):

   | | 2026-11-18 | 5.2.9 |
   |---|---:|---:|
   | MainWindow non-blank lines | 15,137 | 20,354 (+34%) |
   | MainWindow partial files | 33 | 49 |
   | Fields / methods | – | 425 / 985 |
   | Direct `_settings` reads | 315 | 380 |
   | `GlideSettingsState` properties | 308 | 371 |
   | Distinct `*ForTests` hooks in production | 42 | 94 |

   Every feature since then (PDF pages, folder previews, Overlay mode, delayed delete, decode isolation, safe start)
   arrived as a new partial. Without a guard rail any extraction plan is outrun by new features.
2. **Project layering is mostly sound.** Glide.Core has no Avalonia and no App reference (pinned by a test). Known
   leaks: Glide.Imaging uses Avalonia in 12 of 74 files, ThumbnailCodecs links 18 Imaging/Core source files, and the
   `Core.Commands` <-> `Core.Settings` namespace cycle remains.
3. **The real coupling is inside Glide.App** (about 63k lines): its 10 folders form 20 mutually dependent pairs, the
   whole project has 8 interfaces, and `Services/` (50 files) is a grab bag (22 of its files use Avalonia controls).
4. **Tests freeze the structure.** About 50 test files read production source text (roughly 580-690 text assertions),
   56 use reflection on private names (about 600 lookups through 65 copy-pasted helpers), and 166 of 258 "Core" test
   files depend on Glide.App. A pure refactor fails tests at run time, not at compile time.
5. **Six settings can be changed by the user but nothing reads them** (section 5).
6. **Mixed line endings with no `.gitattributes`** (544 LF, 193 CRLF, 5 mixed C#/C++ files), and two source files hold
   a raw NUL byte, so git treats them as binary and hides their diffs.

## 2. Size

| Kind | Files | Lines |
|---|---:|---:|
| C# production (`src/`) | 428 | 104,903 |
| C# tests | 307 | 71,093 (2,794 tests) |
| C++ first-party (`native/`, not third_party) | 25 | 14,588 |
| XAML | 6 | 2,125 |

| Project | Lines | Notes |
|---|---:|---|
| Glide.App | 63,224 | MainWindow 21,935 in 49 files; SettingsWindow 6,791 in 15 files |
| Glide.Imaging | 26,495 | |
| Glide.Core | 15,592 | |
| Glide.Native / ShellThumbnail / Codecs | 8,955 / 4,206 / 1,331 | |

Production C#: median file 127 lines; 50 files have 500+ lines, 19 have 1,000+. Largest files:
`SettingsWindow.axaml.cs` 3,103 · `ThumbnailCore.cpp` 2,925 · `GlideNative.cpp` 2,173 · `BuiltInRasterDecoder.cs` 2,153 ·
`ImageViewport.cs` 2,103 · `WindowInWindowOverlayManager.cs` 2,100 · `ImageLoadCoordinator.cs` 2,027 ·
`MainWindow.Navigation.cs` 1,969 · `MainWindow.Tabs.cs` 1,963 · `MainWindow.Commands.cs` 1,549 · `MainWindow.Browser.cs` 1,491.

`docs/ARCHITECTURE.md` still says "MainWindow (32 partials), SettingsWindow (14 partials)": it is 49 and 15.

## 3. Complexity

C#: 6,971 members; 255 have 50+ lines, 60 have 100+, 10 have 200+; 148 have 20+ branch points, 31 have 40+.
C++: 618 functions; 57 have 50+ lines, 21 have 100+; 58 have 20+ branch points.

| Lines | Branches | Method |
|---:|---:|---|
| 719 | 135 | `MainWindow` constructor (`MainWindow.axaml.cs:262`): about 70 event subscriptions, four large inline lambdas (Closed, Activated, Closing, Opened) |
| 323 | 97 | `ImageViewport.OnPressed` |
| 295 | 112 | `GlideIconView.DrawIcon` |
| 284 | 105 | `ImageLoadCoordinator.LoadForegroundAsync` (six load paths in one method) |
| 262 | 60 | `SettingsStore.MigrateFromJson` |
| 256 | 54 | `Program.Main` |
| 242 | 37 | `MainWindow.PopulateExplorerTile` |
| 233 | 80 | `MainWindow.PresentCurrentAsync` |
| 233 | 128 | `GlideJpegDcOnly` (C++) |
| 193 | 59 | `GlidePdfRenderPageUnguarded` (C++) |
| 192 | 46 | `WindowsBrowserFrameController.WindowProc` (nesting depth 5) |

Parameters: 85 C# methods take more than 6 (worst: `SlideshowSessionController` constructor 23,
`WholeAppOverlayResizeSession` constructor 19, `PrintAcceptance.PrintToFileAsync` 17); 38 take 3 or more bools
(`StatusChromePolicy.CollapsedLook` 8 of 8).

### Hot spots (commits x branch points; history covers 2026-11-18 onward, 213 commits)

| # | File | Commits | Lines | Smallest safe step | Risk |
|---|---|---:|---:|---|---|
| 1 | `Settings/SettingsWindow.axaml.cs` | 38 | 3,103 | Move search (about 675 lines) and pickers / import-export into partials; keep `BuildSettingControlMap`, `LoadControls`, `ReadControls` here (the three audits parse them) | low |
| 2 | `MainWindow.Navigation.cs` | 32 | 1,969 | Move surface switching (about 335 lines) and the notice UI into partials | low (logic extraction: high) |
| 3 | `MainWindow.Browser.cs` | 28 | 1,491 | Tile construction (about 370 lines) into an `ExplorerTileFactory` | medium |
| 4 | `MainWindow.Tabs.cs` | 23 | 1,963 | Tear-off (about 765 lines) and Home recent list into partials; Win32 helpers to `Platform/` | low |
| 5 | `native/Glide.Native/GlideNative.cpp` | 11 | 2,173 | Split into WIC decode, WIC encode, cursor files; export names unchanged | low |
| 6 | `MainWindow.Overlays.cs` | 28 | 1,307 | `WholeAppOverlayResizeSession` to its own file, 19 parameters into one record | medium |
| 7 | `MainWindow.Commands.cs` | 19 | 1,549 | Save / export / copy and print into partials; the dispatcher stays (audit reads it) | low |
| 8 | `Imaging/ImageLoadCoordinator.cs` | 14 | 2,027 | `ForegroundDecodeGate` and `NativeCompressedBuffer` to own files; then split `LoadForegroundAsync` into named steps | low / medium |
| 9 | `MainWindow.axaml.cs` | 33 | 982 | Name the four big lambdas and group the wiring, same file | low (test churn medium) |
| 10 | `Imaging/IImageDecoderBackend.cs` | 14 | 1,241 | One type per file (it holds an interface and two classes) | low |
| 11 | `Controls/WindowInWindowOverlayManager.cs` | 8 | 2,100 | Animation and collision (about 370 lines) into a partial, later an `OverlayAnimator` | medium |
| 12 | `Settings/SettingsStore.cs` | 22 | 1,064 | Launch-policy cache and migrations into their own files | low |
| 13 | `Controls/ImageViewport.cs` | 9 | 2,103 | Pointer handlers (about 680 lines) into a partial | low |
| 14 | `native/Glide.Native/GlideJpeg.cpp` | 10 | 769 | Shared EXIF / MPF marker parsing with `ThumbnailCore.cpp` | medium |
| 15 | `native/Glide.ShellThumbnail/ThumbnailCore.cpp` | 3 | 2,925 | Split into WIC, raster decoders, vector files | low |

Seven of the 14 most-changed files are the "add a setting" checklist of `AGENTS.md`: that recipe is the churn.
Moving code out of a file breaks the source-text tests that read that file by name (worst: `MainWindow.axaml.cs`, read
by 20 test files; `WindowInWindowOverlayManager.cs`, 16; `MainWindow.Overlays.cs`, 5 files with about 106 assertions).

## 4. Architecture

### MainWindow field sharing

360 `_` fields plus 119 named XAML controls. 200 fields are used by one partial, 97 by 2-3, 48 by 4-7, 15 by 8 or more
(`_settings` 35 partials, `_diagnostics` 33, `_workspace` 28, `_wholeAppOverlayMode` 20, `_currentPath` 13).
Two hidden shared models stand out: the presented picture's facts (about 13 `_current*` fields) and the window mode
(Overlay / fullscreen / slideshow / tab drag plus the normal-placement trio).

### Natural components (fields used only inside the group / shared with others)

| Component | Lines | Inside / shared | Order |
|---|---:|---:|---|
| Text overlay drag and placement | 550 | 14 / 3 | 1 (pilot) |
| Delete and undo | 353 | 4 / 7 | 2 |
| Idle and memory trim | 235 | 8 / several | 3 |
| Fullscreen and slideshow | 768 | 9 / 18 | 4 |
| Status bar presenter | 1,809 | 29 / 32 | 5 |
| Explorer tab (10 partials) | 3,794 | 55 / 35 | 6 (biggest win) |
| Overlay mode | 1,307 | 15 / 28 | 7 |
| Tab strip and tear-off | 2,551 | 19 / 29 | 8 |
| Navigation and presentation | 2,765 | 15 / 79 | stays in the window |

### Cross-cutting

- **Threading:** the decode side has owned, gated schedulers; the UI side is ad hoc (107 `Task.Run`, 123
  `Dispatcher.UIThread.Post`, 60 `DispatcherTimer`, 65-77 `async void`, 32 sync-over-async).
- **Cancellation:** 13 `CancellationTokenSource` fields in MainWindow, each replaced by hand; a small
  `CancellationSlot` type would remove a class of races.
- **Bitmap ownership:** leases in `ImageLoadCoordinator` plus five separate retirement paths in the UI; works and is
  tested, but the contract is spread over six places.
- **Logging:** 17 mechanisms (StartupTrace, UiTrace, LiveDiagnosticTrace, DiagnosticEventLog, GlidePerformanceTrace,
  RecoveredErrorLog, DecodeCrashGuard, the `Program.cs` fatal handler, native crash capture, StartupHealth,
  ThumbnailTrace, OverlayNavigationTrace, ...); three writers of `crash.log`. Unify the front door, not the engines.
- **Interop:** 222 P/Invoke declarations in 42 files; 31 Win32 functions are declared 2-5 times; `"Glide.Native"` is
  written 62 times.
- **Environment switches:** 20 `GLIDE_*` names read in 17 files with no central list; 7 are documented nowhere.
- **Static state:** about 115-280 mutable statics (depending on how they are counted); seven xUnit collections exist
  only to serialise tests around them.
- **Error handling:** 415 of 1,183 catch blocks are empty or comment-only; 30 in `src` are silent with no reason.

### What the 2026-11-18 audits recommended

Done: one window registry and one settings writer, owner routing of settings effects, schema in Core, status model and
policy, gesture resolver, tab-strip policy. Not done: splitting App tests out of Core tests, `ExplorerController` /
`IExplorerHost` (static `ExplorerHost` remains), app services object, SettingsWindow pages, retiring source-text tests.
Partly: option slices (five exist; direct reads went back up).

## 5. Hygiene

| Item | Count | Examples |
|---|---:|---|
| Members never referenced | about 36 | `MainWindow.Pickers.cs` `OpenClicked`, `OpenFolderClicked`; `MainWindow.TitleSettings.cs` `AlwaysOnTopClicked`; `MainWindow.Navigation.cs` `RequestFullDetailIfZoomNeedsIt`; five slice properties in `SettingsOptionSlices.cs` |
| **Settings shown in Settings that nothing reads** | 6 | `view.upscaleSmallImages`, `view.subpixelRendering`, `view.showLoadingIndicator`, `window.centerOnDisplay`, `tabs.showBackButton`, `tabs.showForwardButton` |
| Saved settings with no reader and no UI | 4 | `ShowHomeTips`, `WelcomeRecentPosition`, `NavigateToFolderBehavior`, `BatchRenameHistory` |
| Test seams no test uses | 4 | `ExplorerDoubleClickTimeForTests`, `CapturedViewMemoryForTests`, `ShrinkLeftFrameWithoutDelayForTests`, `TotalBytesOverrideForTests` |
| Duplicate `using Glide.Core.Settings;` (already a global using) | 18 files | |
| Stale tools | 5 | `tools/run.cmd`, `benchmark-glide.ps1`, `benchmark-existing-instance.ps1`, `count-settings-reads.py`, `tools/bench-507/` |
| Stale docs | 4 | partial counts in `ARCHITECTURE.md`; `ACTIONS-AND-HOTKEYS.md` (`TitleBarButtonCatalog` path, `GlideCommand.SharpenView` example) |
| Clone groups (8-line windows) | 15 src / 6 native / 45 tests | WARP device creation in `GlideSvg.cpp` and `ThumbnailCore.cpp`; the two customizer windows; PSD PackBits twice; `EnsureAppStyles` in 7 test classes |
| Hex colour literals in C# | 199 distinct | belong in theme resources |
| Lines over 160 characters | 2,837 in 413 files | |
| Raw NUL bytes in source | 2 | `Imaging/RawPreviewDecoder.cs:368`, `Imaging/TextureDecoders.cs:95` |
| History in comments (version numbers, issue numbers, "now / used to") | 1,738 of 20,131 comment lines | |
| Test files named after a release or test round | 28 files, 305 tests | `Release503Tests`, `CrashIssue7Round527Tests`, `VertigoRound4Tests` |
| Fixed `Task.Delay` then assert in tests | 38 | |
| Tracked scratch | `5.1 Screenshots/` (52 PNGs, 10 MB) | referenced nowhere |
| Public types in Glide.App (an exe) | 171 | could be internal |

Warnings are invisible day to day: `quick-check.ps1` builds errors-only and `build-output.txt` holds no warning lines.
`EnforceCodeStyleInBuild` enforces almost nothing because `.editorconfig` defines no IDE rules.

**Known test failures at the time of the audit**
- `Glide.Explorer.Tests.HoverToolTipTests.A_tooltip_open_on_a_search_result_closes_when_the_results_are_replaced_or_hidden`
  fails on the 5.2.8 commit too (no "Open" button in the search results it expects).
- `Release503Tests.Switching_tab_orientation_relays_the_tabs_out_like_a_fresh_layout` is order-dependent: tab widths
  depend on how many layout passes ran before `UpdateTabOverflowButtons` (posted at Render priority). Settle until the
  widths stop changing.

**Proposed comment rule:** a comment says why the code is as it is, in the present tense. An issue number is allowed
once next to a safety guard. Release numbers, round labels and "now / used to" belong in CHANGELOG and commits.

## 6. Roadmap

Each stage ships on its own. Line counts are estimates.

| Stage | Scope | Risk | Verify |
|---|---|---|---|
| **S0 Guard rails** | Ratchet tests: MainWindow lines and partial count, direct `_settings` reads, test reflection / source reads, P/Invoke location, Avalonia files in Imaging, `GLIDE_*` reads. `AGENTS.md`: a new feature is a class under `Features/`, not a new MainWindow partial. Fix `ARCHITECTURE.md`. | none | quick-check |
| **S0b Mechanical hygiene** | `.gitattributes` + renormalise, NUL bytes, BOMs, duplicate usings, Area traits on new tests, doc drift, remove `5.1 Screenshots/` | none | build |
| **S1 Test seams** | Typed `MainWindow.TestView` / `SettingsWindow.TestView` replacing the 65 reflection helpers; sort source-text tests into contracts / rules / pins; split `Glide.App.Tests` from an App-free `Glide.Core.Tests` | low (tests only) | same pass count |
| **S2 Cross-cutting tidy** | One `NativeMethods` class per DLL, `GlideEnvironment` table, one log front door and one managed `crash.log` writer, `CancellationSlot` | low-medium | Decode / Startup / Overlay areas |
| **S3 Shared models and slices** | `PresentedImage`, `WindowMode`, `WindowPlacementTracker`; option slices for Tabs, Appearance, Performance, Gestures | medium | first-frame benchmark |
| **S4 Pilot extractions** | Text overlay, delete / undo, idle trim (about 1,100 lines out) | low | their test areas |
| **S5 Slideshow and status bar** | about 2,500 lines out | medium | `Fullscreen*`, `StatusBar*` |
| **S6 Explorer controller** | 10 partials, about 3,500 lines out; instance `IExplorerHost` | medium | Glide.Explorer.Tests |
| **S7 Overlay mode and tab strip** | about 3,500 lines out | medium-high | `Overlay*`, `Tab*` |
| **S8 SettingsWindow editors** | Gestures and Hotkeys as controls; audits read several XAML files | low-medium | the three audits |
| **S9 Native tidy** | `native/common/` header, split `GlideNative.cpp`, C++ vs C# compact-decoder parity test, `/W4` everywhere | low-medium | native build, `ShellThumbnailProvider*` |

Realistic end state after S7: MainWindow at about 9-10k lines (navigation, sessions, start-up, commands, chrome), about
half of today. It does not get under 3k.

### Decisions the owner has to make

1. The six settings nothing reads: implement or remove (with a migration).
2. "Browser" vs "Explorer" naming for the Explorer tab (the session JSON uses `BrowserNavigation`).
3. Whether to sweep history comments (1,738 lines) under the rule above.
4. Renaming the 28 release-named test files.
5. `TextBlock` (139 sites) vs `SafeTextBlock` (11): where the safe one is required.

### Not worth doing

- Rewriting navigation / presentation into a UI-free session object (the hub: 79 shared fields, latency-critical).
- Glide.Imaging without Avalonia, or a managed-codecs project replacing the 18 linked files.
- A DI container, or converting every static.
- One logging framework (the native crash path must stay allocation-free).
- Merging the C++ and C# compact decoders (the shell DLL must not load .NET inside Explorer).
- A broad sweep of all catch-alls or all `async void`: fix them as code moves.
- Folder renames on their own.
