# Glide 5.2.8

Released 2026-12-02. Opt-in slideshow countdown timer with pause-preserving timing, status bar minimise fix, and an Overlay mode multi-window close fix. Settings from 5.2.7 load unchanged. The full list is in [CHANGELOG.md](https://github.com/cobhc95/Glide/blob/main/CHANGELOG.md).

## ⏱️ Slideshow countdown timer & pause behaviour

- **Opt-in countdown timer:** tick **Show countdown timer (time remaining)** on the slideshow start prompt (or in **Settings > Slideshow & overlays**) to display how long remains before the next image advances.
- **Flexible positioning:** choose any corner/edge or **Below text overlay**, which dynamically follows the text overlay wherever it is placed (over the picture, custom Alt+dragged position, title bar, or vertical tab pane).
- **Pause preserves remaining time:** pausing a slideshow now freezes the countdown and resumes from the remaining time instead of resetting the interval. Stopping the slideshow (`Esc` or the Stop button) resets the timer.

## 🐛 Fixes

- **Status bar minimise:** pressing the minimise (`—`) button when **Auto-hide** is off now keeps the status bar fully minimised until you explicitly expand it, instead of popping back up on hover. Hover-reveal now applies only to Auto-hide.
- **Overlay mode multi-window close:** with more than one Glide window open, pressing the Overlay's `X` now closes that window and all its tabs on the first press instead of resizing/repositioning or asking about closing tabs.

## Downloads

- `Glide.Setup.exe`: installer (Windows 10 1607 or later, x64)
- `Glide-5.2.8-Portable.zip`: portable build
- `Glide.Setup.sha256`: checksum of the installer (`88b07d9d2ff417b1e4bebff028f9a73f5da1dd6b3b5897f593eb3f8569adcbba`)
