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

## 5.2.7: the call stack in crash.log

The 5.2.5 crash.log from the reporter showed the process dying on Windows thread-pool threads Glide does not own
(`code=0xC0000002 ... KERNELBASE.dll+0x25369 ours=no start=ntdll.dll`, then `code=0xC0000005 address=0x000000000000000D ... access=execute
target=0x000000000000000D ours=no start=ntdll.dll`): something called through a garbage function pointer (0xD) on a pool thread. The
reporter will not share the `.dmp` files (they carry file names). 5.2.7 puts the call path into crash.log itself, in a form that can be
pasted publicly, and keeps the symbols of every release build so Glide's own frames map to source.

### The stack line (`native/Glide.Native/GlideCrashCapture.cpp`)

Every entry the crashing thread writes (`native_unhandled_exception`, `first_chance_fault`, `first_chance_fault_guarded`,
`pdf_engine_fault_recovered`) has a third line; `native_crash_details` (the reporter thread's line for the same fault) does not repeat it:

```
stack=0x1D149DB0000,Glide.Native.dll+0x7E516,0x7FFB82DD4C0E,...,kernel32.dll+0x2DDA7,ntdll.dll+0xC9C5C scan=Glide.Native.dll+0x7E440,coreclr.dll+0x421F7,... modules=Glide.Native.dll@6B0DD2CB:10D000,coreclr.dll@6ADAEE43:47A000,...
```

- `stack=`: up to 32 frames unwound from the exception's CONTEXT (`RtlLookupFunctionEntry` + `RtlVirtualUnwind` on a copy). An
  instruction pointer without unwind info (a leaf function, or execution at 0xD) is treated as a leaf: its return address is read from
  `[Rsp]`, so a call through a bad pointer shows the bad address first and the CALLER second. The walk stops at a zero instruction
  pointer, a non-increasing Rsp or an Rsp outside the thread's stack (TEB `StackLimit` / `StackBase`). Frames in a module are
  `module+0xOFFSET` (offset from the image base, i.e. an RVA); frames in no module (JIT code, freed memory) are raw `0xADDRESS`.
- `scan=`: up to 16 values in the first 4 KB above the faulting Rsp that point into executable pages of a loaded module (return
  addresses of frames the unwind could not reach, function pointers). Useful when `stack=` breaks off early.
- `modules=`: once per module named in the line, `name@<PE TimeDateStamp>:<SizeOfImage>` (hex): the build of each module. For Windows
  DLLs this is the symbol-server key; for Glide's own it matches `symbols\<version>\modules.txt`.
- Bounded: at most ~2000 characters. Privacy: only module FILE names (no directory) of executable images, offsets and raw addresses;
  no other memory contents, no paths. A file mapped as data or as an image resource (Explorer showing a user's `.exe` icon) is not
  executable and is never named. `CrashCaptureChildProcessTests` asserts that no `\` or `/` and no folder name reaches crash.log.
- Safe on the crashing thread: the line is built in a static buffer under a busy flag (a second fault at the same moment gets
  `stack=busy`); module names come from `VirtualQuery` + `K32GetMappedFileNameW` (system calls: no loader lock, no allocation); every
  read of stack or image memory is inside `__try`.

### Reading a `stack=` line

1. Find the build: the line's `modules=Glide.exe@<timestamp>:<size>` (and `Glide.Native.dll@...`) must equal the line for that binary
   in `symbols\<version>\modules.txt`. Same version but other values means another build of that version: the offsets do not apply.
2. Map the frames with the archived PDBs (no binary and no debugger needed; uses Windows' own `dbghelp.dll`):

   ```
   powershell -NoProfile -File tools\map-crash-stack.ps1 -Version 5.2.7 -Line "stack=... scan=... modules=..."
   powershell -NoProfile -File tools\map-crash-stack.ps1 -Version 5.2.7 -LogFile <copy of crash.log>
   ```

   It prints `function+0xDISPLACEMENT (file:line)` for every `Glide.exe+0x...` / `Glide.Native.dll+0x...` frame (a frame after the
   first is looked up at offset - 1, the call instruction), warns when the line's build differs from `modules.txt`, and prints other
   modules' frames unchanged.
3. Windows frames (`ntdll.dll`, `combase.dll`, `d3d10warp.dll`, `Windows.Data.Pdf.dll`, ...): their `@timestamp:size` is the key of the
   Microsoft symbol server. With WinDbg / cdb (not installed on the developer PC; not tried here): open any dump, `.sympath srv*`
   (plus `symbols\<version>` for Glide's), `.reload /f /i ntdll.dll=0x180000000,<size>` and `ln 0x180000000+<offset>`; the same works
   for Glide.exe (`.reload /f /i Glide.exe=0x140000000,<size>` finds `Glide.pdb` by name in `symbols\<version>`).

### Symbols: kept, never shipped (build.cmd, `tools/archive-symbols.ps1`)

- Release builds of Glide.exe (`Glide.App.csproj` overrides `DebugType none` with `portable` for Release, so NativeAOT links with
  `/DEBUG` and publishes the native `Glide.pdb`) and of Glide.Native.dll (CMake Release: `/Zi /FS`, `/DEBUG /INCREMENTAL:NO`, with
  the existing `/OPT:REF /OPT:ICF`) produce PDBs. `/PDBALTPATH` records the PDB's file name only in each binary's debug directory (the
  build folder holds the user name); `archive-symbols.ps1` fails the build if a binary names its PDB with a folder.
- After the stage is complete, build.cmd runs `tools\archive-symbols.ps1`: it MOVES every `.pdb` out of `.artifacts\stage` into
  `symbols\<version>\` (repo root, git-ignored), copies `Glide.Native.pdb` from the native build, and writes `modules.txt` (each
  binary's PE timestamp, SizeOfImage, file size and PDB GUID / age). No binary is kept there (no runnable Glide.exe stays on disk).
- No `.pdb` can ship: build.cmd fails when a `.pdb` is left in `.artifacts\stage` before the installer step (the portable files are
  the same stage), `installer/Glide.iss` excludes `*.pdb`, and `tools/package-source.ps1` / `tools/release.ps1` skip `symbols/`.
- Release flow: `tools/release.ps1` checks that `symbols\<version>\` holds `Glide.pdb`, `Glide.Native.pdb` and `modules.txt` (a
  missing one stops `-Publish`). Keep that folder (back it up) for as long as the release is in use.
- Size: the binaries only gain a debug-directory entry, which fits in the existing section padding. Measured for 5.2.7 (same source with and without symbols for the DLL; 5.2.6 as installed for the exe): Glide.exe 42,992,640 bytes (5.2.6: 42,992,640), Glide.Native.dll 1,060,352 bytes with and without `/Zi /DEBUG` (5.2.6: 1,053,184; the difference is the stack-line code).

Tests (5.2.7): `CrashCaptureChildProcessTests` - for each of the three faults the entry has a `stack=` line with at least one
`module+0x` frame and `modules=Glide.Native.dll@<timestamp>:<size>`; for the two calls into a bad address the first frame is the raw
address and the first resolved frame, right after it, is the caller in the child's `Glide.Native.dll`; for the CreateThread fault
the first frame is the faulting function in `Glide.Native.dll`; crash.log holds no `\`, no `/` and no temp-folder name.

### Ask the reporter for (5.2.7)

- The `stack=` lines from `%LOCALAPPDATA%\Glide\crash.log` (they hold only program names and offsets, no file names, and can be
  pasted publicly). No dump files are needed.

## 5.2.7: every remaining crash path, the separate decode process and crash-loop protection

### What 5.2.5 showed on the reporter's PC

- `native_unhandled_exception code=0xC0000005 address=0x000000000000000D module=none (not mapped) access=execute ... ours=no start=ntdll.dll`
  and Event 1000 with fault offset `0xd`: a Windows thread-pool thread called through a freed or garbage function pointer / vtable.
- 17 s earlier, `code=0xC0000002` (STATUS_NOT_IMPLEMENTED) raised with `RaiseException` (`KERNELBASE.dll+0x25369`) on another pool thread.
- The journals listed up to 12 PDFs in flight, twice also 12 `.webp` thumbnails. "Thumbnails loaded at once" = 4 did not help.
- It also crashed right after Glide was closed, and again seconds after a restart (the Explorer tab is restored at start-up).

The fault is on a thread Glide does not own, so the code that freed or damaged the object ran earlier, possibly in another component.
5.2.7 closes every path we could find that can leave such an object behind, moves the engines that run other people's code out of
Glide's process (plan B), makes a call through a bad pointer end the process at the call (CFG) and keeps a crash from repeating.
Line numbers are as of 5.2.6.

### The paths and what changed

| # | Path | Finding | Change (5.2.7) | Real risk? |
|---|---|---|---|---|
| 1 | Shutdown ("crashed right after closing") | `Program.cs` returned from `Main` (215-222): the runtime's exit, then every DLL's `DLL_PROCESS_DETACH` (Windows.Data.Pdf, d3d10warp / Direct2D, WIC, the Shell, Media Foundation, codec plug-ins, Glide.Native) while pool threads could still be finishing their work. With Speed Boost (on by default) closing the window does not end the process at all (`MainWindow.Sessions.cs` `EnterSpeedBoostStandby`): PDF / Shell work could keep running in the resident process | `ProcessShutdown.EndProcess` (`Glide.Imaging/ProcessShutdown.cs`, called by `Program.EndUiProcess`): stops new native work (`IsShuttingDown`: PDF renderer, Shell routes), ends the decode process, flushes the traces and the thumbnail cache's queued writes (settings / session / history / placement are already saved by the window's close path), records the clean exit in the decode journal and relaxes crash-loop protection, installs a `crash_during_shutdown` filter (`GlideNoteCleanExitRecorded`, `GlideGuard.cpp`, chained to the crash capture), then `TerminateProcess(self)`: no DLL unload code, no `CoUninitialize`, no `FreeLibrary`. Speed Boost standby ends the decode process | plausible |
| 2 | Third-party WIC codecs in-process | Every WIC decoder in `GlideNative.cpp` (159 probe, 451 bounded, 672 bands, 749 decode-into, 957 box bands, 1091 thumbnails, 1436 metadata copy of a save) used `CreateDecoderFromFilename(path, nullptr, ...)`: every installed codec whose pattern matched was asked and the first that accepted the file was loaded into Glide (camera-raw packs, "all formats" packs, PDF codecs). `GlidePdf.cpp:739` passed `GUID_VendorMicrosoft`, which is only a preference. The save path's export (`GlideEncodeImage2W`) had no guard and decoded its metadata source with no PDF check | `GlideWicCreateDecoder` (`GlideNative.cpp`): Glide picks the decoder: Windows' built-in ones by CLSID (JPEG, PNG, GIF, BMP, TIFF, ICO, JPEG XR, DDS, DNG; sniffed one first), each checked for the Microsoft vendor, `MatchesPattern`, `CreateInstance`, `Initialize`; the viewer's decodes may also use other Microsoft decoders (the HEIF / AVIF, WebP, Raw and JPEG XL Store extensions), never another vendor's. Explorer thumbnails, size probes and band decoders: built-in only. Viewer WIC decodes of formats only a Store codec reads take a `NativeCodecProvider.DecodeGate` slot (`NativeImageDecoder.MayUseStoreCodec`). The PDF stream mode creates `CLSID_WICPngDecoder` directly. `GlideEncodeImage2W` runs under `GLIDE_GUARDED`; its metadata copy refuses a PDF | real |
| 2b | WebP | Explorer tiles and the viewer's first view: Glide's own libwebp (`GlideWebp.cpp`); full frames: Skia; WIC never decodes a WebP (`DecodeImageBoundedW` returns before WIC). But libwebp started its own worker thread (`use_threads = 1`), outside every guard, reading the memory-mapped file: a page that cannot be read (OneDrive placeholder, a share that went away) faulted on that thread and ended Glide | Thumbnails, and files that are not plainly on a local fixed drive (or are offline / recall-on-access placeholders), decode on the calling thread only, which is under the export's guard. Large local files in the viewer keep the threaded decode | plausible |
| 3 | Windows Shell / thumbnail cache | In-process Shell calls for formats Glide decodes itself: the Explorer I/O stage's cache probe for every route except PDF (`ThumbnailPipeline.cs:316`: PNG, GIF, WebP, TIFF, PSD, RAW, HEIC ... up to 4 at once), tab hover previews (`TabPreviewCache.cs:148`), the viewer's cache-only first view (`IImageDecoderBackend.cs:366`), the viewer's last resort with extraction (`:150`, `:214`). `SIIGBF_INCACHEONLY` instantiates no thumbnail handler, but runs Shell namespace, property and cloud-provider code; extraction runs handlers in-process when they opted out of isolation or are `IExtractImage`. `DecodeShellPreviewBoundedW` (`GlideNative.cpp:1182`) had no native PDF check | Every Shell call goes through `NativeImageDecoder.ShellRouteFor`: by default it runs in the decode process; in Glide's process only for formats Glide has no decoder for (`ShellThumbnailHandlers.GlideDecodesItself` = no Explorer thumbnail route: EPS, EMF / WMF, CorelDRAW, DWG ... in the viewer). The cache lookups are shortcuts: they never wait for the decode process to start (it is started in the background, `Prewarm`). Native PDF refusal in `DecodeShellPreviewBoundedW`. Not used anywhere: `SHGetFileInfo`, `ExtractIcon` / `IExtractIcon`, `SHGetImageList`, `IThumbnailCache` / `IExtractImage` / `IThumbnailProvider` called directly, `IPreviewHandler` (tile glyphs are Glide's own drawings). User-initiated only and unchanged: Open with, Properties, the context-menu verbs | real |
| 4 | Windows Runtime async / callbacks | `GlidePdf.cpp` `WaitForOperation` (235-247): a load / stream render that completed or failed without a cancel was released at once, before the operation had called its `Completed` delegate on a pool thread. Checked and safe: `CompletionSignal` reference counting (1 + the operation's), its vtable lives in Glide.Native (never unloaded); `SHCreateMemStream` copies the document; `GlideVideo.cpp` stream / notify objects use atomic counts; Glide has no `RegisterWaitForSingleObject`, `CreateThreadpool*`, timer queues or APCs; managed timers touch managed state only; no managed COM objects handed to Windows | With a handler registered, only the handler confirms the end, for every end state (the same 20 s grace, then leaked and counted as before) | plausible (low) |
| 5 | Video thumbnails / Media Foundation | No video thumbnails exist: video suffixes have no route (`ThumbnailRoutes.RouteFor` = None, tiles keep their glyph). Media Foundation is used only by overlays the user opens (`VideoOverlaySession` awaits the open), `MFShutdown` is never called (`GlideVideo.cpp:42-50`), `~VideoPlayer` shuts the engine down before releasing anything, every call goes through one managed lock | none needed | no |
| 6 | SVG via Direct2D / WARP | `GlideSvg.cpp` (101-105, 186-196) created and destroyed a WARP device, Direct2D factory and device per tile (2 at once), and the start-up warm-up (`SvgTileRenderer.WarmUp`, from `MainWindow.Startup.cs`) did it in every session, also with no SVG in sight: the device churn 5.2.6 removed for PDFs | SVG tiles are drawn by Svg.Skia only (`SvgTileRenderer.Direct2DEnabled` is off unless `GLIDE_SVG_D2D=1`): no native engine, no WARP device, also not at warm-up. Svg.Skia already drew every SVG Direct2D declined, on its 64 MB stack behind `SvgSafety`; path-heavy files take about 200 ms instead of 25 ms per tile | real |
| 7 | Memory-safety hardening | Glide.exe was built without Control Flow Guard (`Glide.App.csproj`; Glide.Native.dll already had `/guard:cf` and `/CETCOMPAT`), so CFG was off for the process and Windows' own indirect calls (the pool callback that jumped to 0xD) were not checked. The heap did not terminate on corruption | `<ControlFlowGuard>Guard</ControlFlowGuard>` (NativeAOT): CFG is on for the whole process, so a call through a bad pointer in Windows' own code fails fast at the call (`0xC0000409`, fast-fail code 10 = `FAST_FAIL_GUARD_ICALL_CHECK_FAILURE`) with the caller on the stack. `ProcessShutdown.ApplyHardening` (first thing in `Main`, every Glide process): `HeapSetInformation(HeapEnableTerminationOnCorruption)` and the image-load policy `NoLowMandatoryLabelImages`. Not set, each breaks something an image viewer loads (reasons in `ProcessShutdown.cs`): ACG (WARP, .NET generate code), Microsoft-signed-only images, strict CFG, extension-point blocking (legacy IMEs), strict handle checks, prefer-System32, remote-image blocking (portable build on a share). CET stays off (5.0.1 decision) | defence |
| 8 | Abandoned native calls / managed buffers | The CALLER's share of a job split over helper threads ran without its own guard: a fault there (an unreadable page of a mapped JPEG / TIFF, a WIC fault) unwound straight to the export's guard and skipped the `join()`, while the helper threads kept running with references into the dead stack frame and kept writing into the destination, which for `GlideDecodeImageIntoW` is the locked Avalonia bitmap the managed side then unlocked and disposed: writes into freed memory and into a reused stack (`GlideNative.cpp` 627-636 / 688-693 / 1034-1038, `GlideJpeg.cpp` 243-252 / 495-498, `GlideTiff.cpp` 952-969 / 1022-1025). Checked and safe: `PdfPageRenderer` (document array allocated, pinned and used on the worker), `ShellPreviewGuard` tickets and late results, `SvgTileRenderer` (synchronous), the scheduler's pooled bytes, `ThumbnailDecode` cache copies, `NativeCodecProvider` (slot scope = native call) | The caller's share runs under `GlideGuardedCall`; the join always runs; then `GlideRethrowCallerFault` re-raises (a private code the guard filter passes through without touching the recorded fault) so the export fails exactly as before; the helper-thread budget is given back first | real (after a recovered fault) |
| 9 | Plan B: the separate decode process | (new) | `DecodeWorkerClient` / `DecodeWorkerHost` / `DecodeWorkerProtocol` (`Glide.Imaging`): Glide.exe started with `--glide-decode-worker <pipe> <parent pid>` (no window, no settings; its crash capture writes to the main crash.log marked `role=helper`, dumps in `crash-dumps\helper`; second review), a per-start named pipe that only the current user can open; both sides check the other end's process id. Requests (engine, path, page, box) are multiplexed; answers carry BGRA pixels or a status. Engines in it: the Windows PDF engine (all PDF work: tiles, page sizes, the viewer, under the same render gate), the Shell (cache lookups, previews), and with protection / the setting On the native thumbnail bridge (TIFF, BMP, JPEG XR, WebP, DDS). A crash: the tile keeps its icon, files in flight are tried again, a file that crashed it alone (or twice) is skipped for the session, restart after 0.5 s doubling to 30 s, stopped for the session after more than 6 crashes in 2 minutes. A hang: past its limit the file is remembered as hanging and the process is ended (nothing leaked, nothing freed under an engine). It ends itself the moment the pipe breaks. Setting: Settings > Performance > "Separate process for PDFs and Windows thumbnails" (`performance.separateProcessDecoding`: Automatic (default) / On / Off). If it cannot be started on a PC at all, Automatic keeps the 5.2.6 in-process routes for engines that did not crash | design |
| 10 | Crash-loop protection | (new) | `DecodeIsolation` (`Glide.Imaging/DecodeIsolation.cs`): when the previous session ended without a clean exit while an engine had work in flight in Glide's process (journal kinds `pdf` / `shell` / `svg`, or the file's thumbnail route: HEIC / AVIF / JPEG XL plug-ins, the WIC / native bridge), that engine is protected for the next 2 clean sessions: moved to the decode process (PDF, Shell, WIC bridge; also with the setting on Automatic), or switched off (codec plug-ins, SVG; or any engine when the decode process is off or unavailable). Evaluated inside `DecodeCrashGuard.Initialize`, before the first decode: a restored Explorer tab waits for it (once, at most 3 s). `engine_protection` / `engine_protection_relaxed` in crash.log, state in `engine-protection.txt`, a non-blocking notice with a Settings link (`MainWindow.DecodeIsolation.cs`) | design |
| 11a | Guards recovering inside Windows | `GlideGuard.cpp` (93-157) recovered access violations and illegal instructions anywhere on a guarded thread, also inside ntdll (the heap manager), kernelbase, combase and in no module: Glide kept running on a damaged heap or COM state until a pool thread called through it later, far from the cause | A fault inside ntdll, kernelbase, kernel32, combase or rpcrt4, or a jump to an address that is not executable code (unmapped, freed, data; review: whoever the caller), is not recovered: the process ends at the fault with the faulting frame in the dump and crash.log (`GlideGuardNotRecoveredCount`). Faults in Glide's own decoders, WIC codecs, in-page errors and inside generated code (WARP's rasteriser: the PDF engine is switched off as in 5.2.6) are still recovered | plausible |
| 11b | Other pool-thread paths | Checked and safe: `FolderWatch.cs` (managed watcher + timer, disposed under a lock), `ThumbnailPipeline` / `ShellPreviewGuard` / `ThumbnailScheduler` timers (managed state only, guarded), no `HICON` / `HBITMAP` double-destroy (one `DeleteObject` of the Shell bitmap; tile glyphs are drawn), no `DllMain`, no native globals with destructors that free shared state (the PDF engine objects are never released, `std::mutex` is trivially destructible), all managed worker threads are background threads | none | no |
| 11c | The crash capture reports once | `GlideCrashCapture.cpp` (~747): the unhandled-exception filter writes its line only once per process, so the surviving `0xC0000002` could use the one report and the fatal `0xD` got only the first-chance line; it also calls the filter that replaced Glide's without checking that its module is still loaded | Fixed in the review round: up to 3 reports per process, a chained filter is called only while its module is loaded (see the review table) | diagnostics |

The `0xC0000002` raised on a pool thread is not Glide's (no Glide code raises it); its component needs the new `stack=` line.

### How a future crash.log or stack line shows which path it was

- `decode_worker_crashed` (crash.log) with the helper's own `native_unhandled_exception v5.2.7 pid=... role=helper activity=... stack=` line in the same file:
  the crash was in the PDF engine, the Shell or a WIC decoder in the decode process, and Glide kept running (paths 2, 3, 9). The
  files in flight are listed. `decode_worker_hung`: an engine never returned for a file. `decode_worker_unavailable`: the process
  could not be started on that PC (antivirus, policy).
- `crash_during_shutdown` followed by the capture's line: a crash after the clean exit was recorded (path 1). No more crashes after a
  close: it was the DLL unload / resident-process path.
- `engine_protection`: which engine was busy when the previous session crashed; `engine_protection_relaxed`: back to normal.
- A Windows Error Reporting dump in `crash-dumps\wer` / Event 1000 with `0xc0000409`: a fail fast. In the dump, fast-fail code 10
  (`FAST_FAIL_GUARD_ICALL_CHECK_FAILURE`) is CFG stopping a call through a bad pointer (path 7): the frame below `ntdll!LdrpDispatchUserCallTarget`
  (or `guard_dispatch_icall`) is the caller that used the dead pointer. `0xc0000374` is heap corruption caught where it happened.
- `first_chance_fault_guarded` then `native_unhandled_exception module=ntdll.dll+...` (or `combase.dll`, or `none`) on a Glide decode
  thread: a fault inside Windows' core that 5.2.6 would have recovered (path 11a); the `stack=` line names the decoder above it.
- Crashes on pool threads in Glide's own process with PDFs or WebP thumbnails in flight, while PDFs already run in the decode process:
  the next start moves the WIC bridge (WebP / TIFF / BMP) there too (path 10), so a repeat points at the remaining in-process engines.

### Which formats still use the Windows Shell or a Store codec

- The Shell, in the decode process: every Explorer tile's Windows-cache shortcut (all formats with a route except PDF), tab hover
  previews, the viewer's cache-only first view of opaque formats, the viewer's last resort.
- The Shell in Glide's own process: only formats Glide has no decoder for (EPS / AI, EMF / WMF / EMZ / WMZ, CDR / CMX, DWG / DXF, SKP,
  PSP, PICT, ANI, IFF ...) in the viewer, when the decode process is off or unavailable; and the user's own Open with / Properties.
- Microsoft's Store codecs (HEIF / AVIF, Raw Image Extension, JPEG XL, WebP extension): only the viewer's WIC fallback after Glide's own
  decoder failed on such a file, under the guard and `NativeCodecProvider.DecodeGate`. Never another vendor's codec, never in thumbnails.

### Binary size and start-up

Measured with this round's `build.cmd fast` (`symbols\5.2.7\modules.txt`; CFG confirmed by `--guard:cf` in the ILC and `/guard:cf`
in the link response files): Glide.exe 44,491,776 bytes (5.2.6: 42,992,640; +1,499,136 bytes, +3.5 %, almost all of it the CFG guard
checks and the function table NativeAOT emits); Glide.Native.dll 1,070,592 bytes (+10,240 over the 5.2.7 stack-line build: the WIC
selection, the shutdown filter, the guarded caller shares); Glide Setup.exe 21,324,293 bytes. Start-up adds one `HeapSetInformation`
and one `SetProcessMitigationPolicy` call (microseconds; no start-up benchmark was run). The decode process starts only when an Explorer
tab prepares thumbnails or the first PDF / Shell request comes, in the background (a second Glide.exe process; its memory was not
measured here); it ends on close, on Speed Boost standby and when the setting is Off. The CFG check on every indirect call has a small
run-time cost that was not measured (no benchmarks this round).

### Tests (5.2.7)

- `DecodeWorkerTests`: the protocol round trip (pixels from a padded native stride, damaged frames refused before allocating, the
  strict switch), the host loop in-process (answers, ends on quit or a broken pipe, refuses a pipe whose server is not its parent), and
  a TEST HOST process (this test assembly through `dotnet exec`, never Glide.exe): requests side by side, a crash costs one file and the
  process comes back after the back-off, files in flight when another file crashed it are retried not blamed, a hang ends the process
  and skips its file, a crash burst disables it, Stop is not a crash, a launcher that never connects makes it unavailable, and a real
  PDF drawn by the Windows PDF engine in the test host.
- `CrashIssue7Round527Tests`: the route matrix, crash-loop protection (engines from journal kinds and routes, the notice, the state file,
  relaxing after two clean sessions), the thumbnail routes' engines, the PDF renderer's decode-process route (answers, retry = engine
  busy, refused, password), no in-process Shell for formats Glide decodes, Microsoft-only WIC selection on real files (a JPEG and a BMP
  get Windows' decoders, a PDF renamed `.png` and junk get none), the shutdown order with a fake terminate (clean journal, no
  "previous session" report, no native work after it), the `crash_during_shutdown` line, and the source rules (CFG, heap termination
  first in `Main`, no `CoUninitialize` / `FreeLibrary` on the exit path, guarded caller shares, libwebp threads, core-module faults not
  recovered, the PDF completion rule, SVG without Direct2D, the setting).
- Updated: `PdfEngineHardeningTests` (the completion rule), `CrashIssue7HardeningTests` (the PNG decoder by CLSID), `NativeEngineLimitsTests`
  (no in-process cache probe without the decode process), `ThumbnailPipelineTests` (a test probe is not the Shell).

Not covered by tests: a real CFG fail fast (needs a NativeAOT Glide.exe), heap-corruption termination, a fault inside ntdll on a guarded
thread, a real third-party WIC codec or Shell extension (none installed here), the decode process as NativeAOT Glide.exe (the tests run
the same loop in a CoreCLR test host), and the notice in the real window.

### Independent review of 5.2.7 and what changed

| # | Finding | Change | Test |
|---|---|---|---|
| 1 | The helper's start held the client lock across process start, the connection (15 s) and the hello (15 s); `Health` (UI thread via `Prewarm`), every tile's Shell route, Stop, standby and exit took the same lock: a blocked or slow helper froze the UI and every lane for up to 30 s, again after every back-off | `DecodeWorkerClient` rewritten: `Health` is a volatile read; one start runs on a background task (state `Starting`) that callers wait for only within their own time limit (`Prewarm` never waits); the connection is raced against the helper's exit (a helper that dies fails at once); every failed start counts toward the burst limit, and three failed starts in a row after a good one disable the helper for the session | `While_a_helper_start_hangs_health_never_blocks...`, `A_helper_that_ends_before_it_connects_fails_at_once...` |
| 2 | Cancelled requests still ran in the helper; deadlines counted from the send (queue time included), so the watchdog could blame an innocent queued file and kill the helper; Shell calls had no client gate | The helper sends `Started` when a request begins; time limits and hang verdicts count from there and only a RUNNING request past its limit is blamed (a crash also strikes only requests that had started). A `Cancel` frame drops a request that has not started (answered `skipped`). The caller's engine slot (PDF render gate; new Shell and thumbnail gates sized like the helper's threads) is kept until the helper answered or was ended. A request still queued after twice its limit is withdrawn as "try again later" | `Time_spent_queued_behind_other_files...`, `Requests_whose_callers_gave_up...`, `A_caller_that_gives_up_keeps_its_engine_slot...` |
| 3 | Stop / standby / exit wrote `Quit` under the write lock before killing; a helper that stopped reading blocked them (the UI thread) | Stop / exit / standby never write and never wait for the writer: they TerminateProcess first. Every write has a time limit; a write that does not finish counts as a hung helper | `A_helper_that_stops_reading_never_hangs_stop...` |
| 4 | The guard still recovered an execute fault at a non-code address when `[rsp]` pointed into Glide.Native (a freed COM object of another DLL called from our code; wrong for tail calls) | A fault at an address that is not committed executable memory is never recovered, whoever the caller; faults inside still-mapped generated code (WARP) stay recoverable | `The_guard_never_recovers_a_fault_inside_windows_core...` (synthetic faults through `GlideGuardDecisionForTests`) |
| 5 | The guarded caller share recorded a C++ exception (`std::bad_alloc`) as a native fault, which gets a file skipped | `GlideCallerShare`: after the join a fault is re-raised as before, a C++ exception is re-thrown as itself and becomes an ordinary failed decode | `The_callers_share_of_a_threaded_decode_always_joins...` (`GlideCallerShareSelfTest`) |
| 6 | The helper's thumbnail bridge used built-in decoders only, unlike the in-process WIC route; TIFF-based camera RAW names (CR2, NEF, ARW, PEF, ORF, RW2, SR2 ...) got the built-in TIFF decoder (the small first-page preview) | The helper's bridge (`GlideDecodeThumbnailPolicyW`) may use Microsoft's Store codecs after the built-in ones; camera RAW names never get a built-in decoder: only Microsoft's Raw Image Extension (viewer, helper), otherwise Glide's own RAW reader | `Camera_raw_files_never_get_the_built_in_tiff_decoder...`, `The_shell_and_the_thumbnail_bridge_run_in_the_helper_process` |
| 7 | Small items | Requests complete through a `TaskCompletionSource` (nothing to dispose); the pixels of an answer are read straight into the caller's locked bitmap (`DecodeWorkerPixelTarget`; one full copy and one large allocation fewer per page); the helper is started with `CreateProcessW` without inheriting any handle, suspended, put into a job object (kill on job close, no WER dialog), then resumed | `A_response_can_be_read_straight_into_a_caller_buffer`, `The_helper_runs_in_a_kill_on_close_job...` |
| 8 | A rebuild of the same version replaced `symbols\<version>` | Every build keeps its own set: `symbols\<version>\<Glide.exe PE timestamp>-<Glide.Native.dll PE timestamp>\` + `latest.txt`; `map-crash-stack.ps1` picks the set whose `modules.txt` matches the line's `modules=`; `release.ps1` checks the newest set | `Every_builds_symbols_are_kept...` (runs both scripts) |
| 9 | The unhandled-exception filter reported once per process, and chained to filters whose module may be unloaded | Up to 3 reports per process (interlocked counter); a chained filter is called only while it is executable code in a loaded image (`VirtualQuery`, no lock, no allocation) | `CrashCaptureChildProcessTests.Up_to_three_unhandled_exceptions...` (child process, kind 4) |

Not done: the real NativeAOT `--glide-decode-worker` path was not run (that would start Glide.exe, even as a renamed copy). Instead the
fast build's NativeAOT publish log was checked: no trimming / AOT warning (IL2xxx / IL3xxx) comes from the new code (`DecodeWorker*`,
`DecodeIsolation`, `ProcessShutdown`, the launcher); the only ones are the existing Avalonia ReflectionBinding, Svg.Custom and ExCSS warnings.
The tests run the same host loop in a CoreCLR test host.

### Second review of 5.2.7

**The clock bug (in shipped 5.2.6).** `GlidePdf.cpp` stored the start of a shared-engine draw as `GetTickCount64() | 1` so that 0 could mean
"idle". On an even tick a stuck check in the same millisecond computed `tick - (tick + 1)`, which wraps to about 2^64, larger than the
10 s stuck limit: `g_engineStuck` latched for the session after a draw of 0 ms, and every later PDF was drawn with a WARP device of its
own (the per-render churn of 5.2.5 that 5.2.6 set out to remove; crash lines still said `pdf_engine=stuck`, but nothing in them showed how
many devices were made). The reviewer reproduced it: 120 quick renders from three callers latched "stuck" in both runs (3-9 shared draws);
with the real tick, 121/121 shared and no latch. So on the reporter's PC with 5.2.6 the shared engine was very likely NOT what drew most of
the PDFs. 5.2.7 keeps the real tick and a separate "drawing" flag, and every time decision in the native code goes through
`GlideTickNow()` / `GlideElapsedMs()` (saturating: `now < since` is 0); the only other tick arithmetic (the load wait in
`WaitForOperation`) uses them too. `GlideSetTestClock` injects a clock for the regression test.

| # | Finding | Change | Test |
|---|---|---|---|
| 1 | The clock bug above; device counts not visible; a hung draw made every following render create a WARP device | Real tick + `g_drawing`; `GlideElapsedMs` everywhere. Devices are counted per route (shared / per-render / fallback / stream) in the crash state (`pdf_devices=` on every native crash line) and in `PdfPageRenderer.DiagnosticState`. A render that finds the shared engine stuck: in the helper it answers "busy" (no device; the supervisor recycles the helper once the hung draw passes its limit, `GlidePdfSetStuckPolicy(1)` from `CommandLineTools`); in Glide's own process at most ONE fallback device exists at a time, others are "busy" | `A_draw_that_began_in_the_same_millisecond_on_an_even_tick_never_marks_the_shared_engine_stuck` (injected even tick; fails on the old code), `A_stuck_shared_engine_makes_the_helper_answer_busy...`, `Every_tick_subtraction_in_the_native_code_goes_through_the_saturating_helper` |
| 2 | The engine thread ignored `GlideCoInitializeMta()`'s result; a PDF worker continued after a failure (RPC_E_CHANGED_MODE on an STA thread) | The engine thread checks it and records `CoGetApartmentType` (outside the MTA it draws nothing; it never exits, so its success is not balanced); a render thread outside the MTA fails the render cleanly (balanced when it initialised); both apartments and the refusals are in `pdf_apartment=` | `A_pdf_render_runs_only_in_the_multithreaded_apartment...` (STA thread refused, MTA thread draws) |
| 3 | The reporter thread read the faulting thread's `EXCEPTION_POINTERS` and could still read them after the bounded wait gave up | The record and context are copied into the reporter's own static storage before the hand-over (no allocation; the chained record and the extended-state flag are dropped); after a timeout the reporter stays busy for good, so the copy is never overwritten | `The_reporter_writes_the_details_from_its_own_copy...` (child kind 5: slow reporter, the original destroyed) |
| 4 | No record of a `0xC0000002` that is later handled | First-chance line `first_chance_not_implemented` with `stack=` / `scan=` / `modules=`, at most 3 per process, allocation- and lock-free, never handles anything | `A_handled_status_not_implemented_leaves_at_most_three...` (child kind 6) |
| 5 | Entries did not say which process wrote them; the helper wrote to `decode-worker\crash.log` | Every entry (native and managed) carries ` pid=<id> started=<UTC> role=ui|helper`; native lines add `activity=<stage>:<route>:<ms>ms` for the faulting thread (stages load / render / shell / decode, routes shared / perrender / stream / fallback) and `busy=` counts of every stage. The helper installs its capture into the main folder with role helper (`GlideSetCrashRole`): one crash.log, dumps in `crash-dumps\helper` | `CrashCaptureChildProcessTests`: identity on kind 1, `role=helper activity=render:shared:<n>ms` on kind 7, no path separator in any line |
| 6a | `PdnDecoderTests.Gzip_wrapped_graph_and_paint_net_2_0_files_decode` failed in full runs | A real bug: a Paint.NET 2.0 file has no header, so the gunzip limit stayed at 1 GiB and the memory check asked for 2 GiB free; under the full run's memory use a 1 KB file was refused. The limit now follows the compressed size (deflate expands at most ~1032:1) | `A_small_paint_net_2_0_file_decodes_when_little_memory_is_free` (1 GiB free; fails on the old code) |
| 6b | `HoverToolTipTests.A_tooltip_open_on_a_search_result_closes...` | A race in the test: setting the search text armed the 140 ms debounce, which could rebuild the list again during the reopen loop and detach the button before the checked rebuild. The test now flushes the pending search (`FlushPendingSearch`) | itself |
| 6c | `InstantTabSwitchTests.Back_from_a_picture_tab...` | The test compared the newest write time of every file under the settings folder, which in tests also holds the thumbnail disk cache; its background tile writes were taken for a reload. The cache folder is excluded (nothing was reloaded) | itself |

None of the three failures was caused by the 5.2.7 isolation code (6a was a latent decoder bug made visible by memory pressure).

### Ask the reporter for (5.2.7)

- `%LOCALAPPDATA%\Glide\crash.log` (the helper process now writes there too, marked `role=helper`); older builds' `decode-worker\crash.log` (the `stack=` lines; no file names in them).
- Whether a notice about a separate process appeared after a crash, and whether Glide still closes (a `decode_worker_crashed` line with
  Glide still open is the expected outcome now).
