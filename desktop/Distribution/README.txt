ONDA   /   WINDOWS x64
Community: https://fluxer.gg/ivpIfzDR

Extract the entire archive to a writable folder under your Windows account,
then launch ONDA.exe. TIDAL integration is built directly into the launcher
and activates when you link an account or when ONDA restores your saved
profile.

If RadioPlugin.json does not exist yet, ONDA creates it on first launch inside
%LOCALAPPDATA%\OndaRadio from RadioPlugin.defaults.json. The installation
folder stays clean: moving the folder containing ONDA.exe preserves your
sign-ins, settings, and radio stations.

If you have an existing shortcut to an older launcher, update it to point to
ONDA.exe. You may extract into your existing folder or into a brand-new
folder: on first launch, ONDA automatically migrates previous data once into
%LOCALAPPDATA%\OndaRadio without overwriting newer files.

ACCOUNTS & LIBRARY SYNC

Click Sign in with Google and choose the same account you use on the ONDA
website to access your playlists. The ONDA sign-in page may open on
localhost:5173 — this is a temporary local callback page on your PC. Continue
only if you initiated the sign-in. Once ONDA confirms, close the browser tab
and return to the app. If the login expires, start a new sign-in from the
launcher. You can search tracks, import playlists, and send music to the
in-game radio. The service checks track availability for each playback.

You can use ONDA with Google alone. Once signed in, you can link Spotify or
TIDAL from your account menu. To switch services, unlink the current one first.
ONDA waits for Google sign-in before restoring a saved library.

If you are upgrading from one of the earliest builds, you may see "Sign in
from the ONDA site". Choose "Use site Google" to continue. ONDA preserves
your stations and keeps a backup of the previous settings in
RadioPlugin.json.previous.

Already have TIDAL?
Choose Link TIDAL account and confirm in your browser to see Liked Songs and
your account playlists in the sidebar. If your profile is read-only, you can
enable write sync in Settings. Stations saved for the in-game radio live under
Stations (and can be renamed or kept separate across different accounts).

Have Spotify?
Open Settings -> Profile & connections -> Spotify account (or the Account
menu) and click Link Spotify: ONDA opens spotify.com/pair in your browser with
a pairing code without ever asking for your password. Once linked, your
"Liked Songs (Spotify)" and all your Spotify playlists appear in the sidebar
with artwork and local caching.
- Lossless playback: clicking any Spotify track automatically matches it
  (via ISRC and metadata) to the lossless catalog for playback on Windows or
  on the in-game radio.
- Two-way sync: the heart (Like) and "+" buttons update your Liked Songs and
  editable Spotify playlists in real time (including creating new playlists).
  If a track does not exist on Spotify, ONDA notifies you clearly.
- In-game Radio & public links: add "Liked Songs (Spotify)" or any Spotify
  playlist to the radio wheel from Stations -> Add station (or open a public
  open.spotify.com/playlist/... link via Open by ID / URL). Changes to your
  Spotify playlists sync automatically with your radio station.

LISTENING, SEARCH & LARGE PLAYLISTS

On Home, you will find ONDA Radio recommendations. Suggestions refresh on
startup; click Refresh recommendations anytime while listening.

You can pin playlists in the sidebar to keep them right below Liked Songs
(Liked Songs stays hidden until you like your first track).

Search covers tracks, artists, albums, and playlists. Large playlists load in
pages (and radio stations support up to 10,000 tracks). If loading is
interrupted, Retry resumes from the first missing page while keeping your
active filter. On PC you can press Play while pages are still arriving; the
queue continues updating if you switch views and keeps the filter you selected
when playback started. Select multiple tracks to use the compact selection bar
above the player (add to playlist, remove from editable playlists, or deselect),
or drag single or selected tracks directly onto a sidebar playlist.

In Liked Songs and large playlists, ONDA immediately displays cover art cached
locally and prefetches artwork for nearby rows as you scroll. New artwork
requires an internet connection.

If a track fails to play, click Details in the notification or open Settings
-> Audio Playback and copy the diagnostic code using the icon next to the
message. Personal profile data is never included in the code.

DISCORD ACTIVITY

Open Discord for Windows and play a track on PC or on the in-game radio. When
sharing is enabled, ONDA shows the track title, artist, album artwork, and
playback progress bar on your Discord profile. Activity clears automatically
when paused or stopped.

Discord sharing is enabled by default. You can turn it off in Settings ->
Discord Activity. To listen privately, disable it before starting playback.

GAME CONNECTION (VODKA / LARP / DARNER / OTHER PORTALS)

ONDA supports x64 portals and compatibility layers (Vodka, LARP, Darner,
Victory, XCL, Foxhound, Kelvaroq, and future portals). Choose the method that
matches your portal:

1) VODKA (or portals with an automatic mods / plugins folder):
   Open Settings -> Game & radio -> In-game plugin (Auto-loader) and click
   "Install", selecting your portal folder (e.g. vodka-win64 or its
   mods/plugins folder). ONDA copies OndaRadioLoader.dll, removes any stale
   duplicate copies of RadioPlugin.dll from mods/, and writes the automatic
   path to RadioPlugin.dll (with a Windows Registry fallback if you later move
   the ONDA folder). Launch the game: the radio connects automatically.

