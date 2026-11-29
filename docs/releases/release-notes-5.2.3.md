# Glide 5.2.3

Released 2026-11-29. Uses far less memory while keeping next/previous instant, and stops a single arrow-key press from skipping a picture on laptop keyboards. Settings from 5.2.2 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🧠 Much lower memory use

On a 4K screen with the default Maximum quality profile, browsing large photos could hold about 1.8 GB. Glide now keeps only what browsing actually reaches, and gives memory back when you are not using it.

- **Looks ahead, not behind.** Up to 10 pictures are prepared in the direction you are browsing and 2-4 behind, instead of 15 on each side. The nearest 3 each way are kept at screen size; farther ones at half size, and they are brought up to screen size before you get to them. Holding an arrow key stays smooth.
- **No second copy of your files.** On local drives the file data cache keeps at most 8 files and 192 MB, because Windows already caches those files. Network and removable drives keep the full setting.
- **Fits the PC.** Prepared pictures use at most 12% of the RAM and file data at most 3%, so an 8 or 16 GB PC is no longer asked for 2 GB. When Windows runs low on memory, Glide halves both and frees the rest at once.
- **Gives memory back when idle.** After a minute without input, or 30 s in the background, Glide keeps the picture on screen and its 2 nearest neighbours and frees the rest, including Explorer thumbnails and unused graphics memory. Turn it off in **Settings > Performance > Give memory back when idle**.
- **Smaller caches elsewhere.** Image tabs you leave share one 120 MB budget. The Explorer thumbnail memory cache is 96 MB instead of 256 MB when the thumbnail disk cache is on. The graphics cache follows the picture on screen: 128 MB for a 4K picture, up to 512 MB only for 100 MP and larger.
- **Lower peaks.** At most 2 full-size pictures are prepared at once, animated GIFs are read from the file instead of being copied into memory first, and copying a picture to the clipboard no longer makes a second full copy. Saving, exporting or printing an image too large for the free memory shows an error instead of exhausting it.
- **See it for yourself.** **Settings > Diagnostics > Memory report** shows how much memory Glide uses and where. It can be copied.
- Fixed: a picture could stay in memory until Glide closed (up to about 120 MB each time) when the screen did not confirm the new picture within 2 seconds.

## ⌨️ One press, one picture on laptop keyboards

- Holding Left or Right used to start browsing on its own after 180 ms. An ordinary press on many laptop keyboards lasts longer than that, so one press showed two pictures.
- Glide now learns how long your taps last on the keyboard you are using and starts held browsing a little after that: 300 ms until it has seen a few taps, then between 220 and 450 ms. A press that still slips one picture raises it.
- Held browsing starts at about 4 pictures a second and reaches full speed within a second.
- New settings in **Settings > Window & navigation**: **Holding a key browses after** (Automatic, or 200-500 ms) and **Start slower, then speed up when holding**.
- Taps are not slowed. **Navigation minimum interval** no longer needs raising for laptop keyboards and can stay at 100-120 ms.

## 📄 PDF pages

The page bar announced in the 5.2.2 known issues was dropped on review. The two frame buttons in the status bar remain the page controls (their tooltips show "Previous PDF page (2/5)"), together with `,` and `.` and Shift+Page Up / Shift+Page Down.

## 💾 Setup size

19.7 MB, about 36 KB (0.2 %) larger than 5.2.2.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.3-Portable.zip`: portable build (SHA256 `1C2DA6CBDAC9706C95F409F701F228F612CA54D6CE2896678243F52A94263AB8`)
- `Glide.Setup.sha256`: checksum of the installer (`572b0316596be9359089b249d40a4d2606bf4b491ca55b8f63c5a8034ada745a`)
