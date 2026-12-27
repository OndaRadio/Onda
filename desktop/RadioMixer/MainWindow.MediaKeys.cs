using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace RadioMixer;

public partial class MainWindow
{
    // Values match the Windows APPCOMMAND_MEDIA_* constants.
    private enum MediaAction { Next = 11, Previous = 12, Stop = 13, Toggle = 14, Play = 46, Pause = 47 }
    private enum MediaRoute { Keyboard, Command, AppCommand, HotKey }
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

    private bool HasMediaSession => !(_shutting || _signingIn) &&
        (_link.Current is { Tuned: true } live
            ? !live.RequiresAuth || (live.Authorized && _api.SignedIn)
            : !GameAudio && CanPlayOnDesktop(_current) && (_player.Open || _loadingAudio != null || HasResumePoint));

    private void ConfigureMediaKeys(HwndSource source)
    {
        _mediaWindow = source.Handle;
        source.AddHook(ReceiveMediaMessage);
        Activated += (_, _) =>
        {
            if (!_isolated && _mediaListening && _registeredMediaKeys.Count < MediaKeys.Length)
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
    }

    // Request just the transport keys for a live session. Other applications
    // retain any registrations they already own. Never hook ordinary keystrokes.
    private void UpdateMediaKeys()
    {
        RefreshTaskbarTransport();
        bool enabled = HasMediaSession;
        if (_mediaWindow == 0 || _mediaListening == enabled) return;
        _mediaListening = enabled;
        if (_isolated) return;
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