2) LARP, DARNER & OTHER PORTALS (Direct connect without copying DLLs):
   - If the game is already running: click "Connect to game" in ONDA's bottom
     bar, or click "Connect now" in Settings -> Game & radio -> Direct connect.
   - Before launching the game: click "Wait for game" in Settings and then
     start the game from your portal; ONDA automatically connects as soon as
     the game starts (up to 5 minutes wait).
   - For manual access, click "DLL" to open the folder containing
     RadioInjector.exe, OndaRadioLoader.dll, and RadioPlugin.dll.

3 GOLDEN RULES TO AVOID ERRORS:
   1. Extract the ENTIRE ZIP before launching ONDA.exe: never run it directly
      from inside the compressed archive and never move ONDA.exe alone onto
      your Desktop without RadioPlugin.dll, OndaRadioLoader.dll, and
      RadioInjector.exe (if a file is missing, check your antivirus quarantine
      and extract the ZIP again).
   2. NEVER manually copy RadioPlugin.dll into the game folder or mods/: keep
      RadioPlugin.dll next to ONDA.exe and use "Install" (Auto-loader) or
      "Connect now".
   3. If your portal runs as Administrator: when clicking "Connect now" or
      "Connect to game", ONDA detects the Windows elevation boundary and
      offers "Retry as Administrator" to elevate only RadioInjector.exe
      without restarting ONDA.

When the radio is connected to the game, ONDA displays "Game running" in the
bottom bar.

The Stations page manages up to 16 stations on the native Radio Wheel,
including station order, shuffle, renaming, and startup station. Configuration
changes take effect on the next game launch. In game, choose your station from
the native Radio Wheel. Select any track on Windows to send it directly to the
game (up to 100 tracks per batch). The progress bar follows the in-game radio,
and toggling Shuffle updates the next unqueued pick while keeping
already-buffered audio intact.

The Windows volume slider and audio output selector hide while connected to
the game: the plugin uses volume_gain in RadioPlugin.json (inside
%LOCALAPPDATA%\OndaRadio), defaulting to 0.50. Your previous desktop volume
and custom audio output device are restored when disconnecting.
On PC, use the audio output button next to Queue and Volume to switch output
devices mid-track, or leave Windows default selected to follow system switches
live. In Settings -> Audio quality, leave Hi-Res Lossless enabled to request
the highest available source (tried in order: Hi-Res FLAC, Lossless FLAC, High
AAC, Standard AAC). Quality changes take effect on the next track on PC and on
the next launch in game.

On Windows, playback starts as soon as the first audio blocks arrive while the
rest streams into memory. Seeking ahead waits briefly if that segment is still
downloading; switching tracks cancels the previous transfer immediately.

Next to the track title and in the mini player you can see the active audio
format (exact bit depth and sample rate for FLAC, e.g. 24-bit / 96 kHz, or
sample rate and estimated average bitrate indicated by ~ for AAC). Windows may
adapt output format to your audio device settings.

WINDOW CONTROLS & KEYBOARD SHORTCUTS

Drag any empty area of the top bar to move the window; double-click to
maximize or restore. Middle-click inside a list and move the pointer
vertically to auto-scroll; press Esc or click again to stop.

Ctrl + K     Search                    Ctrl + L     Library
Ctrl + M     Mini player (with always-on-top pin and shuffle)
Space        Play / Pause
Left / Right Adjust ONDA volume by 1%
Ctrl + Right Next track                Ctrl + Left  Previous track
Esc          Back

Volume percentage is also visible in the mini player. Hold Left/Right to step
continuously. Inside text fields and on the seek bar, arrow keys move the
cursor normally. During in-game playback, volume is controlled by the game and
the plugin.

UPDATES AND DATA STORAGE

The launcher checks the signed update channel on startup. When a verified
update is ready, close the game and restart from Settings. Updates verify
ECDSA P-256 signatures, SHA-256 hashes for all release binaries, and run
--verify-installation with automatic rollback on any failure.

The installation directory stays clean and contains only application files:
configuration (RadioPlugin.json and settings), playback history, caches,
artwork, encrypted login/session files, and logs (RadioPlugin.log and
RadioInjector.log) are all stored in your Windows user profile under:
%LOCALAPPDATA%\OndaRadio

Because of this separation, updating or moving the folder containing ONDA.exe
preserves your sign-ins, settings, and radio stations. On first launch after
upgrading from an older layout (data in an old install folder or in
%LOCALAPPDATA%\RadioMixer), ONDA performs a one-time migration into
%LOCALAPPDATA%\OndaRadio without overwriting existing files.

Use the Account menu to sign out before leaving a shared PC. Local favorites
and radio history belong to your Windows user profile. Google sign-in and
cloud playlists use the ONDA web service; the in-game plugin receives only a
short-lived playback grant. If you use multiple profiles on a shared PC, sign
out of each one separately.
