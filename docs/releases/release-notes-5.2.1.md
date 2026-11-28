# Glide 5.2.1

Released 2026-11-28. Fixes the three known issues from 5.2.0 and adds an opt-in delayed permanent delete. Settings from 5.2.0 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## ✅ 5.2.0 known issues fixed

- 🗂️ **Tab tear-off:** a tab now detaches once pulled about 36 px past the tab strip, like Chrome and Edge. Reordering is unchanged.
- 🪟 **Overlay mode flicker:** resizing is smooth, with no ghost frames.
- 🖼️ **File-type icons:** every supported type now has its own icon (191, up from 39), and PNG no longer shows the plain Glide icon.

## ⏳ Delayed permanent delete (opt-in)

- Turn it on in **Settings > Window & navigation > Deleting files**. It is off by default.
- Shift+Delete still asks first. After you confirm, the file is hidden and deleted about 5 seconds later, with an **Undo** button in the meantime.
- Pending deletes are carried out when the window closes. A file that changed during the delay is never deleted.

## 🪟 Overlay mode

- Smooth resizing with every handle. Edge handles crop with **Preserve aspect ratio** on and stretch with it off.
- Clicks just outside the picture now reach the window underneath.
- Left-drag always moves the window, even when zoomed in or cropped. Right-drag pans the picture.
- Controls that don't fit at small sizes are hidden instead of overlapping.
- Re-entering Overlay mode restores the previous size, kept within the screen.

## 🖼️ File-type icons

- Every supported extension shows its own labelled icon in File Explorer.
- The icons take less space than before: 0.73 MB instead of 1.40 MB.
- **Existing users:** for the labelled PNG icon, re-pick Glide for .png in Windows Settings > Default apps. Windows Explorer may need a restart before the new icons show.

## 💾 Setup size

19.6 MB, 3.5 % smaller than 5.2.0.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.1-Portable.zip`: portable build (SHA256 `C083322FD2547C0F1383CA86D83AED76324C527497B1454596371C51D62CD470`)
- `Glide.Setup.sha256`: checksum of the installer (`B577D2C4C6CE11D41ED68080B83386EDA3F55DB5ABCFC4A5715F0D5DF7DD9769`)
