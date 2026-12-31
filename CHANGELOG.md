# Changelog

## v1.0.0.80 — 2026-12-31

### Fixed
- Some important fixes.

## v1.0.0.78 (Hotfix) — 2026-12-30

### Added
- **Windows Multimedia Controls (SMTC) & Bluetooth / Sony Sound Connect Support:**
  - ONDA now registers natively with Windows 10/11 System Media Transport Controls (Quick Settings Media Controls, Lock Screen, Bluetooth AVRCP headsets, and companion apps such as **Sony Sound Connect**) across both desktop playback and linked in-game radio.
  - Displays live title, artist, album/station, cover art (including embedded artwork from local files), and playback timeline, and responds to Play, Pause, Stop, Next, Previous, and timeline seek without hijacking global media keys from other apps.
  - Automatically registers ONDA's Start Menu AppUserModelID identity (`ONDA.Desktop`) so Windows displays the **ONDA** name and app logo cleanly.
- **Startup Home Update Prompt:**
  - Shows a clean one-click update dialog on the Home screen as soon as a new version is detected or ready to install on launch.

### Improved
- **Redesigned Zero-Coloration In-Game Volume Normalization:**
  - Replaced aggressive peak limiting with a transparent **Comfort-Zone (`-13.5` to `-8.5 LUFS`)** loudness engine using a dual sub-bass meter and 5-point local track pre-scanner.
  - Preserves full punch and zero distortion on loud/bass-heavy/rebass tracks while lifting quiet tracks cleanly within the user's `volume_gain` ceiling.
- **Smarter Multi-Field Search Ranking:**
  - Properly ranks `"Artist Title"` and `"Title Artist"` queries, puts exact artist pages first in Top results alongside their most popular songs and albums, demotes karaoke/tribute/type-beat/slowed/cover noise unless explicitly requested, folds accents/punctuation/symbols (`dont`, `jayz`, `suicideboys`, `&`), and includes imported local files in global search.

### Fixed
- **In-Game Pause, Respawn & Portable Radio Desync:**
  - Fixed pausing from the launcher while the game pause menu was open and dying/respawning causing `ONDA Radio` or vanilla radio to start unexpectedly instead of staying paused or honoring the user's preferred station.
  - Fixed portable world radios falling back to slot 0 (`ONDA Radio`) instead of the user's preferred station, and automatically clears launcher pause + syncs playback state when turning a portable radio OFF and back ON in game.
  - Improved launcher/game playback state synchronization (`Store.LastStation`, untuned track history protection, progress clock, and late metadata refresh).

## v1.0.0.77 — 2026-12-30

### Added
- **Automatic In-Game Volume Normalization (enabled by default, with Settings toggle):**
  - Added studio-grade **ITU-R BS.1770-4 (EBU R128)** look-ahead loudness normalization (`-14.0 LUFS` target) for in-game radio, paired with offline ReplayGain / R128 / Apple SoundCheck tag reading (`ID3v2` `TXXX`/`RVA2`, `FLAC`/`OGG` Vorbis comments, `MP4`/`M4A` freeform & `iTunNORM`, `WAV`/`AIFF`) and streaming ReplayGain metadata support.
  - Works seamlessly across both **streaming stations** and **local files** (including standalone **Local files only** mode), while keeping standalone desktop music playback and real-time beat tracking completely untouched.
  - Strictly adapts to and never exceeds the user's configured `volume_gain` ceiling (`0.50` default or any custom value in `RadioPlugin.json`), with a stereo-linked soft-knee peak guard that preserves L/R balance and prevents clipping.
  - Added the **Volume normalization** toggle under Game & Radio settings across all 13 UI languages (automatically enabled on upgrade; hidden in Music-only mode).

### Fixed
- **Story mission soundtrack priority (Vault heist & scripted missions):**
  - Fixed custom radio overriding scripted story mission soundtracks: during active story missions and protected mission scores (`m_MutePlayerRadioOnStart`, `AudioScene`, script `TurnOffRadio`), ONDA now cleanly yields to the game's native soundtrack priority at Tick 0 while keeping custom radio active during casual mission driving and freemode gameplay (including wanted chases).
  - Suppressed ambient interior/shop custom radio speakers during active story mission music so world speakers never overlap mission soundtracks.
- **Local files shuffle cross-session persistence:**
  - Fixed local files shuffle repeating the same opening tracks on every game restart by persisting cross-session shuffle history (`RadioHistory_local_files.txt` in game and desktop `RecentShuffleIds`) while preserving full-cycle variety.
- **Tequila Native & VISE portal compatibility:**
  - Added detection and `<portal-root>\mods\` routing for **Tequila Native** (`tequila-native.exe`) and VISE subfolder layouts so one-click **Auto-detect / Install** always places the auto-loader in the right directory.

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
