# GitHub issue #7 "Crashing": Explorer tab ends Glide (5.2.4)

## The report

5.2.2, restored session with an image tab and an Explorer tab. After a couple of hours idle the user switched to the Explorer tab and
Glide closed within seconds; on every start after that, switching to that Explorer tab closed it at once. The folder holds several
picture types, PDFs, other files and four sub-folders. It never reproduced on the development PC, and nothing reached crash.log, which
points at a native fault (a managed exception on any thread is written to crash.log by `Program.cs`).

## Why the developer PC differs

The trigger is one file (or one file plus something installed on that PC): a damaged picture, a PDF, a codec or Shell extension that
hooks into the thumbnail code, a cloud placeholder that cannot be read, or the amount of free memory. A copy of the folder on another
PC brings the file names, not the same codecs, hooks, drive or memory.

The "only pictures and PDFs show" observation is not related: "Explorer tab lists only folders and images" (Settings > Window &
navigation, on by default) hides other file types. Other files only get a glyph (no decoder runs for them), so they cannot crash Glide.

## Every way one file could end the process, and what 5.2.4 does

| # | Cause | Reached from the Explorer tab by | Fix |
|---|---|---|---|
| 1 | `GlideProbeImageW` dereferenced a null frame when WIC accepted a file but reported 0 frames (damaged GIF / ICO / TIFF, wrong extension) | `ExplorerModel.ProbePixelSize` for every picture (tile info, dimension sort, details) | null check; the same check after every other `GetFrame(0)` |
| 2 | No fault handler in `Glide.Native.dll` (built with `/EHsc`, so `catch (...)` does not catch an access violation): any read past a buffer in our decoders, libjpeg-turbo, libwebp, WIC and third-party WIC codecs, Direct2D SVG, the Windows PDF engine, the Shell | every tile | `GlideGuard.h`: SEH around all 20 file-reading exports; the fault is reported to `DecodeCrashGuard`, which skips the file and writes `native_fault_recovered` to crash.log |
| 3 | Memory-mapped input (JPEG, TIFF, WebP): a page that cannot be read (OneDrive files on demand, a share or stick that went away, antivirus) raises `EXCEPTION_IN_PAGE_ERROR` | every JPEG / TIFF / WebP tile | covered by 2, plus `GlideGuardedCall` on the worker threads the TIFF, JPEG and WIC band decoders start |
| 4 | A C++ exception (`std::bad_alloc` in large progressive JPEGs) leaving an `extern "C"` export | JPEG tiles | covered by 2 |
| 5 | 256 KB stack on the thumbnail I/O threads, which call the Windows thumbnail cache (Shell + whatever hooks into it); a stack overflow cannot be caught | every tile not in Glide's disk cache | default 1 MB stack |
| 6 | PDF tiles read and parsed every document twice and any number at once (up to 128 MB per document, plus the engine's own copy) | PDF tiles | one call measures and draws (`GlidePdfRenderPageFit`), at most 256 MB of documents drawn at once |
| 7 | `OutOfMemoryException` on the UI thread was declared fatal | any large allocation on the UI thread | one is recovered and logged; only a burst (more than 5 in 30 s) still ends Glide |
| 8 | Thumbnail I/O timeout callback without a handler (thread-pool exception = process end) | a read longer than 45 s | guarded |
| 9 | Anything no handler can catch (`/GS` and other fail-fast checks, heap corruption, a codec's own threads, a Shell extension that ends the process) | any decode | `DecodeCrashGuard` journal: files being decoded when the process ends become suspects, are decoded alone next time, and are skipped after a second end; crash.log names them (`previous_session_ended_while_decoding`) |

Checked and not a cause (managed audit): tile / folder-preview / tab-preview bitmap lifetime, the 5.2.3 idle trim (it drops pixel
arrays, not bitmaps on screen), corrupt thumbnail disk-cache entries (validated), bitmap size limits, the folder preview service.

## Fuzz run

3,782 files: 62 valid seeds of every decoded format (JPEG baseline / progressive / CMYK, PNG, GIF, WebP, BMP, TIFF strips / tiles /
BigTIFF / pyramids, ICO, PSD, HEIC, AVIF, JXL, JPEG 2000, TGA, PCX, PPM, PDN, SVG, PDF incl. encrypted and huge pages) and their
mutations (0-byte, truncations, zeroed blocks, byte flips, width / height fields set to 0 / 1 / max / 0x7FFFFFFF, TIFF offsets past
the end and looping IFDs, 82 hand-built PDFs, 47 hand-built SVGs), each through `ThumbnailDecode.DecodeToWidth` in a fresh process
(`Glide.PerfBench thumb-one`).

| Result before | Files | After 5.2.4 |
|---|---|---|
| Every raster format (3,100+ files) | no crash, no hang | unchanged |
| SVG: nested `<g>` (1,598+), nested `<svg>` (1,352+), nested `<tspan>` (1,042+), `<use>` chain (748), filter chain (400), pattern painting with itself: stack overflow `0xC00000FD` in Svg.Skia (managed, uncatchable) | 8 | refused by `SvgSafety.Check` (no recursion) or drawn on the 64 MB stack: no crash |
| SVG: 200,000 nested `<g>`, `<use>` doubling at 39 levels: no end | 2 | refused at once |
| PDF: tiling pattern whose resources contain itself: stack overflow inside `Windows.Data.Pdf` | 1 | still ends the process in some runs (the engine's own handlers run out of stack; a 256 KB stack guarantee turns it into a deadlock in other runs, abandoned after 8 s). Covered by the journal: the PDF is skipped after the first end, since the engine was drawing it alone |

Svg.Skia drew the self-referencing gradient / clip / mask / marker / symbol / `<use>` test files before (it stops those cycles
itself); they are now refused too, as one rule for every reference cycle. Only hand-made files have such cycles.

Out of process PDF rendering would contain the PDF engine completely; it is not done in 5.2.4.

## Ask the reporter for

- `%LOCALAPPDATA%\Glide\crash.log` after updating to 5.2.4 (it names a file that was skipped or that was being decoded when Glide ended).
- Event Viewer > Windows Logs > Application, the "Application Error" entry for Glide.exe: exception code and faulting module.

## 5.2.5: the reporter's new evidence and the fixes

### What 5.2.4 showed on the reporter's PC

- Windows Event 1000: `0xc0000005`, faulting module "unknown", fault offset `0x00000241cc42d870`. That is a heap-range address:
  execution jumped into memory that belongs to no module, typical of a call through a freed COM object or into JIT-compiled code
  (WARP, the software Direct3D rasteriser that draws PDF pages and SVG tiles, compiles its shaders into such memory).
- crash.log stayed empty: neither the 5.2.4 SEH guards around the native exports nor the decode journal saw it. So the fault was on
  a thread Glide does not own (a Windows Runtime pool thread, a WARP rasteriser thread, a COM / RPC thread), or after the decode that
  started the work had ended.
- Only Explorer tab + Thumbnails view, a folder of ~43-108 PDFs; List / Details fine; filtering to `.pdf` crashes, `.jpg` does not;
  not one specific file; a big batch of new PDFs at once crashes, small batches do not; CPU spikes right before; it also crashed in
  the background when PDFs were moved back into the folder.
- Installing an older Glide afterwards stopped on a "COM Surrogate" error until the reporter ended the thumbnail cache's
  `dllhost.exe` (it had Glide's Explorer provider loaded from the install folder).

Not reproduced here (thousands of renders on fast hardware with light PDFs). Every plausible cause on this path is fixed by code
reasoning:

| # | Cause | Fix (5.2.5) |
|---|---|---|
| 1 | `GlidePdf.cpp`: a `LoadFromStreamAsync` that outlived 8 s was `Cancel()`ed, then everything it used (the operation, the random-access stream, the memory stream holding the engine's copy of the document, the activation factory) was released at once and the thread left the MTA, while the load kept running on a Windows Runtime pool thread: freed objects used on a thread nobody guards. Also `GetResults` was called on a null operation when the call succeeded without one | `WaitForOperation` keeps polling after `Cancel()` until Completed / Canceled / Error (20 s grace); a load that never ends is leaked on purpose with everything it may touch, and its thread never calls `CoUninitialize`. `GetResults` only after Completed in time |
| 2 | Every native entry point did `CoInitializeEx(MTA)` / `CoUninitialize`; when the last thread left, the MTA was torn down (and in-proc servers could be unloaded) under work the Windows Runtime, WIC or the Shell still ran on their own threads | `GlideCoInitializeMta` (`GlideGuard.h`) calls `CoIncrementMTAUsage` once (resolved from combase at run time, never decremented) before every MTA init in every file; `NativeProcessSupport.Start` (from `Program.cs`) does it at start |
| 3 | The 256 MB PDF byte budget was released in `Run`'s `finally` when the caller gave up, while the native render still ran: renders given up on did not count, so the lanes kept starting new WARP devices next to stuck ones | `NativeWorkGate` (`Glide.Imaging/NativeWorkGate.cs`): 2 renders (3 on 12+ logical processors) and 256 MB, the slot held by the worker thread until the engine returns. Ticket hand-over: pending / claimed / released; the worker claims when its body starts (does nothing if the caller already released), releases after the native call; the caller releases only an unclaimed ticket. `ShellPreviewGuard.TryRun` implements it for every PDF caller (tiles, page-size probes, viewer, prefetch) |
| 4 | Up to 12 decode lanes each took a PDF, most waited for the budget, hit the 8 s lane timeout and were abandoned (their renders kept running, their tiles stayed empty), and the next PDFs took their lanes | `ThumbnailScheduler`: per-engine limits (`ThumbnailEngine` Pdf / Svg / Codec, from `ThumbnailRoutes`); a lane takes another file while an engine is full; decodes that timed out still count until their work ends; the time limit excludes time spent waiting for an engine slot (`NativeWaitClock`, at most 30 s extra). Every tile completes. A job's lane is now released before the job completes |
| 5 | `ProbeWindowsCache` ran the Shell (and every hook in it) on every I/O lane (up to 32) at once, with no time limit | at most 4 probes at once (a miss past that: the lane never waits), a probe over 5 s marks its file as hanging for every Shell route, known-hanging and skipped files are not probed. PDFs are not probed at all: their cached thumbnail comes from whichever PDF handler the PC has, Glide draws them itself and keeps them in its own disk cache, and a batch of new PDFs is not in Windows' cache anyway |
| 6a | SVG via Direct2D created a WARP device per tile on every lane | 2 Direct2D renders at once (`SvgTileRenderer.Direct2DGate`); an SVG that waits over 2 s is drawn by Svg.Skia; a scheduler limit for SVG files. WARP in total: at most 3 PDF + 2 SVG devices |
| 6b | Codec plug-ins (HEIC / AVIF / JPEG XL / JPEG 2000) start one thread per logical processor per decode; 12 lanes made hundreds | `NativeCodecProvider.DecodeGate`: a quarter of the logical processors, 2..4, for every caller; a scheduler limit for codec files |
| 6c | `ShellPreviewGuard` capped only abandoned workers (4); live STA Shell calls were unbounded | `ShellGate`: 4 live calls; a worker keeps its slot until its call returns |
| 6d | TIFF / JPEG / WIC band decoders started up to 8 threads per call (TIFF: outer x inner) on every lane | one process-wide helper-thread budget (`GlideHelperThreads`, 2 x logical processors, 8..64); a call that gets fewer helpers does the rest itself. The CMYK JPEG conversion threads now run under the fault guard too |
| 6e | Video: `MFShutdown` when the last video closed (and around every decoder query) could race Media Foundation's own work-queue threads | Media Foundation stays started for the process. Opening a video is awaited by its overlay (no worker outlives its caller), one engine per overlay the user opens, so no gate |
| 7 | A folder refresh (files moved back in) re-realised tiles; a request whose decode was still running (cancelled, or given up on) decoded the same file again | the scheduler keeps the running decode per file version and width; a new request for it waits and takes a copy of its picture; one for a decode that already timed out ends at once (it would hold a second engine slot) |
| 8 | No evidence of a fault on a thread Glide does not own | `GlideCrashCapture.cpp`: an unhandled-exception filter (chained to the previous one; the GlideGuarded handlers run first; NativeAOT's managed failures bypass it) writes one line to crash.log (`native_unhandled_exception`: code, address, module or "none (heap, executable)", read / write / execute and target, thread id, whether it is Glide's, start module, thread name) and a minidump (Normal + ThreadInfo + UnloadedModules) to `crash-dumps` (3 kept), on a fresh thread, dbghelp loaded beforehand. `DecodeCrashGuard` reports `previous_session_ended_unexpectedly` with no decode in flight and lists the decodes that ended in the session's last 10 s as "recent" (a ring in the journal), without skipping them |
| 9 | Setup (`CloseApplications=yes`) could not close the windowless COM Surrogate holding `Glide.ShellThumbnail.dll` and the codec DLLs: "file in use" | `CloseApplications=force`: Restart Manager closes only processes holding Setup's own files, and the user still sees the list. The provider and the two codec DLLs carry `restartreplace uninsrestartdelete` as the fallback. A versioned DLL name was not chosen: the provider loads `codecs\glidecodecs.dll` and `codecs\glidemanaged.dll` by name and pins their hashes, so all three would have to be versioned together, and old copies would pile up in the install folder |
| 10a | A fault the SEH guard catches inside the PDF engine or Direct2D leaves their locks, threads and JIT-compiled code in an unknown state; the next use can fault on a thread nobody guards | after one caught fault that engine is switched off for the session (`GlidePdfEngineUsable`; SVG falls back to Svg.Skia) |
| 10b | `DecodeCrashGuard.Shutdown` unmapped the journal while decode threads could still write into it (an access violation at exit) | writers are counted; the view is unmapped only when none is writing |
| 10c | `ShellPreviewGuard` did not handle a worker thread that could not start (out of memory) | no picture, the slot is released |

Checked and safe: `SetThreadStackGuarantee` in `GlidePdf.cpp` is only reached on the dedicated worker thread `ShellPreviewGuard`
starts for each render, which ends with the call (never a pool thread). WARP / Direct3D device creation failures and device loss
are `HRESULT`s handled by the existing clean-up path. Bitmaps handed between threads: a late picture is disposed under the job's
lock (`ShellPreviewGuard.Job`), and the scheduler copies a picture for every waiting request before the original is handed out or
disposed. Out-of-memory in native code on threads Glide does not own is bounded by the limits above (at most 5 WARP devices, 2-4
codec decodes, 4 Shell calls, 4 cache probes, one helper-thread budget).

Tests: `NativeEngineLimitsTests` (gate hand-over, abandoned PDF renders keep their slots, live Shell calls capped, cache-probe cap
and time memory, no PDF cache probe, MTA kept alive, helper-thread budget, crash-line address description, dump pruning),
`ThumbnailEngineSchedulingTests` (engine limits with other files flowing and every tile completing, a timed-out PDF keeps its slot,
engine waits not counted against the time limit, a refreshed file decoded once), `DecodeCrashGuardTests` (unexpected end without
a decode, recent decodes listed and never skipped, the 10 s window).

### Ask the reporter for (5.2.5)

- `%LOCALAPPDATA%\Glide\crash.log` (a `native_unhandled_exception` line names the module and the thread) and the newest file in
  `%LOCALAPPDATA%\Glide\crash-dumps`.

## 5.2.6: still crashing in 5.2.5, and what changed

### What 5.2.5 showed

The same signature on the reporter's PC with 5.2.5: Explorer tab, Thumbnails view, a folder of ~43-108 PDFs, a CPU spike, then the
process ends within 1-5 s, also in the background. Event 1000: `0xc0000005`, faulting module "unknown", the fault offset a heap-range
address (the CPU executed memory that belongs to no loaded module). Not one file; it depends on how many PDFs are thumbnailed at
once. List / Details views and a `.jpg` filter are fine. Still not reproducible here.

### The suspects and the change for each

| # | Suspect | Change (5.2.6) | Files |
|---|---|---|---|
| 1 | **WARP device churn.** Every PDF render created and destroyed its own WARP Direct3D 11 device, Direct2D factory / device / context and `IPdfRendererNative`: ~100 times per folder, 2-3 at once. WARP JIT-compiles its rasteriser into heap memory; a device torn down (or `d3d10warp.dll` unloaded and reloaded) while a rasteriser thread or a deferred job still runs that code executes freed heap: exactly "no module, heap address". The leading suspect | One long-lived engine per process (mode `shared`): the WARP device, Direct2D and the renderer are created once, on one dedicated MTA thread ("Glide PDF engine"), and never destroyed (so `d3d10warp.dll` stays loaded). Every page is drawn by that thread, one at a time; document load and page fetch stay on the PDF workers. Same size, quality and white background. A render that finds the engine busy waits at most 4 s in its queue (and 6 s for the whole call, well inside the managed 8 s limit), then reports "engine busy": the file is not remembered as hanging or failed, the worker is not abandoned, and the thumbnail is decoded again the next time it is shown. A draw that runs longer than 10 s marks the engine stuck for the session (`pdf_engine_stuck` in crash.log once, `pdf_engine=stuck` in every crash line): it gets no more work, and every following PDF is drawn with a device of its own on its worker | `native/Glide.Native/GlidePdf.cpp` (`EngineThread`, `DrawOnEngine`, `EngineStuck`, `DrawPage`), `PdfPageRenderer` (`PdfRenderStatus.EngineBusy`, `EngineStuck`), `ThumbnailScheduler` (`ThumbnailRetryLaterException`) |
| 2 | **Release order.** Page and document were released after the renderer and the device they had been drawn with | The draw's own objects (target, staging texture, Direct2D bitmap) are released inside the draw; then the page and the document; only then anything engine-level (mode `perrender`: that render's device; mode `shared`: nothing) | `GlidePdf.cpp` (`cleanup:`) |
| 3 | **A cancelled load released under the engine.** After `Cancel()` a Windows Runtime async object can report `Canceled` while its work still runs; 5.2.5 treated that as the end and released the streams, the document copy and the activation factory | A `Completed` handler is registered on every load (and stream render). After a cancel, only the handler firing confirms the end; otherwise everything the load may touch is leaked on purpose (as a load that never ends) and counted in the stuck-load count. Every leak is counted (5.2.5 missed some), and a rise is written to crash.log (`pdf_load_leaked`) instead of being dropped | `GlidePdf.cpp` (`CompletionSignal`, `WaitForOperation`), `PdfPageRenderer.NoteStuckLoads` |
| 4 | **A recovered engine fault, then more work in a damaged engine.** The SEH guard recovered and switched the engine off, but silently, and renders in flight could still enter it | The guard's filter switches the engine off first (no new render enters it), then writes `pdf_engine_fault_recovered` (faulting module, or the kind of memory + address) to crash.log: one line, no dump and no waiting (an in-process minidump written from inside the filter, while this thread may hold the loader or heap lock, could deadlock a process that is meant to survive). Requests queued for the engine are failed, and a render that loaded its document meanwhile checks again before drawing. The process is not ended (that would turn a survived fault into a crash) | `GlidePdf.cpp` (`PdfFaultFilter`), `GlideCrashCapture.cpp` (`GlideReportRecoveredFault`) |
| 5 | **No evidence of the real crash** (crash.log stayed empty) | First-chance vectored handler (first in the chain) for access violations / illegal instructions / `0xC0000409` executing in no loaded image, and DEP faults: a line once, never handles anything, and a dump only for execution in no module or a DEP fault (almost always fatal); faults a guard recovers are only noted once as `first_chance_fault_guarded`, and faults in Glide.exe's own managed code are ignored (NativeAOT turns them into exceptions). The reporter thread starts at install time (a crash during DLL load / unload holds the loader lock, and a thread created then never ran). The faulting thread writes a short line itself through `NtCreateFile` with a path prepared at install (no allocation, no module lookups: "in no module" is decided with `VirtualQuery`, since `GetModuleHandleExW` can take the loader lock), then the reporter writes the details and the dump. Dumps add full memory info, indirectly referenced memory and unloaded modules (still a few hundred KB). The unhandled-exception filter is put back on top when the Explorer tab makes thumbnails (`unhandled_filter_replaced`, once); the chain keeps both the filter that replaced Glide's (called first; it normally chains back to Glide's, which then returns at once) and the one installed before Glide's (called last), so none is dropped and nothing loops. Every native crash line carries the PDF mode, engine state, stuck-load count, whether a page is being drawn and how many wait | `GlideCrashCapture.cpp`, `NativeProcessSupport.ReassertCrashCapture` |
| 6 | **A fail-fast no handler sees** (`/GS`, CFG, heap corruption, a runtime FailFast) | Setup writes WER LocalDumps for Glide.exe (below) | `installer/Glide.iss` |
| 7 | `DecodeCrashGuard.Shutdown`: `_base = null`, then a plain read of the writer count (store-load reordering: the journal could be unmapped under a writer at exit) | `Interlocked.MemoryBarrier()` between the two (the writers already had their fence) | `src/Glide.Imaging/DecodeCrashGuard.cs` |
| 8 | **A thread per render.** `ShellPreviewGuard` started a new short-lived thread for every PDF render (~100 thread starts and exits, each entering and leaving COM around an engine whose own threads were still working) | PDF renders run on a small set of long-lived MTA workers ("Glide PDF worker", the render limit + 2). An abandoned render keeps its worker until the native call returns; when every worker is busy a render gets a fresh thread, so the pool never deadlocks. Shell (STA) calls keep a thread each | `src/Glide.Imaging/LongLivedWorkerPool.cs`, `ShellPreviewGuard.cs` |
| 9 | **A third-party PDF handler or codec inside Glide** (Adobe, Foxit, PDF-XChange ...), a classic source of exactly this signature | Every path audited (below). Every Shell route refuses PDFs; every WIC entry point refuses PDFs (`NativeImageProbe.TryProbe`, `NativeImageDecoder.NeverToWic` in the bounded / full / direct / thumbnail decodes and the raw benchmark entries); the viewer never falls back to the Shell or WIC for a PDF; the `stream` mode reads the engine's PNG with Microsoft's own WIC decoder only (`GUID_VendorMicrosoft`) | `ShellThumbnailHandlers.ShellAllowed`, `IImageDecoderBackend.cs`, `NativeImageProbe.cs`, `TabPreviewCache.cs`, `ExplorerModel.ProbePixelSize` |
| 10 | **A burst.** ~100 PDFs moved or copied in: a watcher refresh after every short pause, re-queued thumbnails, the whole-folder preparation queuing every PDF, half-written files handed to the engine | The Explorer folder watcher reports at most once a second (`FolderWatchService` minimum interval); with "Prepare thumbnails for the whole folder" PDFs are prefetched only within 2 rows of a prepared tile, each once per listing; a PDF written in the last 2 s waits until it settled and is skipped if it changed meanwhile (the refresh brings the finished file). Running decodes were already coalesced per file version (5.2.5), and finished ones hit the memory / disk cache, so each version is drawn once. PDF pages are drawn at the tile width (box = tile width x 4 tile widths), never at page size | `FolderWatch.cs`, `MainWindow.ExplorerLiveUpdate.cs`, `Explorer/ExplorerPdfBurstPolicy.cs`, `MainWindow.Browser.cs` |
| 11 | Which of these it was | Diagnostic switches for the reporter (below) | `src/Glide.Imaging/PdfEngineOptions.cs` |

### Item 9: every path that could put a PDF handler inside Glide's process

| Path | Reached for a PDF before 5.2.6? | Now |
|---|---|---|
| Explorer tile decode (`ThumbnailDecode` -> `ThumbnailExtendedDecode.DecodePdf`) | Glide's own engine only; on failure / time-out / engine off the tile keeps its glyph | unchanged (pinned by a test) |
| Explorer I/O stage: Windows thumbnail cache (`IShellItemImageFactory`, `SIIGBF_INCACHEONLY`) | no (5.2.5) | no, and the native entry refuses PDFs too |
| Viewer: `DecodeFull` / `DecodePreview` fallbacks after the engine failed | **yes**: Skia, then WIC (a PDF WIC codec installed on the PC loads in-process), then `GlideDecodeShellPreviewW` = `IShellItemImageFactory::GetImage(SIIGBF_THUMBNAILONLY)` with extraction. The thumbnail cache runs a handler inside the calling process when the handler opted out of isolation (`DisableProcessIsolation`), supports only file / item initialisation, or is a legacy `IExtractImage` extractor. An image tab prefetching its neighbours in a PDF folder reaches this in the background | a PDF the engine cannot draw is "can't display"; nothing else is tried |
| Tab hover previews (`TabPreviewCache`, `SIIGBF_INCACHEONLY`) | yes (cache only: reads thumbcache without instantiating a handler, but runs the Shell item code) | PDFs through Glide's own engine (and its disk cache) |
| Explorer tile info / size sort (`ExplorerModel.ProbePixelSize` -> `GlideProbeImageW`, WIC) | **yes**: WIC loads every installed codec whose pattern matches `%PDF` | only the page size Glide's engine already measured; never WIC |
| Viewer size probe when the PDF engine fails (`ImageLoadCoordinator` -> `NativeImageProbe`), frame counts (`ImageFrameProbe`), the start-up preloader (`StartupImagePreloader`) | **yes**: `GlideProbeImageW` -> WIC `CreateDecoderFromFilename` | `NativeImageProbe.TryProbe` returns false for a PDF, for every caller |
| WIC decodes (`GlideDecodeImageW`, `GlideDecodeImageBoundedExW`, `GlideDecodeImageIntoW`, `GlideDecodeThumbnailW`) | through the viewer fallbacks above | each managed entry refuses a PDF (`NativeImageDecoder.NeverToWic`) |
| Folder picture previews | no (`FolderPreview.IsPreviewPicture` excludes PDFs) | unchanged |
| `SHGetFileInfo`, icon extraction, `IExtractIcon` | not used: tile glyphs are Glide's own drawings | unchanged |
| Preview handlers (`IPreviewHandler`), `IThumbnailProvider` called directly, `IExplorerBrowser` | not used in production (the `IExplorerBrowser` host is dormant code without an entry point) | unchanged |
| Right-click menu / Properties (Shell context menu, property sheets) | user-initiated only, not the thumbnail path; can load a PDF shell extension in-process | unchanged (not the crash scenario) |
| Glide's own Explorer provider for `.pdf` | never registered (`WindowsFileAssociationRegistration.NeverClaimed`) | unchanged |

`NativeImageDecoder.TryDecodeShellPreview`, `TryDecodeShellCachedBounded` and `TryDecodeShellCachedBoundedGuarded` all start with
`ShellThumbnailHandlers.ShellAllowed(path)` (false for `.pdf`), so a future caller cannot reintroduce the path by accident. User-visible
change: a PDF that the Windows PDF engine cannot draw (or with `GLIDE_PDF_MODE=off`) is "can't display" in the viewer instead of the
Shell's picture.

### WER LocalDumps (item 6): HKLM, and why

Windows Error Reporting reads `LocalDumps` from `HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps`. Microsoft
documents no per-user `LocalDumps` key (other WER values such as `DontShowUI` exist per user, `LocalDumps` does not), so a HKCU key
cannot be relied on. Setup runs elevated (`PrivilegesRequired=admin`), so it writes `HKLM\...\LocalDumps\Glide.exe`: `DumpFolder`
(REG_EXPAND_SZ) = `%LOCALAPPDATA%\Glide\crash-dumps\wer`, `DumpCount` = 3, `DumpType` = 1 (minidump), removed on uninstall
(`uninsdeletekey`). WerFault expands `%LOCALAPPDATA%` for the user whose Glide crashed, so each user gets dumps in their own folder.
WER writes `Glide.exe.<pid>.dmp` into its own `wer` sub-folder and keeps 3 there (its `DumpCount` counts every dump in that folder);
Glide's own capture writes `glide-<time>-<pid>.dmp` into `crash-dumps` and prunes only `glide-*.dmp` (3 kept), so the two never
delete each other's dumps.
This covers what no in-process handler can see (fail-fast, CFG, heap corruption).

### Diagnostic switches for the reporter (item 11)

Read once at start from the environment. When set they are written to crash.log (`pdf_diagnostic_switches`) and the startup trace,
and every native crash line names the mode (`pdf_mode=...`). Run the command in a Command Prompt, then close Glide completely (also
from the notification area) and start it again: `setx` only affects programs started afterwards.

| Switch | Effect | Command |
|---|---|---|
| `GLIDE_PDF_MODE=shared` | the default: one long-lived engine, pages drawn one at a time | `setx GLIDE_PDF_MODE shared` |
| `GLIDE_PDF_MODE=perrender` | the 5.2.5 behaviour (a WARP device per render, drawn on the worker) with the fixed release order | `setx GLIDE_PDF_MODE perrender` |
| `GLIDE_PDF_MODE=stream` | `PdfPage.RenderToStreamAsync`: the engine draws a PNG with its own rasteriser; Glide creates no Direct3D device | `setx GLIDE_PDF_MODE stream` |
| `GLIDE_PDF_MODE=off` | no PDF rendering at all: tiles keep the PDF glyph, the viewer shows "can't display" | `setx GLIDE_PDF_MODE off` |
| numbers | `0` = shared, `1` = perrender, `2` = stream, `3` = off (the native mode numbers; `0` is never "off") | `setx GLIDE_PDF_MODE 1` |
| `GLIDE_PDF_MAX=1` (or 2, 3) | PDF renders at once (default 2, or 3 with 12+ logical processors); anything else is ignored | `setx GLIDE_PDF_MAX 1` |
| back to the defaults | removes both | `reg delete HKCU\Environment /v GLIDE_PDF_MODE /f` and `reg delete HKCU\Environment /v GLIDE_PDF_MAX /f` |

### How to tell from the reporter's logs which suspect it was

- **No crash any more in the default `shared` mode**: it was the WARP device churn (1), the release order (2) or the per-render threads
  (8). `perrender` brings the churn back with the new order and the workers: a crash there and none in `shared` points at 1.
- **`pdf_load_leaked`** lines: the engine did not confirm that cancelled loads ended (3); those documents are kept alive now.
- **`pdf_engine_fault_recovered`** with `module=d3d10warp.dll+...` or `region=none (heap, executable)`: a fault inside WARP or its JIT code on
  Glide's engine thread, survived (4). `module=Windows.Data.Pdf.dll+...`: the PDF engine itself.
- **`first_chance_fault`** (`region=none (heap, executable)` / `none (not mapped)`) followed by `native_crash_details`: the crash itself,
  caught at first chance, with the thread (`start=d3d10warp.dll`: a WARP rasteriser thread; `start=combase.dll` / `ntdll.dll`: a Windows
  Runtime or COM pool thread) and the PDF state at that moment (`pdf_drawing=120ms`, `pdf_queued=2`). The handler runs before anyone
  else's: if Glide went on running after such a line (later lines in the same session), the component that faulted handled it itself
  (some graphics drivers probe memory that way) and it was not the crash. `first_chance_fault_guarded` alone is not a crash (a guard
  recovered it).
- **Crashing in `shared` but not in `stream`**: Glide's own Direct3D / Direct2D use of WARP (1, 2). **Crashing in `stream` too**: the
  PDF engine itself. **Not with `off`** but with every other mode: a document or the number at once (try `GLIDE_PDF_MAX=1`).
- **Still crashing with `off`**: not the PDF engine. Look for `unhandled_filter_replaced` (a component replaced Glide's filter) and a
  `Glide.exe.<pid>.dmp` from WER in `crash-dumps\wer` (a fail-fast no handler sees).
- **`pdf_engine_stuck`**: a draw hung for more than 10 s; the engine got no more work and the following PDFs were drawn with their own
  devices. A crash after that line points at the hung draw's document or WARP itself.

Tests (5.2.6): `PdfEngineHardeningTests` (one engine reused across renders and `d3d10warp.dll` loaded throughout, renders on the
long-lived workers, a busy pool hands the job back, `perrender` / `stream` draw the same page as `shared`, `off` draws nothing and never
reaches the Shell, the cancel-leak rule, the release order, an engine fault switched off first and never ending the process, the vectored
handler / reporter / dump flags, no PDF route to the Shell or WIC), `CrashCaptureChildProcessTests` (a CHILD process - this test assembly
through `dotnet exec`, never Glide.exe - faults on a CreateThread thread, by calling into released memory from managed code, and by
jumping into a non-executable page; each leaves a crash.log line and a dump, then the child ends itself with `TerminateProcess` (exit
code 0x7E57) so Windows Error Reporting never sees a crash: no report and no Application Error event per run), `CrashIssue7HardeningTests`
(switch parsing incl. the numbers, watcher burst coalescing, PDF near-viewport prefetch, a PDF still being written, a busy engine not
remembered as a failed thumbnail, no PDF into WIC, the journal fence, Setup's LocalDumps key). `PdfEngineHardeningTests` also holds the
engine with a fake slow draw: a queued render reports "busy" quickly and is not remembered as hanging, and past the stuck limit the next
PDF is drawn with its own device.

Not covered by tests: the child process is CoreCLR while Glide.exe is NativeAOT (the same native capture; the runtimes end the process
differently afterwards: CoreCLR fail-fasts on the managed-caller faults, which only the vectored handler sees); a real WARP fault and a
load that never confirms its end cannot be produced on demand (those rules are pinned on the source); WER LocalDumps is checked in the
installer script, not by installing.

### Ask the reporter for (5.2.6)

- `%LOCALAPPDATA%\Glide\crash.log`, every `glide-*.dmp` in `%LOCALAPPDATA%\Glide\crash-dumps` and every `Glide.exe.*.dmp` in
  `%LOCALAPPDATA%\Glide\crash-dumps\wer` (Windows' own dumps, also of a crash no handler inside Glide could see).
- If it still crashes: the same folder with `setx GLIDE_PDF_MODE perrender`, then `stream`, then `off` (restart Glide after each), and
  which of them crash.
