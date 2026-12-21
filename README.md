# ONDA — Windows x64 Desktop Music Player & In-Game Radio

**ONDA** is a native Windows x64 (`.NET 10` WPF) desktop music player and in-game radio launcher featuring lossless streaming, Spotify and TIDAL library sync, Discord Activity, and direct integration with x64 game portals.

> **Looking to use ONDA right away?** Download the latest official **`ONDA-Windows-x64.zip`** package from **GitHub Releases**, extract the entire archive, and run `ONDA.exe`.
>
> This repository contains the open-source C# / WPF desktop launcher source code (`RadioMixer`, `Personal`, `Updates`, and `AccessPage`). Official Windows releases (`ONDA-Windows-x64.zip`) are pre-configured and include additional closed-source native components.

**Community:** [Fluxer](https://fluxer.gg/ivpIfzDR)

---

## Quick Start (Windows x64)

1. Extract the **entire** `ONDA-Windows-x64.zip` archive to a writable folder under your Windows account (for example `C:\Users\<you>\ONDA`).
2. Launch **`ONDA.exe`**.

On first launch, ONDA creates `RadioPlugin.json` inside `%LOCALAPPDATA%\OndaRadio` from `RadioPlugin.defaults.json`. The installation folder stays clean: moving the folder containing `ONDA.exe` preserves your sign-ins, settings, and radio stations.

If you have an existing shortcut to an older launcher, update it to point to `ONDA.exe`. You may extract into your existing folder or into a brand-new folder — on first launch, ONDA automatically migrates previous data once into `%LOCALAPPDATA%\OndaRadio` without overwriting newer files.

---

## Accounts & Library Sync

### Sign in with Google
Click **Sign in with Google** and choose the same account you use on the ONDA website to access your playlists, search tracks, import YouTube playlists, and send music to the in-game radio.

You can use ONDA with Google alone. Once signed in, you can link **Spotify** or **TIDAL** from your account menu. To switch services, unlink the current one first. ONDA waits for Google sign-in before restoring a saved library.

- The sign-in page may briefly open on `http://localhost:5173` — this is a temporary local callback page running on your PC. Continue only if you initiated the sign-in.
- Once ONDA confirms, close the browser tab and return to the app. If the login expires, simply start a new sign-in from the launcher.
- If you are upgrading from one of the earliest builds and see **"Sign in from the ONDA site"**, choose **"Use site Google"** to continue. ONDA preserves your stations and keeps a backup of previous settings in `RadioPlugin.json.previous`.

### Link a TIDAL Account
TIDAL integration is built directly into the launcher and activates when you link an account or when ONDA restores your saved profile.

- Choose **Link TIDAL account** and confirm in your browser to see your **Liked Songs** and **TIDAL playlists** in the sidebar.
- If your profile is read-only, you can enable two-way write sync in **Settings**.
- Stations saved for the in-game radio live under **Stations** (and can be renamed or kept separate across different accounts).

### Link a Spotify Account
Open **Settings -> Profile & connections -> Spotify account** (or the **Account** menu) and click **Link Spotify**. ONDA opens `spotify.com/pair` in your browser with a pairing code — **never asking for your password**.

Once linked, your **Liked Songs (Spotify)** and all your Spotify playlists appear in the sidebar with artwork and local caching:
- **Lossless playback:** Clicking any Spotify track automatically matches it (via ISRC and metadata) to the lossless catalog for playback on Windows or on the in-game radio.
- **Two-way sync:** The heart (Like) and **`+`** buttons update your Liked Songs and editable Spotify playlists in real time (including creating new playlists). If a track does not exist on Spotify, ONDA notifies you clearly.
- **In-game Radio & public links:** Add **Liked Songs (Spotify)** or any Spotify playlist to the radio wheel from **Stations -> Add station** (or open a public `open.spotify.com/playlist/...` link via **Open by ID / URL**). Changes to your Spotify playlists sync automatically with your radio station.

---

## Listening, Search & Large Playlists

- **Home:** Discover **ONDA Radio** recommendations. Suggestions refresh on startup, and you can click **Refresh recommendations** anytime while listening.
- **Sidebar & pinned playlists:** Pin playlists in the sidebar to keep them right below **Liked Songs** (Liked Songs stays hidden until you like your first track).
- **Search:** Covers tracks, artists, albums, and playlists.
- **Large playlists & multi-selection:** Playlists load in pages (and radio stations support up to 10,000 tracks). If loading is interrupted, **Retry** resumes from the first missing page while keeping your active filter. On PC you can press **Play** while pages are still arriving — the queue continues updating if you switch views and keeps the filter active when playback started. Select multiple tracks to use the compact action bar above the player (add to playlist, remove from editable playlists, or deselect), or drag single or selected tracks directly onto a sidebar playlist.
- **Artwork caching:** In Liked Songs and large playlists, ONDA displays locally cached cover art immediately and prefetches artwork for nearby rows as you scroll (new artwork requires an internet connection).
- **Audio output & quality:** Switch ONDA's Windows audio output device directly from the player bar (next to queue and volume) without interrupting playback, or keep **Windows default** to follow system device switches live. In **Settings -> Audio quality**, leave **Hi-Res Lossless** enabled to request the highest available source in order (`Hi-Res FLAC` -> `Lossless FLAC` -> `High AAC` -> `Standard AAC`). Quality changes apply on the next track on PC and on the next launch in game. Next to the track title and in the mini player you can see the active audio format (exact bit depth and sample rate for FLAC, e.g. `24-bit / 96 kHz`, or sample rate and estimated bitrate marked with `~` for AAC). Windows may adapt output format to your audio device settings.
- **Instant playback & seeking:** On Windows, playback begins as soon as the first audio blocks arrive while the rest streams into memory. Seeking ahead waits briefly if that segment is still downloading; switching tracks cancels the previous transfer immediately.
- **Diagnostics:** If a track fails to play, click **Details** in the notification or open **Settings -> Audio Playback** and copy the diagnostic code. Personal profile data is never included in the code.

---

## Discord Activity

Open Discord for Windows and play a track on PC or on the in-game radio. When enabled, ONDA displays the track title, artist, album artwork, and playback progress bar on your Discord profile, clearing automatically when paused or stopped.

Discord sharing is enabled by default and can be toggled off anytime in **Settings -> Discord Activity**.

---

## In-Game Radio Connection (Vodka / LARP / Darner / Other Portals)

ONDA supports x64 portals and compatibility layers including **Vodka**, **LARP**, **Darner**, **Victory**, **XCL**, **Foxhound**, **Kelvaroq**, and future portals. Choose the connection method that matches your portal:

### 1. Vodka (or portals with an automatic `mods` / `plugins` folder)
1. Open **Settings -> Game & radio -> In-game plugin (Auto-loader)** and click **Install**.
2. Select your portal folder (e.g. `vodka-win64` or its `mods` / `plugins` folder).
3. ONDA installs `OndaRadioLoader.dll`, removes any stale duplicate copies of `RadioPlugin.dll` from `mods/`, and saves the automatic path to `RadioPlugin.dll` (with a Windows Registry fallback if you later move the ONDA folder).
4. Launch the game — the radio connects automatically.

### 2. LARP, Darner & Other Portals (Direct connect without copying DLLs)
- **Game already running:** Click **Connect to game** in ONDA's bottom bar, or **Connect now** in **Settings -> Game & radio -> Direct connect**.
- **Before launching the game:** Click **Wait for game** in **Settings**, then launch the game from your portal; ONDA connects automatically as soon as the game starts (up to 5 minutes wait).
- **Manual access:** Click **DLL** to open the folder containing `RadioInjector.exe`, `OndaRadioLoader.dll`, and `RadioPlugin.dll`.

### 3 Golden Rules to Avoid Errors
> 1. **Extract the ENTIRE ZIP before launching `ONDA.exe`:** Never run it directly from inside the compressed archive and never move `ONDA.exe` alone onto your Desktop without `RadioPlugin.dll`, `OndaRadioLoader.dll`, and `RadioInjector.exe`. If a file is missing, check your antivirus quarantine and extract the ZIP again.
> 2. **NEVER manually copy `RadioPlugin.dll` into the game folder or `mods/`:** Keep `RadioPlugin.dll` next to `ONDA.exe` and use **Install (Auto-loader)** or **Connect now**.
> 3. **Portals running as Administrator:** When clicking **Connect now** or **Connect to game**, ONDA detects the Windows elevation boundary and offers **Retry as Administrator** to elevate only `RadioInjector.exe` without restarting ONDA.

### In-Game Stations & Volume
- When connected, ONDA displays **Game running** in the bottom bar.
- The **Stations** page manages up to **16** stations on the native Radio Wheel, including station order, shuffle, renaming, and startup station. Changes to active wheel slots take effect on the next game launch.
- When you add or manually sync a Spotify or TIDAL playlist, **Skipped tracks** lists any songs unavailable on ONDA and any duplicates. The numbers refer to the original playlist. For longer lists, search by title or artist. Background sync stays quiet.
- Select any track on Windows to send it directly to the in-game radio (up to 100 tracks per batch). The progress bar follows the in-game radio, and toggling Shuffle updates the next unqueued pick while keeping already-buffered audio intact.
- The Windows volume slider and audio output selector hide while connected to the game: the plugin uses `volume_gain` in `%LOCALAPPDATA%\OndaRadio\RadioPlugin.json` (default `0.50`). Your previous desktop volume and audio output device are restored automatically upon disconnecting.

---

## Window Controls & Keyboard Shortcuts

- Drag any empty area of the top bar to move the window; double-click to maximize or restore.
- Middle-click inside a list and move the pointer vertically to auto-scroll; press `Esc` or click again to stop.

| Shortcut | Action |
|---|---|
| `Ctrl + K` | Search |
| `Ctrl + L` | Library |
| `Ctrl + M` | Mini player (with always-on-top pin and shuffle) |
| `Space` | Play / Pause |
| `Left` / `Right` | Adjust ONDA volume by 1% (hold to step continuously) |
| `Ctrl + Right` | Next track |
| `Ctrl + Left` | Previous track |
| `Esc` | Back |

Volume percentage is also visible in the mini player. Inside text fields and on the seek bar, arrow keys move the cursor normally. During in-game playback, volume is controlled by the game and the plugin.

---

## Updates, Local Data & Privacy

- **Signed Auto-Updates:** ONDA checks the signed update channel on startup. When a verified update is ready, close the game and restart from **Settings**. Updates verify ECDSA P-256 signatures, SHA-256 hashes for all release binaries, and run `--verify-installation` with automatic rollback on any failure.
- **Clean Install Folder:** All user data — configuration (`RadioPlugin.json` and settings), playback history, caches, artwork, encrypted login/session files, and logs (`RadioPlugin.log`, `RadioInjector.log`) — is stored in your Windows user profile under:
  ```text
  %LOCALAPPDATA%\OndaRadio
  ```
- **Automatic Migration:** Upgrading from an older layout (an old install folder or `%LOCALAPPDATA%\RadioMixer`) triggers a one-time migration into `%LOCALAPPDATA%\OndaRadio` without overwriting existing files.
- **Encrypted Credentials & Shared PCs:** OAuth tokens and local sessions are encrypted at rest with Windows DPAPI (`CurrentUser` scope) and are never stored in plaintext. Single-instance mutex protection prevents concurrent launches from corrupting settings. Use the **Account** menu to sign out before leaving a shared PC (sign out of each connected service separately); the in-game plugin receives only a short-lived playback grant.

---

## Building the Open-Source Launcher from Source

**Prerequisites:** Windows 10 / 11 (`x64`) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (with Windows Desktop / WPF workload).

```powershell
# 1. Build (Release x64)
dotnet build desktop/RadioMixer/RadioMixer.csproj -c Release -p:OndaPublicBuild=true

# 2. Publish single-file executable
dotnet publish desktop/RadioMixer/RadioMixer.csproj -c Release -r win-x64 --self-contained true -p:OndaPublicBuild=true -o ./out

# 3. Verify build (exit code 0 confirms clean initialization)
./out/ONDA.exe --verify-installation
```

> **Note:** Open-source builds compiled with `-p:OndaPublicBuild=true` exclude the official hosted service URL and proprietary native components. For ready-to-use streaming and in-game radio, use the official `ONDA-Windows-x64.zip` release package.

---

## Security

Please review [SECURITY.md](SECURITY.md) for supported versions, private vulnerability reporting via GitHub Security Advisories, and release verification instructions.

## License

The open-source C# / WPF desktop launcher source code in this repository is licensed under the [MIT License](LICENSE).

Official pre-built Windows releases (`ONDA-Windows-x64.zip`) include additional closed-source native components that are proprietary and distributed separately under their own terms; those components are not covered by the MIT License.

### Third-Party Licenses
- `desktop/Distribution/README.txt` and `desktop/Distribution/Licenses/` (.NET Runtime, ASP.NET Core, NAudio, dr_flac)
- `desktop/RadioMixer/Assets/Fonts/` (`Inter-OFL.txt`, `Barlow-OFL.txt`)
- `desktop/RadioMixer/Assets/Lucide-LICENSE.txt`
