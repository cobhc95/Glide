# Glide 5.2.6

Released 2026-11-30. A third round of fixes for the Explorer tab crash in GitHub issue #7, and Setup no longer opens Windows' Default apps page (issue #8). Settings from 5.2.5 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🛡️ Explorer tab crash with many PDFs (issue #7)

5.2.5 did not stop the crash on the reporter's PC. **It still cannot be reproduced here**, so this release changes every part of PDF thumbnailing that still fits the crash report:

- **One PDF graphics engine for the whole session.** Glide used to create and destroy a software graphics device for every PDF it drew, about 100 times for a folder of 100 PDFs. It now keeps one for as long as it runs and draws PDF pages on it one at a time. Thumbnails look the same.
- **Other PDF apps no longer run inside Glide.** Glide no longer asks Windows or an installed PDF app (Adobe Acrobat, Foxit and others) to draw a PDF, because their PDF add-ons can run inside Glide's own process. A PDF that Windows' PDF engine cannot draw now shows "can't display" in the viewer.
- **A PDF Windows is still opening is never freed under it.** When Glide stops waiting for a PDF, it leaves that document alone until Windows confirms it is done with it.
- **One slow PDF does not hold up the rest.** PDFs waiting for a slow one are tried again later instead of being given up, and if one PDF hangs, the others are drawn without the shared engine.
- **If the PDF engine fails inside, Glide keeps running**, stops using it for the session and notes it in crash.log.
- **Less work at once when many PDFs arrive.** When a large batch of PDFs is moved or copied into the open folder, Glide refreshes it at most once a second, prepares PDF thumbnails only near what you see, and waits until a PDF has finished copying before it draws it.

**If Glide still closes unexpectedly**, it now records much more:

- crash.log notes the crash in more cases, also a crash in code that belongs to no program file, with a more detailed crash dump in `%LOCALAPPDATA%\Glide\crash-dumps`.
- Windows itself now keeps a crash dump of Glide in `%LOCALAPPDATA%\Glide\crash-dumps\wer`, which catches crashes Glide cannot record itself. Setup turns this on, and uninstalling turns it off.
- For the bug report, the `GLIDE_PDF_MODE` (`shared`, `perrender`, `stream`, `off`) and `GLIDE_PDF_MAX` (1 to 3) environment variables change how PDFs are drawn, to find out which part is the cause.

If it happens, please attach crash.log and the newest dumps from both folders to the issue.

## 🧰 Setup and Default apps (issue #8)

Setup no longer opens Windows' Default apps page. It opened after every update, also when Glide already was your default viewer. "Integrate with Windows" still makes Glide the default for the formats no other app opens; to make it the default for the others, use **Settings > Windows & developer > Make Glide the default viewer**.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.6-Portable.zip`: portable build (SHA256 `C6865EC8FD6F7869E40BDE9CD44F6E293F558E235CBD90B196A0FD8FCB600EEB`)
- `Glide.Setup.sha256`: checksum of the installer (`7dc6ce9c7680e44b06c2be411c846ded29e293c095da52bc3d86f58f009458f4`)
