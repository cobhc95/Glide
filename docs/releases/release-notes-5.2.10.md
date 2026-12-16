# Glide 5.2.10

Released 2026-12-16. Lets go of a picture's folder so it can be deleted, and remembers the view mode you chose last. Settings from 5.2.9 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 🔓 Folder can be deleted again

- **Cause:** Glide kept watching the folder of the last picture it had shown, and Windows does not let a watched folder be deleted or moved.
- **Fix:** Glide lets go of the picture's folder when an Explorer tab or the Welcome page is shown, and of the Explorer folder when a picture is shown. Opening a picture from another folder already moved the watch.

## 🔍 Remembers your view mode

- **Default view for new images** has a new choice, **Remember last used**, now the default. The fit mode you choose last is used for the next pictures, also after a restart.
- Until you choose one, pictures open in **Fit to window**, which fills the window by width or height, whichever fits.
- A fixed default you already set in Settings is kept; pick **Remember last used** in **Settings > Appearance & viewing** to switch.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.10-Portable.zip`: portable build
- `Glide.Setup.sha256`: checksum of the installer (`51803df14795e7087168a6dcfb01e72c679c92fd4185912b3333cff534f351a2`)
