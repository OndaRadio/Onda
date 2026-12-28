# Changelog

## v1.0.0.76 — 2026-12-28

### Fixed
- **Full compatibility with Larp More Better (LMB `v0.9.x` Moonshot / `v0.8.x`) & LarpCity (`v1.4.0`):**
  - Added prologue-safe body AOB fallbacks and atomic `E9`/`FF 25` detour chaining in `RadioPlugin.dll` so ONDA coexists cleanly with LMB `v0.9.x`'s baked native `larp.exe` detours (`FindTextEntry` / `GrcTex_Create`) and LarpCity `v1.4.0`'s `titletext` hook — restoring both the in-game custom radio wheel and dynamic album cover art.
  - Added full host detection, auto-load `mods/` setup, and non-game launcher/tool exclusions for **Larp More Better** (`larp.exe`, `larp-znver5.exe`, `larp-alderlake.exe`, `Native-VI.exe`, `larp-convert.exe`, `larp-baker.exe`, `larp-shader-baker.exe`, `scarlett-gut.exe`) and **LarpCity** (`larp.exe`, `larpcity-launcher.exe`).
  - Fixed portal `mods/` folder resolution on LMB & LarpCity so one-click install always targets `<portal-root>\mods\` (avoiding VISE's `.asi`-only `bin\plugins\` folder and remaining valid across LMB `v0.8.x` → `v0.9.x` upgrades).

## v1.0.0.75 — 2026-12-27

### Added
- **Local Music Library & Offline In-Game Radio (`Local files` / `Local files only` mode):**
  - Play your own audio files (`MP3`, `FLAC`, `WAV`, `M4A`, `AAC`, `OGG`/`OGA`, `AIFF`/`AIF`, `WMA`) directly in ONDA and add them as an in-game radio station — works completely offline in **Local files only** mode (no Google account needed) as well as alongside streaming stations.
  - Includes folder watching, automatic indexing, search/sorting, embedded cover art in the launcher, and full native 48 kHz Sinc resampling, soft-knee limiting, and real-time beat tracking in game.
- **Offline In-Game Album Covers for Local Files:**
  - Embedded cover art is extracted directly from local audio files (`MP3` ID3v2.2/2.3/2.4, `FLAC`, `M4A`/`MP4`, `OGG`/`Opus`, `WAV`/`AIFF` ID3 chunks, `WMA`/`ASF`) with zero server or network usage and rendered on the in-game radio wheel and HUD.
  - Tracks without embedded artwork automatically reset to ONDA's default neon cover instead of keeping the previous song's artwork.
- **Expanded Portal & Emulator Auto-Detection / Easy Install:**
  - Added full detection, one-click `mods/` auto-loader setup, and launcher/helper exclusions for **Vodka Continued** (`vodka-continued.exe`), **PascalVODKA** (`vodka.exe` + `vodka-avx1.exe`), **VIctory Suspect** (`victory-suspect.exe` / `suspect.exe`), and **Coroq** (`coroq-engine.exe`).

### Fixed
- **Desktop shuffle from single-track search results:** fixed shuffle stopping after one track when starting playback from a filtered single-hit search; shuffle now automatically expands with the remaining tracks from the same playlist or local library.

## v1.0.0.74 — 2026-12-26

### Changed
- **Mandatory release signing key rotation:** updated the official release & update signing keys. Existing `v1.0.0.73` (and earlier) installations must download and extract `ONDA-Windows-x64.zip` manually from GitHub Releases once; automatic updates resume normally from `v1.0.0.74` onward.

### Added
- **Direct GitHub Releases download button:** added a one-click **Download from GitHub** button inside the Update Required dialog and on the Settings update card whenever a manual download is needed.

## v1.0.0.73 — 2026-12-25

### Fixed
- **In-game character & NPC music reactions (beat-synced head-bobbing):** fixed characters and NPCs not reacting to custom radio stations, now keeping natural beat-synced head-bobbing and rhythm animations across vehicles, companions, shops, bars, and clubs (real-time DSP beat & groove tracking, balanced vehicle/on-foot/companion genre compatibility, and reliable indoor speaker audibility).
- **Vehicle radio randomly turning off / refusing to turn back on:** fixed an in-game vehicle radio power-state conflict where the radio could switch itself off or fail to stay back on after being turned off.

## v1.0.0.72 — 2026-12-23

### Added
- **Fine volume control below 1%:** step down from `1%` through `0.9%`, `0.8%`, …, `0.1%`, `0%` in `0.1%` increments using Left/Right arrow keys, Up/Down on the volume slider, mouse wheel, or fine dragging. Works in both the main window and Mini Player, with localized tooltips and mute/unmute restore.

### Fixed
- **Volume jumping to 100% after closing the game:** fixed desktop volume resetting to `100%` when exiting the game and returning to PC playback, and blocked unintended `End` / layout-transition slider jumps.
- Saved volume level is flushed immediately before game handoff and restored reliably when switching back to desktop audio.
