# Changelog

## v1.0.0.72 — 2026-12-23

### Added
- **Fine volume control below 1%:** step down from `1%` through `0.9%`, `0.8%`, …, `0.1%`, `0%` in `0.1%` increments using Left/Right arrow keys, Up/Down on the volume slider, mouse wheel, or fine dragging. Works in both the main window and Mini Player, with localized tooltips and mute/unmute restore.

### Fixed
- **Volume jumping to 100% after closing the game:** fixed desktop volume resetting to `100%` when exiting the game and returning to PC playback, and blocked unintended `End` / layout-transition slider jumps.
- Saved volume level is flushed immediately before game handoff and restored reliably when switching back to desktop audio.
