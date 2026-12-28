# ONDA — Windows x64 Music Player & In-Game Radio

**ONDA** is a native Windows x64 (`.NET 10` WPF) desktop music player and in-game radio launcher with lossless FLAC streaming, offline **Local files** playback & in-game radio (with embedded album covers), two-way **Spotify** & **TIDAL** sync (likes, playlists, and folders), public **Apple Music** playlist import/sync, Discord Activity, and plug-and-play support for x64 game portals.

> **Download:** Get the latest **`ONDA-Windows-x64.zip`** from [**GitHub Releases**](https://github.com/OndaRadio/Onda/releases/latest) · **Community:** [Fluxer](https://fluxer.gg/ivpIfzDR)

---

## Quick Setup Tutorial (3 Steps)

### 1. Extract & Launch
1. Download **`ONDA-Windows-x64.zip`** from **GitHub Releases**.
2. Extract the **entire** ZIP into a normal writable folder (for example `C:\ONDA` or `C:\Users\<you>\ONDA`).
3. Run **`ONDA.exe`** and sign in with **Google** (and optionally link **Spotify** or **TIDAL** from the **Account** menu).

### 2. Install the In-Game Mod
Pick the option that matches your portal (**Larp More Better (LMB)**, **LarpCity**, **Vodka**, **Vodka Continued**, **PascalVODKA**, **VIctory Suspect**, **Coroq**, **Tequila**, **Darner**, **Victory**, **XCL**, **Foxhound**, **Kelvaroq**, etc.):

- **Auto-detect / Install (Recommended — Larp More Better (LMB), LarpCity, Vodka, Vodka Continued, PascalVODKA, VIctory Suspect, Coroq, Tequila & portals with a `mods` folder):**
  1. In ONDA, open **Settings → Game & radio → In-game plugin (Auto-loader)**.
  2. Click **Auto-detect** (or **Install** to pick your portal / `mods` folder manually). ONDA automatically installs `OndaRadioLoader.dll` and registers the path.
  3. Launch the game with `ONDA.exe` open — the radio connects automatically.
- **Manual setup in Tequila launcher:**
  1. Open `ONDA.exe` at least once first so it registers its path.
  2. In Tequila, go to **Mods → Add mod** and select **only `OndaRadioLoader.dll`**.
- **Direct connect (Darner & portals without a `mods` folder):**
  - **Game already running:** Click **Connect to game** in ONDA's bottom bar (or **Connect now** in **Settings → Game & radio**).
  - **Before launching:** Click **Wait for game** in **Settings**, then launch the game; ONDA connects automatically (up to 5 min wait).

> **3 Rules to Avoid Issues**
> 1. **Extract the entire ZIP** before running `ONDA.exe` — never launch it from inside the archive or move `ONDA.exe` alone without its DLLs.
> 2. **Never copy `RadioPlugin.dll` (or the whole ZIP) into `mods/`** — only `OndaRadioLoader.dll` belongs in `mods/`.
> 3. **Portal running as Administrator?** Click **Retry as Administrator** when ONDA prompts to elevate only `RadioInjector.exe`.

### 3. Add Your Stations & Play
Open **Radio → Add station** (or click **Add to radio** on any playlist / Liked Songs) to place up to **16** stations on the in-game radio wheel, then launch the game.

---

## In-Game Radio & Settings

- **My stations only** (**Settings → Game & radio**): **OFF by default**, so the original in-game radio stations stay on the wheel alongside your ONDA stations. Turn **My stations only** **ON** if you want to hide the original stations and keep **only your ONDA stations** on the wheel *(takes effect on next game launch)*.
- **Wheel & playback:** Manage station order, shuffle, renaming, startup station, indoor/club ambient radio, and live track queueing (up to 100 tracks per batch). When connected, ONDA displays **Game running** in the bottom bar.
- **Seamless PC ↔ Game resume:** Music playing on PC automatically hands off where you left off when you enter the game and resumes on PC when the game closes.
- **Volume:** While connected to the game, volume is controlled in-game and via `volume_gain` in `%LOCALAPPDATA%\OndaRadio\RadioPlugin.json` (default `0.50`). Desktop volume and audio device are restored automatically on disconnect.

---

## Accounts, Library Sync & Features

- **Local files (100% offline):** Add local audio files or folders (`MP3`, `FLAC`, `WAV`, `M4A`, `AAC`, `OGG`, `AIFF`, `WMA`) from **Local files** and click **Add to radio** to play them in game with embedded album covers and real-time beat reactions. Switch **Settings → Usage mode** to **Local files only** to use ONDA completely offline without signing in.
- **Google (ONDA account):** Required for cloud playlists, catalog search, YouTube/public playlist imports, and online radio sync. *(During sign-in, a temporary local callback page briefly opens on `http://localhost:5173` — close it once ONDA confirms.)*
- **Spotify (no password, no subscription needed):** Open **Settings → Spotify account → Link Spotify** and confirm the pairing code on `spotify.com/pair`. Includes two-way sync for Liked Songs, editable playlists, and sidebar folders, with automatic lossless FLAC playback matching.
- **TIDAL:** Click **Link TIDAL** and confirm in your browser for full Liked Songs, playlists, and two-way folder sync (enable write sync in **Settings** if read-only).
- **Apple Music:** Paste any **public** `music.apple.com/.../playlist/...` link in **Library → Import URL** or **Radio → Add station** to import and auto-sync it with your radio or Spotify/TIDAL account.
- **Sidebar & Library:** Organize playlists with folders (drag & drop), pin favorites below **Liked Songs**, filter/sort large playlists (up to 10,000 tracks per station), multi-select tracks, and refresh **Home** recommendations anytime.
- **Audio quality & output:** Switch Windows output devices live from the player bar (or leave **Windows default**). In **Settings → Audio quality**, **Hi-Res Lossless** requests the highest available stream (`Hi-Res FLAC` → `Lossless FLAC` → `High AAC` → `Standard AAC`).
- **Discord Activity:** Enabled by default (shows track, artist, cover art, and progress bar); toggle off anytime in **Settings → Discord Activity**.

---

## Keyboard Shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl + K` | Search |
| `Ctrl + L` | Library |
| `Ctrl + M` | Mini player (always-on-top & shuffle) |
| `Space` | Play / Pause |
| `Left` / `Right` | Adjust desktop volume in 1% steps above 1% and 0.1% fine steps below 1% (0.9% down to 0%; hold to step) |
| `Ctrl + Left` / `Ctrl + Right` | Previous / Next track |
| `Esc` | Back |

*(Drag any empty area of the top bar to move the window; double-click to maximize; middle-click in a list to auto-scroll.)*

---

## Updates, Local Data & Privacy

- **Signed Auto-Updates:** ONDA checks signed GitHub releases on startup (ECDSA P-256 + SHA-256 verification + `--verify-installation` with automatic rollback). Close the game and restart from **Settings** to apply updates.
- **User Data Location:** The install folder stays clean — settings, `RadioPlugin.json`, caches, artwork, DPAPI-encrypted sessions, and logs live in:
  ```text
  %LOCALAPPDATA%\OndaRadio
  ```
  Moving or updating the `ONDA.exe` folder keeps all your settings and stations intact (older layouts migrate automatically once). Sign out from **Account** on shared PCs.

---

## Building from Source (Open-Source Launcher)

**Prerequisites:** Windows 10/11 `x64` and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (WPF Desktop workload).

```powershell
# Build (Release x64)
dotnet build desktop/RadioMixer/RadioMixer.csproj -c Release -p:OndaPublicBuild=true

# Publish self-contained executable
dotnet publish desktop/RadioMixer/RadioMixer.csproj -c Release -r win-x64 --self-contained true -p:OndaPublicBuild=true -o ./out

# Verify initialization (exit code 0)
./out/ONDA.exe --verify-installation
```

> **Note:** Open-source builds (`-p:OndaPublicBuild=true`) contain the C# / WPF launcher (`RadioMixer`, `Personal`, `Updates`, `AccessPage`) without the hosted service URL or closed-source native components. For ready-to-use streaming and in-game radio, download **`ONDA-Windows-x64.zip`** from **GitHub Releases**.

---

## Security & License

- **Security:** See [SECURITY.md](SECURITY.md) for supported versions, vulnerability reporting, and release verification.
- **License:** Open-source C# / WPF launcher source code is under the [MIT License](LICENSE). Pre-built closed-source native binaries in official releases are distributed separately under their own terms.
- **Third-Party Licenses:** `desktop/Distribution/README.txt`, `desktop/Distribution/Licenses/`, `desktop/RadioMixer/Assets/Fonts/`, and `desktop/RadioMixer/Assets/Lucide-LICENSE.txt`.
