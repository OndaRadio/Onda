ONDA   /   WINDOWS x64
Releases:  https://github.com/OndaRadio/Onda/releases/latest
Community: https://fluxer.gg/ivpIfzDR

QUICK SETUP (3 STEPS)

1. EXTRACT & LAUNCH
   Extract the ENTIRE ONDA-Windows-x64.zip archive to a writable folder
   (for example C:\ONDA or C:\Users\<you>\ONDA) and run ONDA.exe.
   Sign in with Google, and optionally link Spotify or TIDAL from Account.

2. INSTALL THE IN-GAME MOD (VODKA / TEQUILA / LARP / DARNER / OTHER PORTALS)
   - Auto-detect / Install (Recommended for Vodka, Tequila & portals with mods/):
     Open Settings -> Game & radio -> In-game plugin (Auto-loader) and click
     "Auto-detect" (or "Install" to choose your portal / mods folder). ONDA
     installs OndaRadioLoader.dll and registers the path automatically.
   - Manual Tequila setup:
     Open ONDA.exe once first, then in Tequila go to Mods -> Add mod and
     select ONLY OndaRadioLoader.dll.
   - Direct connect (LARP, Darner & portals without a mods/ folder):
     Click "Connect to game" in ONDA's bottom bar (or "Connect now" /
     "Wait for game" in Settings -> Game & radio).

   3 RULES TO AVOID ERRORS:
   1. Extract the ENTIRE ZIP before running ONDA.exe (never run from inside
      the archive or move ONDA.exe alone without its DLLs).
   2. NEVER copy RadioPlugin.dll (or the whole ZIP) into mods/: only
      OndaRadioLoader.dll belongs in mods/.
   3. If your portal runs as Administrator, click "Retry as Administrator"
      when prompted to elevate only RadioInjector.exe.

3. ADD STATIONS & PLAY
   Open Radio -> Add station (or click "Add to radio" on any playlist or
   Liked Songs) to place up to 16 stations on the in-game radio wheel, then
   launch the game with ONDA.exe open.

IN-GAME RADIO & SETTINGS

- My stations only (Settings -> Game & radio):
  OFF by default, so the original game stations stay on the radio wheel
  alongside your ONDA stations. Turn "My stations only" ON if you want to
  hide the original stations and keep ONLY your ONDA stations on the wheel
  (takes effect on next game launch).
- Station management:
  Reorder stations, toggle shuffle, rename stations, pick a startup station,
  configure indoor/club ambient radio, and queue tracks live (up to 100 per
  batch). ONDA displays "Game running" in the bottom bar when connected.
- Seamless PC <-> Game resume:
  Tracks playing on PC pick up where you left off in-game and resume on PC
  when the game closes.
- Volume & audio quality:
  In-game volume uses volume_gain in %LOCALAPPDATA%\OndaRadio\RadioPlugin.json
  (default 0.50); desktop volume and output device restore on disconnect.
  On PC, switch audio output devices live from the player bar. In Settings ->
  Audio quality, Hi-Res Lossless requests the highest available stream
  (Hi-Res FLAC -> Lossless FLAC -> High AAC -> Standard AAC).

ACCOUNTS, LIBRARY SYNC & FEATURES

- Google: Sign in with Google for cloud playlists, catalog search, playlist
  imports, and in-game radio. A local callback page briefly opens on
  http://localhost:5173 during sign-in; close it once ONDA confirms.
- Spotify: Settings -> Spotify account -> Link Spotify (uses spotify.com/pair,
  never asks for your password). Full two-way sync for Liked Songs, editable
  playlists, and folders, with automatic lossless FLAC playback matching.
- TIDAL: Link TIDAL in your browser for Liked Songs, playlists, and two-way
  folder sync (enable write sync in Settings if read-only).
- Apple Music: Paste any public music.apple.com/.../playlist/... URL in
  Library -> Import URL or Radio -> Add station to import and auto-sync it.
- Sidebar & playlists: Drag-and-drop folders, pinned playlists, fast search,
  sorting/filtering, multi-select actions, and Home recommendations.
- Discord Activity: Enabled by default; toggle off in Settings -> Discord Activity.

KEYBOARD SHORTCUTS

Ctrl + K      Search                             Ctrl + L      Library
Ctrl + M      Mini player                        Space         Play / Pause
Left / Right  Volume 1% steps (0.1% below 1%)    Esc           Back
Ctrl + Left / Ctrl + Right                       Previous / Next track

UPDATES, LOCAL DATA & PRIVACY

- Signed Auto-Updates: ONDA verifies ECDSA P-256 signatures, SHA-256 hashes,
  and --verify-installation with automatic rollback. Close the game and
  restart from Settings when an update is ready.
- User Data Folder: All settings, RadioPlugin.json, caches, artwork,
  DPAPI-encrypted sessions, and logs live in %LOCALAPPDATA%\OndaRadio.
  Moving or updating the ONDA.exe folder preserves your data (older layouts
  migrate automatically once). Sign out from Account on shared PCs.
