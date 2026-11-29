# RAM audit (5.2.3, read-only)

Follow-up to `ram-audit-5.1.1.md`. That audit's items #1, #2, #3, #5, #6 and part of #10 landed in 5.1.1
(commits 65c1a99, a4044fc, 21a9161, e74a400, cc4f3ce, 6f8bf64). Nothing was changed or benchmarked for this audit.
"Computed" figures come from code constants; "guess" figures are estimates. Measure before acting on a guess.

## What was observed (installed 5.2.2, 2026-11-29)

| | Value |
|---|---|
| Working set / private working set / private bytes | 1,806 MB / 1,709 MB / 2,208 MB |
| Peak working set | 3,225 MB |
| Threads / handles | 52 / 1,705 |
| Uptime | 33 min |
| PC | 61.6 GB RAM (30.5 GB free), 16 logical CPUs: hardware tier HighEnd |
| Profile | Maximum quality (the default): decoded 999 MB, compressed 999 MB, prefetch depth 15, 20 cache items, sibling folders 7 |

Most of this is **native**: Skia bitmaps and `NativeCompressedBuffer` (`NativeMemory.Alloc`). So `GC.ConserveMemory=5`
cannot touch it. The managed heap is not the problem.

## Where the memory is (defaults, 4K monitor, 24 MP JPEGs)

| Holder | Cap today | Worst case | Source |
|---|---|---|---|
| Decoded frames `_prepared`: current full frame + reduced neighbours | 999 MB **and** `NeighbourFrameLimit(15)` = 32 reduced frames | ~945 MB (32 x 26.5 MB + 96 MB full); 1440p ~0.5 GB | `ImageLoadCoordinator.cs:1426-1470`, `FrameMemoryBudget.cs:36` (computed) |
| Compressed file bytes `_compressed` | 20 items / 999 MB | 160-300 MB. It duplicates the Windows file cache (standby list) | `ImageLoadCoordinator.cs:99`, `ImagePerformanceGovernor.cs:141` (file sizes are a guess) |
| Warm image tabs (5) | 64 MB per frame, no byte budget; leased frames sit outside `_preparedBytes` | 165-320 MB | `MainWindow.TabWarmCache.cs:30` (computed) |
| GPU resource cache | `MaxGpuResourceSizeBytes` 512 MB | up to 512 MB on top of the CPU bitmaps | `Program.cs:297` (computed cap) |
| Explorer thumbnail memory LRU | 256 MB with "prepare folder" on; never cleared | 256 MB | `MainWindow.Browser.cs:859`, `ThumbnailMemoryCache.cs` (computed) |
| Thumbnail I/O read-ahead (`ArrayPool.Shared`) | 192 MB reserved; power-of-two rents, kept until gen2 | 250-300 MB | `ThumbnailScheduler.cs:143`, `ThumbnailPipeline.cs:253` (retention is a guess) |
| Tab hover previews | 40 items / 16 MB, enforced | 16 MB | `TabPreviewCache.cs:23` |
| Transient full decodes | 3-6 concurrent speculative decodes | ~200 MB per lane at peak | `ImageLoadCoordinator.cs:834-866` (guess) |
| GIF/WebP animation | 512 MB of frames + whole file in a managed `byte[]` (up to 512 MB) | ~1 GB peak | `GifAnimationPlayer.cs:24,98` (computed) |
| Clipboard copy | full managed DIB + HGLOBAL | 2x the frame | `WindowsClipboard.cs:74` (computed) |

What the code does not do today:
- No cache reacts to memory pressure. `TotalAvailableMemoryBytes / 16` in the governor is total RAM, not free RAM.
- The trim runs only on minimise. It does nothing when the window is deactivated or idle.
- `GC.AddMemoryPressure` is not used, so the GC does not see ~1 GB of native bitmaps.
- There is no in-app memory report. Nothing reads `WorkingSet64` or the per-cache bytes.

## Bug found

**A leased frame is stranded when the presentation fence fails** (`MainWindow.Navigation.cs:404`). The old frame is
retired only `if (safeToRetire)`. A fence timeout (2 s) or a cancellation returns `false`, and there is no else, so the
old frame's lease is never given back. It cannot be evicted: up to 120 MB per occurrence, for the life of the process.
This is probably item #11 of the 5.1.1 audit. Fix: retire on `false` too (later, on the UI thread). Add a test.

## Recommendations: less RAM, same cached speed

Core idea: today the budgets are flat ceilings that fill up because they can. Size each cache from what navigation
really reaches. Give memory back when Glide is idle, or when Windows is short of memory.

