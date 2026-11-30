# Glide 5.2.5

Released 2026-11-30. A second fix for the Explorer tab crash in GitHub issue #7, and a fix for Setup stopping on a "file in use" error. Settings from 5.2.4 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🛡️ Explorer tab crash with many PDFs (issue #7)

The reporter narrowed it down: Glide closed while it made thumbnails for a folder with many PDFs (40 to 100+), for example right after a large batch of PDFs was moved into the folder, even with Glide in the background. It is not one particular file. **The crash still could not be reproduced here**, so this release closes every way that work could end Glide:

- **A slow PDF is never dropped while Windows is still reading it.** When Windows' PDF engine took too long to open a PDF, Glide gave up and freed the document while the engine could still be using it. Glide now waits until the engine has really stopped, and if it never stops, the document is left alone.
- **At most 2 PDFs are drawn at the same time** (3 on PCs with 12 or more processor threads), counting the ones Glide stopped waiting for. Before, a folder of 100 PDFs could have a dozen or more drawn at once.
- **Thumbnails keep coming while PDFs wait their turn.** A folder full of PDFs no longer ties up every thumbnail slot, a PDF waiting for its turn is no longer given up as "too slow", and a folder refresh no longer starts the same file twice. Every tile still gets its thumbnail.
- **Windows' shared COM component stays running** for as long as Glide runs, instead of shutting down between two pictures while Windows was still finishing work for them.
- **Glide no longer asks Windows' thumbnail cache about PDFs** (it draws them itself), and asks about at most 4 other files at a time.
- **The same limits for the other engines:** SVG drawing, HEIC / AVIF / JPEG XL / JPEG 2000, Windows Shell previews (EPS, AI and others), videos, and the threads Glide's own TIFF, JPEG and BMP decoders start.
- **If Glide ever closes unexpectedly again, it leaves evidence:** a line in `%LOCALAPPDATA%\Glide\crash.log` that says what failed and where (also for a crash inside a Windows component), and a small crash dump in `%LOCALAPPDATA%\Glide\crash-dumps` (at most 3 are kept). If it happens, please attach both to the issue.

## 🧰 Setup and the "COM Surrogate"

Setup could stop with a "file in use" error when Windows' thumbnail process ("COM Surrogate") had Glide's Explorer thumbnails loaded. Setup now closes that process for you (it is listed on the "Preparing to Install" page, and Windows starts it again when it needs a thumbnail), and a file that is still in use is replaced at the next restart instead of stopping the installation. Setup of an older version still behaves the old way.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.5-Portable.zip`: portable build (SHA256 `67B939D649BE9928C2F7052CCD45B0BF0756A8C2D3D22A7A1A23AC81994D2E0E`)
- `Glide.Setup.sha256`: checksum of the installer (`8ba831b568190c61d57e9c905fba9d324b1e9c05c0e9d00bd5a34acd3ae0f992`)
