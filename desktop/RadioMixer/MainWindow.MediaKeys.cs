using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace RadioMixer;

public partial class MainWindow
{
    // Values match the Windows APPCOMMAND_MEDIA_* constants.
    private enum MediaAction { Next = 11, Previous = 12, Stop = 13, Toggle = 14, Play = 46, Pause = 47 }
    private enum MediaRoute { Keyboard, Command, AppCommand, HotKey, SystemControls }
    private const int MediaHotKeyBase = 0x5240;
    private static readonly (MediaAction Action, uint Key)[] MediaKeys =
    [
        (MediaAction.Next, 0xB0), (MediaAction.Previous, 0xB1),
        (MediaAction.Stop, 0xB2), (MediaAction.Toggle, 0xB3)
    ];

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);

    private nint _mediaWindow;
    private bool _mediaListening;
    private readonly HashSet<int> _registeredMediaKeys = [];
    private (MediaAction Action, MediaRoute Route, long Time)? _lastMediaInput;
    private WindowsMediaSession? _windowsMedia;
    private CancellationTokenSource? _smtcCoverTask;
    private string? _smtcCoverKey;
    private bool _smtcActive;

    private bool HasMediaSession => !(_shutting || _signingIn) &&
        ((GameIntegrationEnabled ? _link.Current : null) is { Tuned: true } live
            ? !live.RequiresAuth || (live.Authorized && _api.SignedIn)
            : !GameAudio && CanPlayOnDesktop(_current) && (_player.Open || _loadingAudio != null || _resolvingSpotifyAudio != null || HasResumePoint));

    private void ConfigureMediaKeys(HwndSource source)
    {
        _mediaWindow = source.Handle;
        source.AddHook(ReceiveMediaMessage);
        if (!_isolated)
        {
            _windowsMedia = WindowsMediaSession.TryCreate(source.Handle);
            if (_windowsMedia != null)
            {
                _windowsMedia.ButtonPressed += button =>
                {
                    if (_shutting) return;
                    _ = Dispatcher.BeginInvoke(() => HandleSystemMediaButton(button));
                };
                _windowsMedia.SeekRequested += positionMs =>
                {
                    if (_shutting) return;
                    _ = Dispatcher.BeginInvoke(() => HandleSystemMediaSeek(positionMs));
                };
            }
        }
        Activated += (_, _) =>
        {
            if (!_isolated && _windowsMedia?.IsAvailable != true && _mediaListening && _registeredMediaKeys.Count < MediaKeys.Length)
                RegisterMediaKeys();
        };
        void Bind(RoutedCommand cmd, MediaAction action) =>
            CommandBindings.Add(new CommandBinding(cmd,
                (_, e) => e.Handled = HandleMediaAction(action, MediaRoute.Command),
                (_, e) => e.CanExecute = CanUseMediaKeys));
        Bind(MediaCommands.NextTrack, MediaAction.Next);
        Bind(MediaCommands.PreviousTrack, MediaAction.Previous);
        Bind(MediaCommands.TogglePlayPause, MediaAction.Toggle);
        Bind(MediaCommands.Play, MediaAction.Play);
        Bind(MediaCommands.Pause, MediaAction.Pause);
        Bind(MediaCommands.Stop, MediaAction.Stop);
        SyncWindowsMediaSession(forceTimeline: true);
    }

    private void DisposeWindowsMediaSession()
    {
        CancelWindowsMediaCover();
        _smtcCoverKey = null;
        _smtcActive = false;
        _windowsMedia?.Dispose();
        _windowsMedia = null;
    }

    private void CancelWindowsMediaCover()
    {
        var previous = _smtcCoverTask;
        _smtcCoverTask = null;
        if (previous == null) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
        try { previous.Dispose(); } catch (ObjectDisposedException) { }
    }

    private void HandleSystemMediaButton(MediaSessionButton button)
    {
        if (_shutting || _choosingUsageMode) return;
        MediaAction action = button switch
        {
            MediaSessionButton.Play => MediaAction.Play,
            MediaSessionButton.Pause => MediaAction.Pause,
            MediaSessionButton.Stop => MediaAction.Stop,
            MediaSessionButton.Next => MediaAction.Next,
            MediaSessionButton.Previous => MediaAction.Previous,
            _ => MediaAction.Toggle
        };
        HandleMediaAction(action, MediaRoute.SystemControls);
    }

    private void HandleSystemMediaSeek(long positionMs)
    {
        if (_shutting || _choosingUsageMode || _link.Connected || !CanScrubDesktop) return;
        long total = _resumePoint?.DurationMs ?? _player.Duration;
        if (total <= 0) return;
        long clamped = Math.Clamp(positionMs, 0, Math.Max(0, total - 1));
        Progress.Value = Math.Clamp((double)clamped / total, 0, 1);
        SeekDesktop();
    }

    private void SyncWindowsMediaSession(bool forceTimeline = false)
    {
        if (_windowsMedia is not { IsAvailable: true } smtc) return;
        var live = GameIntegrationEnabled ? _link.Current : null;
        bool active = _ready && !_shutting && !_signingIn && !_choosingUsageMode && _awaitingGame == null && HasMediaSession &&
            (live == null ? _current != null : live is { Tuned: true });
        if (!active)
        {
            if (_smtcActive)
            {
                _smtcActive = false;
                CancelWindowsMediaCover();
                _smtcCoverKey = null;
                smtc.Clear();
            }
            return;
        }

        bool reactivated = !_smtcActive;
        _smtcActive = true;
        bool liveLoading = live is { Tuned: true, Id: 0 };
        var song = liveLoading ? null : _current;
        string station = live?.StationId == LocalStationId ? LocalStationName
            : live?.Station is { Length: > 0 } st ? StationLabel(live.StationId, st) : "";
        string title = song?.Title is { Length: > 0 } songTitle ? songTitle
            : live?.Title is { Length: > 0 } liveTitle ? liveTitle
            : station.Length > 0 ? station : "ONDA";
        string artist = song?.Artist is { Length: > 0 } songArtist ? songArtist
            : live?.Artist is { Length: > 0 } liveArtist ? liveArtist
            : station.Length > 0 ? station : "ONDA";
        string album = song?.Album is { Length: > 0 } songAlbum ? songAlbum
            : station.Length > 0 ? station
            : song?.IsLocal == true ? Loc.T("LocalFiles") : "ONDA";
        string cover = song?.Cover is { Length: > 0 } songCover ? songCover
            : live?.Cover is { Length: > 0 } liveCover ? Format.AlbumSlug(liveCover) : "";

        bool loading = _loadingAudio != null || _resolvingSpotifyAudio != null || liveLoading;
        bool playing = live != null ? !live.Paused : (_player.IsPlaying || _loadingAudio != null || _resolvingSpotifyAudio != null);
        bool canToggle = live != null || (_loadingAudio == null && _resolvingSpotifyAudio == null);
        bool canPrev = live != null || _queue.Count > 0;
        bool canNext = live != null || _queueIndex + 1 < _queue.Count || PendingQueueLoad != null ||
            (DesktopShuffle && (_queue.Count > 1 || _queue.Count == 1 && _queue[0].Id != _current?.Id));
        var status = loading && !playing ? MediaSessionPlaybackStatus.Changing
            : playing ? MediaSessionPlaybackStatus.Playing
            : MediaSessionPlaybackStatus.Paused;

        // Keep both Play and Pause enabled whenever toggle is allowed so Bluetooth
        // AVRCP headsets and Sony Sound Connect never have commands dropped by Windows.
        smtc.UpdateState(enabled: true, status, canPlay: canToggle, canPause: canToggle,
            canStop: live == null, canPrevious: canPrev, canNext: canNext);

        bool coverChanged = reactivated || !string.Equals(_smtcCoverKey, cover, StringComparison.Ordinal);
        smtc.UpdateMetadata(title, artist, album, clearThumbnail: coverChanged);
        if (coverChanged)
        {
            CancelWindowsMediaCover();
            _smtcCoverKey = cover;
            if (cover.Length > 0)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(Life);
                _smtcCoverTask = cts;
                _ = LoadWindowsMediaThumbnailAsync(cover, cts.Token);
            }
        }

        long posMs = live?.PositionMs ?? (HasResumePoint ? _resumePoint?.PositionMs : null) ?? (_player.Open ? _player.Position : 0);
        long durMs = live is { DurationMs: > 0 } ? live.DurationMs
            : _player.Open ? _player.Duration
            : HasResumePoint && _resumePoint is { DurationMs: > 0 } mark ? mark.DurationMs
            : (song?.Seconds ?? 0) * 1000L;
        if (durMs > 0)
            smtc.UpdateTimeline(posMs, durMs, canSeek: live == null && CanScrubDesktop, isPlaying: playing, force: forceTimeline || reactivated);
    }

    private void SyncWindowsMediaTimeline(long positionMs, long durationMs, bool force = false)
    {
        if (!_smtcActive || _windowsMedia is not { IsAvailable: true } smtc || durationMs <= 0) return;
        var live = GameIntegrationEnabled ? _link.Current : null;
        bool playing = live != null ? !live.Paused : (_player.IsPlaying || _loadingAudio != null || _resolvingSpotifyAudio != null);
        smtc.UpdateTimeline(positionMs, durationMs, canSeek: live == null && CanScrubDesktop, isPlaying: playing, force: force);
    }

    private async Task LoadWindowsMediaThumbnailAsync(string cover, CancellationToken token)
    {
        byte[]? bytes;
        try
        {
            bytes = await Covers.GetRawBytesAsync(cover, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (token.IsCancellationRequested || bytes is not { Length: >= 8 }) return;
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_shutting || token.IsCancellationRequested || !_smtcActive ||
                    !string.Equals(_smtcCoverKey, cover, StringComparison.Ordinal))
                    return;
                _windowsMedia?.UpdateThumbnail(bytes);
            });
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
    }

    // Request just the transport keys for a live session. When Windows SMTC is
    // active, let the OS route media keys, Bluetooth AVRCP, and companion apps
    // natively instead of hijacking global VK_MEDIA hotkeys from other apps.
    private void UpdateMediaKeys()
    {
        RefreshTaskbarTransport();
        SyncWindowsMediaSession();
        bool enabled = HasMediaSession;
        if (_mediaWindow == 0 || _mediaListening == enabled) return;
        _mediaListening = enabled;
        if (_isolated) return;
        if (_windowsMedia?.IsAvailable == true)
        {
            if (_registeredMediaKeys.Count > 0) ReleaseMediaKeys();
            return;
        }
        if (enabled) RegisterMediaKeys();
        else ReleaseMediaKeys();
    }

    private void ReleaseMediaKeys()
    {
        foreach (int id in _registeredMediaKeys) UnregisterHotKey(_mediaWindow, id);
        _registeredMediaKeys.Clear();
    }

    private void RegisterMediaKeys()
    {
        const uint noRepeat = 0x4000;
        foreach (var (action, key) in MediaKeys)
        {
            int id = MediaHotKeyBase + (int)action;
            if (!_registeredMediaKeys.Contains(id) && RegisterHotKey(_mediaWindow, id, noRepeat, key))
                _registeredMediaKeys.Add(id);
        }
    }

    private nint ReceiveMediaMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int wmAppCommand = 0x0319, wmHotKey = 0x0312;
        if (message == wmAppCommand)
        {
            var action = (MediaAction)((lParam.ToInt64() >> 16) & 0x0FFF);
            if (Enum.IsDefined(action) && HandleMediaAction(action, MediaRoute.AppCommand))
            {
                handled = true;
                return 1;
            }
        }
        else if (message == wmHotKey && _registeredMediaKeys.Contains((int)wParam) && HasMediaSession)
        {
            handled = HandleMediaAction((MediaAction)((int)wParam - MediaHotKeyBase), MediaRoute.HotKey);
        }
        return 0;
    }

    private bool CanUseMediaKeys => HasMediaSession ||
        (!_shutting && !_signingIn && !GameAudio && CanPlayOnDesktop(_current) && _current != null && !Overlay.IsVisible);

    private bool HandleMediaKey(KeyEventArgs e)
    {
        MediaAction? action = (e.Key == Key.System ? e.SystemKey : e.Key) switch
        {
            Key.MediaNextTrack => MediaAction.Next,
            Key.MediaPreviousTrack => MediaAction.Previous,
            Key.MediaPlayPause => MediaAction.Toggle,
            Key.MediaStop => MediaAction.Stop,
            _ => null
        };
        return action.HasValue && (e.IsRepeat ? CanUseMediaKeys : HandleMediaAction(action.Value, MediaRoute.Keyboard));
    }

    private bool HandleMediaAction(MediaAction action, MediaRoute route)
    {
        if (!CanUseMediaKeys) return false;
        // A driver can send a key plus WM_APPCOMMAND for one physical press.
        // Two separate presses from the same route must still skip two tracks.
        long now = Environment.TickCount64;
        if (_lastMediaInput is { } last && last.Action == action && last.Route != route && now - last.Time < 150)
            return true;
        _lastMediaInput = (action, route, now);
        Safe(() =>
        {
            bool playing = _link.Current is { } state ? !state.Paused : _player.IsPlaying || _loadingAudio != null;
            switch (action)
            {
                case MediaAction.Next: Advance(1); break;
                case MediaAction.Previous: Advance(-1); break;
                case MediaAction.Stop when !_link.Connected: StopDesktop(); NowPlaying(true); break;
                case MediaAction.Stop:
                case MediaAction.Pause: if (playing) TogglePlayback(); break;
                case MediaAction.Play: if (!playing) TogglePlayback(); break;
                case MediaAction.Toggle: TogglePlayback(); break;
            }
        });
        return true;
    }
}
