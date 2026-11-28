# Glide 5.2.2

Released 2026-11-28. Fixes the freeze reported in GitHub issue #6, opens PDF files as real pages, and adds a file-type allow/block list and picture previews on folders in the Explorer tab. Settings from 5.2.1 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🧊 Freeze on some PDFs (issue #6)

Thanks to `vertigo220` for the report.

- The Windows preview Glide uses as a last resort for PDF, EPS and AI files now has a 5 second limit. A file that takes longer shows the normal "can't display this file" message, and moving to the next picture never waits for it.
- Glide no longer claims Explorer thumbnails for formats it cannot decode (PDF, EPS, AI and similar), so Windows File Explorer shows those thumbnails again. Installing this version gives back the claims Glide had taken.
- The tab strip is rebuilt in one step, so a failure can no longer leave it empty. A preview that hangs on one tab no longer blocks the hover previews of the other tabs.

## 📄 PDF viewing

- PDF files open as real pages, drawn by the PDF engine that ships with Windows 10 and 11. Nothing is bundled: setup is only about 35 KB larger.
- With several pages, turn them with `,` and `.` (or the two frame buttons in the status bar), or with Shift+Page Up and Shift+Page Down. Page Up and Page Down still go to the previous and next picture. A "Page 2 / 5" line shows where you are.
- A page is drawn at the size the window needs first, then sharper when you zoom in.
- A PDF that takes longer than 8 seconds, a damaged one, or one that asks for a password shows the normal "can't display this file" message and never freezes the window.
- The Explorer tab shows the first page on a PDF's tile.
- Glide does not become the default app for PDF files and does not take over Explorer's PDF thumbnails.

## 🔎 File-type allow/block list

- **Settings > Window & navigation > File types:** choose **Only these types** or **All except these types**, and list extensions such as `.pdf, .eps, .ai`. It is off by default.
- Arrow keys, the mouse wheel, folder-to-folder moves and the slideshow skip the hidden types.
- A file you open directly (double-click, command line, Explorer tab) still opens, and the Explorer tab still shows every file.

## 📁 Folder previews in the Explorer tab

- Folders that hold pictures show some of them on their tile. Choose **Folder with photos** (default) or **Picture grid (2 x 2)** in **Settings > Window & navigation > Explorer tab**. `folder.jpg` or `cover.jpg` is used first when the folder has one.
- Previews are cheap: a folder is read only after its tile stays on screen for a moment, and slow or network drives are left alone when they don't answer in time.
- Plain folders and folders with pictures now share one flat folder look, in the colours of the Explorer theme. The Refresh button has a new icon.

## 💾 Setup size

19.6 MB, about 36 KB (0.2 %) larger than 5.2.1.

## 🐞 Known issues

- PDF page turning has no on-screen page bar yet. Use the keys above or the frame buttons. A page bar comes in the next patch.
- The cause of the issue #6 freeze was not reproduced. The fixes bound and avoid the paths that could hang.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.2-Portable.zip`: portable build (SHA256 `7CE12934C4F854B5536484F02D2C3183B0860EBD08AEAF8FB37945DE895A52DE`)
- `Glide.Setup.sha256`: checksum of the installer (`3601467b69c0cf036ea5bfc53ddda616e63e29ac45c0120b948fce4342bc6907`)
