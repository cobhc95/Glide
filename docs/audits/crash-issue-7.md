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
