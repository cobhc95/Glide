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