| # | Change | Saves (default, 4K) | Speed risk | Effort |
|---|---|---|---|---|
| 1 | **Memory report** in Settings > Diagnostics: working set, private, peak, GC heap, bytes per cache, retired/leased frames, native remainder. Optional diagnostics line every 60 s | 0. It turns every guess here into a number | none | S |
| 2 | **Fix the stranded-lease bug** above | up to 120 MB per occurrence | none | XS |
| 3 | **Direction-weighted window**: ~6-8 frames ahead in the travel direction, 3 behind, instead of 15 + 15. Held-arrow navigation runs 8-12 steps/s against decode throughput ~10x that | ~370 MB (14 x 26.5 MB) | low; fast reverse after a long run re-decodes | S |
| 4 | **Compressed cache 999 MB/20 to ~192 MB/8 on fixed local drives**; keep the larger value for network/removable drives. Stop sibling folders competing for the same slots (2 per side) | 100-250 MB | low on SSD (reading from the OS cache takes a few ms, a decode ~39 ms) | S |
| 5 | **Soft idle/deactivate trim**: after 60 s with no input, or on deactivate + 30 s, keep the current frame and the 2 nearest neighbours; drop the far frames, the compressed bytes and the Explorer memory LRU; compact once; trim the working set | 0.8-1.2 GB while idle | first step after idle re-prepares far neighbours in the background | S |
| 6 | **Memory-aware budgets**: cap decoded at ~12% and compressed at ~3% of physical RAM; shrink to the near window when `CreateMemoryResourceNotification(Low)` fires or GC memory load > 85% | 0 on this PC; large on 8-16 GB PCs | none | M |
| 7 | **Explorer**: memory LRU 256 to ~96 MB when the disk cache is on; folder preparation skips `MemoryCache.Put` for disk-cache hits; private pool (or native memory) for I/O read-ahead, 192 to ~96 MB | 250-450 MB in Explorer sessions | low (check `tools/perf/thumb-folder-time.ps1`, slow disks) | S |
| 8 | **Warm tabs**: one byte budget (~120 MB), count leased frames, shrink Manual-zoom tabs when over | 60-200 MB | a tab evicted by bytes pays one decode | S |
| 9 | **Peak control**: at most 2 concurrent speculative full decodes; GIF frames capped at ~192 MB and the file streamed rather than held in a `byte[]`; clipboard writes straight into the HGLOBAL | 0.5-1.5 GB of peak | slower animated-GIF start for huge files only | S-M |
| 10 | `GC.AddMemoryPressure` / `RemoveMemoryPressure` for native bitmaps, so dead wrappers and retired frames go sooner | 100-300 MB of peak (guess) | slightly more GC CPU: measure p95 navigation | S |
| 11 | GPU cache 512 MB to dynamic: about 2x the current frame, floor 128 MB, ceiling 512 MB (keeps the 100 MP selection case) | up to ~250 MB on shared-memory GPUs | rerun the large-image selection benchmark | S |
| 12 | Asymmetric tiers: neighbours 1-3 at fit size, farther ones at half the fit size, refined on arrival | ~180 MB | medium: a visible refine on long jumps | M (later) |

Estimated combined result at defaults on a 4K monitor (guess, to be confirmed with #1): steady browsing goes from
~1.8 GB to ~0.7-0.9 GB, idle to ~250-400 MB, and the peak drops by about 1 GB. Navigation to the next/previous
image stays a cache hit, because every change keeps the frames navigation actually reaches.

Suggested order: #1 and #2 first (measure, fix the leak), then #3, #4, #5 and #7 (the main savings, all S),
then #9 and #8, then #6, #10 and #11. Leave #12 for later.

Guard rule (unchanged from 5.1.1): a frame kept for presentation stays at least the physical fit box
(`DisplayFrameSufficiency.FitNeeded`, 0.97 tolerance).

## Implemented in 5.2.3

All 12 items landed (uncommitted at the time of writing). Deviations from the table above:
- #3 window: ahead = min(depth, 10), behind = clamp(ceil(depth / 4), 2, 4); 6 each side before a direction is known (first open, a jump);
  depth 1-3 unchanged (`FrameMemoryBudget.PrefetchWindow`).
- #9 GIF: the frame budget stays 512 MB (192 MB would leave long GIFs that animate today static). Only the whole-file managed
  copy was removed (memory-mapped). Clipboard: the extra managed copy is gone, but one converted bitmap is still made.
- #10 `GC.AddMemoryPressure`: not added. Every bitmap path disposes deterministically (lease/retire or `using`), and
  creation and disposal sit in different types, so the pressure could not be paired exactly.
- #7 I/O workers stay at `ioLanes * 2 + 2` (workers stuck in a timed-out read need spares). Read-ahead uses a private
  bounded pool (16 MB arrays, 4 per size class, ~128 MB worst case retained).
- #11 GPU limit = clamp(2 x frame bytes + 64 MB, 128 MB, 512 MB), applied from a custom draw operation in `ImageViewport`.
- #12 tiers: steps 1-3 near (fit size), farther at half the fit box; re-prepared at fit size once within 3 steps; far frames
  never escalate to a full decode. Saves about 200 MB at 4K, depth 15 (computed).

Still to measure on a real desktop (Settings > Diagnostics > Memory report, before and after): steady browsing, idle after 60 s,
and peak, plus `tools/perf` `Glide.PerfBench thumb-pipeline` (warm disk cache) and the 100 MP selection-drag case
(`docs/perf/benchmark-report-5.0.7.md`).
