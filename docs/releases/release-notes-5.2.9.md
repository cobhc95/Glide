# Glide 5.2.9

Released 2026-12-03. Fixes the crash on every start reported for 5.2.7 (GitHub issue #7), adds a safe start so one bad tab can no longer keep Glide from opening, and closes the other crash causes found in a review of the whole code. Settings from 5.2.8 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🐛 Crash on every start (issue #7)

- **Cause:** with **Show full path in title** on, a tab whose path was too long for the tab was shortened by a text-trimming routine of the UI framework that fails for some texts while the window is drawn. An error at that point ends Glide, and because the tab was restored at the next start, Glide closed again each time ("length must be greater than zero" in crash.log).
- **Fix:** Glide now shortens the path itself and no longer uses that routine anywhere.
- **If you are stuck on 5.2.7 or 5.2.8:** install 5.2.9 over it. To start the old version once, open a picture by double-clicking it (that start does not restore the last tabs), or delete `glide.workspace-session.json` in `%LOCALAPPDATA%\Glide`.

## 🛟 Safe start

- When Glide closed while starting twice in a row, the next start opens the Welcome tab instead of the last tabs, skips Overlay mode and the saved Overlay layout, and shows a notice with **Restore tabs**.
- `Glide.exe --safe-start` does the same on request.
- crash.log now also records errors Glide recovered from, so a problem that does not close Glide still leaves a trace to report.

## 🧊 Window frozen on one picture (issue #7, attempt)

The picture that froze Glide is not known, so this is an attempt at the most likely cause, not a confirmed fix.

- A picture that takes very long to decode (a huge scan, a cloud file that has to download, a stalled network or USB drive) could hold both decode slots, so no other picture appeared until it finished; after a restart the restored session started the same decode again. A picture you have left now gives up its slot after 2 seconds, and a second request for the same picture joins the running decode.
- When memory was too low for the full-size picture, Glide retried the full decode without end. It now stops until the view needs more.
- The low-memory clean-up no longer blocks the window, and no longer pushes Glide's memory out of RAM while a Glide window is on screen.
- If it still freezes, please post the picture's pixel size, the PC's RAM and `%LOCALAPPDATA%\Glide\crash.log`.

## 🔒 Other crash causes closed

- Text that shows file names or paths, and Glide's own drawing code, now fall back to a plain result when layout or drawing fails, instead of ending Glide.
- Closing a window while a picture you had left was still being reduced in the background could end Glide.
- Dates outside the range of the regional calendar (for example an unset file date with Windows set to Arabic (Saudi Arabia)) caused an error each time the picture or folder was shown.
- Settings: errors while applying a change, in a file picker, in profiles, or while copying the memory report are caught and reported.
- A damaged session file now loses only the damaged tabs. An unreadable settings file is copied to `glide.settings.json.unreadable-<time>` before defaults are used, instead of being overwritten.
- Explorer thumbnail provider and codecs: a file that shrinks while its thumbnail is read no longer overruns a buffer; a decoder fault no longer reaches Explorer's thumbnail host through Glide's managed code; the provider can no longer be unloaded while its code runs; out-of-memory inside codec callbacks and helper threads fails the decode instead of ending the process.
- An ordinary out-of-memory on a large picture is a failed decode, no longer recorded as a file that crashed Glide. A data folder path near 260 characters no longer ends Glide at start-up.

## Changed

- The file size in the status bar is read in the background and appears a moment after a new picture.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.9-Portable.zip`: portable build (SHA256 `ca9aa09210dab4bb35eae8039adb38f12abe6694563a63cd1d0a43117aecb933`)
- `Glide.Setup.sha256`: checksum of the installer (`e3b3c75e4e3e4cf52cea0b6de49c555f47f975669d2d870df922415b0cdce63d`)
