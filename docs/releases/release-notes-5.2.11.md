# Glide 5.2.11

Released 2026-12-31. Touchpad gestures, "Open with…" in the picture's menu, and prompts that remember your answer. Settings from 5.2.10 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## 💻 Touchpad gestures

- **Two-finger swipe** scrolls a zoomed picture. On a picture that fits, it works like the mouse wheel, and a sideways swipe goes to the previous / next picture.
- **Pinch** zooms smoothly.
- All three can be reassigned, separately for windowed and fullscreen, in **Settings > Mouse & keyboard**.

## ⌨️ Scroll with the arrow keys

- **Up / Down** scroll a zoomed picture.
- New rebindable actions: Scroll up, Scroll down, Scroll left, Scroll right (left and right have no key until you assign one).

## 📂 Open with…

- Right-click a picture, then **File > Open with…**, to choose any program from the Windows list. It can also be given a hotkey.

## 🔧 Fixes

- **"Continue to nearby folder?"** now remembers a no as well as a yes: the buttons are **Stay here** and **Continue**, with **Remember my choice**.
- **"Unsaved settings changes"**: "Don't remind me again" is now also remembered with "Apply and close".
- Menus no longer flicker or show an empty strip at the bottom at some display scalings.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.11-Portable.zip`: portable build
- `Glide.Setup.sha256`: checksum of the installer (`2131373190ad8bf4f75c8f846a8c0d454b33f7e97569451a0c873a6cd7a697b5`)
