# Glide 5.2.4

Released 2026-11-29. A fix attempt for the Explorer tab crash in GitHub issue #7, and Ctrl+Z to undo a delete. Settings from 5.2.3 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🛡️ Explorer tab crash: fix attempted (issue #7)

Glide could close without a word when an Explorer tab showed a folder of pictures and PDFs, and again on every start as soon as that tab was opened. **The crash could not be reproduced here**, so the file that causes it on the reporter's PC is not known. This release closes every way a single file could end Glide:

- **A crash found and fixed.** Measuring a picture (the Explorer tab reads the size of every picture it shows) ended Glide when Windows' image decoder accepted a damaged file but reported no frames, for example a broken GIF, ICO or TIFF, or a file with the wrong extension.
- **Decoders can no longer take Glide down.** A file that makes a decoder misbehave now shows "can't display this file", or the file-type icon in the Explorer tab. That covers Glide's own decoders, the ones built into Windows, codecs installed on the PC, PDF pages, SVG, video frames and Windows' own thumbnails. It also covers files on OneDrive (files on demand), network drives and USB sticks that stop answering in the middle of a read. Such a file is skipped from then on (until it changes), and `%LOCALAPPDATA%\Glide\crash.log` names it.
- **Tested with about 3,800 damaged files** of every format. No picture format crashed. Very deeply nested or self-referencing SVG drawings did, and two never finished; they now show "can't display this file", and real deep drawings still draw.
- **No more crash on every start.** If something still ends Glide while it reads a file (for example a PDF that makes the Windows PDF engine loop), Glide remembers the file. Next time it reads it on its own, and if it happens again the file is skipped until it changes. crash.log lists it.
- **Large PDFs use much less memory.** Each PDF tile reads its document once instead of twice, and large PDFs take turns instead of all being drawn at once.
- **Smaller fixes.** The threads that read thumbnails have the normal 1 MB stack (256 KB could be too small for shell extensions on some PCs). One out-of-memory error no longer closes Glide.

If it still crashes, please post `%LOCALAPPDATA%\Glide\crash.log` and the "Application Error" entry for Glide.exe from Event Viewer (Windows Logs > Application) on the issue.

On "only pictures and PDFs show" in the Explorer tab: that is **Settings > Window & navigation > Explorer tab lists only folders and images** (on by default). Turn it off to see every file.

## ↩️ Undo delete (Ctrl+Z)

- In a picture tab or an Explorer tab, **Ctrl+Z** puts back what you last deleted to the Recycle Bin: the picture returns to its place and is shown again, an Explorer delete of several items comes back together and is selected.
- It also cancels a **Delayed permanent delete** that is still waiting.
- Glide remembers the last 50 deletes of the session; each Ctrl+Z undoes the newest one.
- Nothing is ever overwritten: if a file with that name is back, or the item is no longer in the Recycle Bin (emptied, too large for the bin, or on a network drive), you get a short message and nothing changes. Shift+Delete without the delay cannot be undone.
- **Undo delete** is also in the picture menu and the Explorer menus, and can be moved to another key in **Settings > Hotkeys**. Ctrl+Z inside a text box still undoes typing.

## 💾 Setup size

19.7 MB, about 78 KB (0.4 %) larger than 5.2.3.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.4-Portable.zip`: portable build (SHA256 `AABD2C123539F399685DB531B4EBE47153CDDE6C77B44EFAC6B922339FE90310`)
- `Glide.Setup.sha256`: checksum of the installer (`69af9a72822e54b9f229de6328b695e530db8d3959eb71293e7dac4539b11815`)
