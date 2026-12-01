# Glide 5.2.7

Released 2026-12-01. A fourth attempt at the Explorer tab crash in GitHub issue #7, fixes for Overlay mode with more than one window, and a clearer crash log. Settings from 5.2.6 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🛡️ Explorer tab crash with many PDFs (issue #7)

5.2.6 did not stop the crash on the reporter's PC, and **it still cannot be reproduced here**, so this is another attempt rather than a confirmed fix. It changes every remaining part of thumbnailing we found that fits the crash report:

- **A mistake in 5.2.6 is fixed.** 5.2.6 was meant to draw every PDF on one shared graphics engine, but a timing error could make the engine think it had hung after the first few PDFs. From then on, every PDF got its own engine again, as in 5.2.5. So 5.2.6's main change may never have taken effect on the reporter's PC.
- **PDFs and Windows thumbnails are made in a separate helper process.** If something inside the Windows PDF engine or another program's thumbnail add-on fails, only that thumbnail is lost and the helper starts again; Glide keeps running. You may see a second Glide.exe in Task Manager while thumbnails are made. **Settings > Performance > Separate process for PDFs and Windows thumbnails** (Automatic, On, Off) controls this.
- **Glide remembers what it was doing when it crashed.** On the next start, that kind of thumbnail stays out of Glide's own process until Glide has closed normally twice, and a small notice says so.
- **Closing Glide ends it cleanly at once**, after saving everything, so nothing can fail while Windows is still finishing work for it.
- **Only Windows' own picture decoders are used inside Glide.** Decoders that other programs install into Windows are no longer loaded. Microsoft's Store extensions (HEIF, AVIF, Raw Image Extension, JPEG XL) still work.
- **SVG thumbnails no longer use a software graphics device per picture.** Very complex SVGs can take a little longer to appear.
- **Several smaller safety fixes** in large JPEG, TIFF and WebP decodes, and Glide.exe is now built with Windows' Control Flow Guard.

**If Glide still closes unexpectedly**, crash.log (in `%LOCALAPPDATA%\Glide`) now says where in Glide's code the crash happened, which process it was in and what it was doing, using only program names and numbers, **never file or folder names**. It is safe to paste into the issue, and that alone should be enough to find the cause, without crash dumps.

## 🪟 Overlay mode with more than one window

- A see-through picture in Overlay mode (a PNG with a transparent background) no longer turns grey when a second picture opens in another window.
- The Overlay's X closes only its own window instead of every Glide window. It still exits Glide when it is the last one.
- Two Overlays no longer flash or keep jumping in front of each other. The one you clicked last stays in front.

## 🐛 Other fixes

- Paint.NET 2.0 files could be refused as "too large" when the PC was short on free memory, even when the file was tiny.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.7-Portable.zip`: portable build (SHA256 `16C24EE70183E3441594552EA18B71D216431D5E072BF8F851E1205A698C2C89`)
- `Glide.Setup.sha256`: checksum of the installer (`1f195cf5467aed01548e821be3c90b7909c6e87458c8bbb4b8507bc7b14ddd09`)
