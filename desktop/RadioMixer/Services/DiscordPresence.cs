namespace RadioMixer.Services;

// UI events only update the most recent snapshot. A single lazy background
// worker owns the native handle and coalesces rapid changes while seeking.
internal sealed class DiscordPresence : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<IDiscordIpc> _open;
    private readonly int _debounceMs, _retryMs, _pollMs, _transitionMs;
    private Thread? _worker;
    private DiscordTrack? _track;
    private string? _language;
    private long _observedAt, _revision, _holdUntil;
    private long _sampleId, _advancedAt;
    private double _lastPosition;
    private bool _closing;

    internal DiscordPresence(Func<IDiscordIpc>? open = null, int debounceMs = 600, int retryMs = 5000,
        int pollMs = 1000, int transitionMs = 15000)
    {
        _open = open ?? (() => new DiscordIpc());
        _debounceMs = debounceMs;
        _retryMs = retryMs;
        _pollMs = pollMs;
        _transitionMs = transitionMs;
    }

    // Keep only an already published activity. Do not send the old track again
    // after a reconnect, and do not extend the deadline on repeated radio polls.
    internal void HoldForNextTrack()
    {
        lock (_gate) BeginTransition();
    }

    private void BeginTransition()
    {
        if (_closing || _track == null) return;
        _track = null;
        _sampleId = 0;
        _holdUntil = Environment.TickCount64 + _transitionMs;
        ++_revision;
        Monitor.Pulse(_gate);
    }

    internal void Update(DiscordTrack? track)
    {
        lock (_gate)
        {
            if (_closing) return;
            long now = Environment.TickCount64;
            if (track is { DurationSeconds: > 0 } && track.PositionSeconds >= track.DurationSeconds)
            {
                BeginTransition();
                return;
            }
            // WASAPI can remain in Playing while the streaming decoder outputs
            // silence and its clock is frozen. Hide once, until time moves again.
            if (track == null) _sampleId = 0;
            else if (_sampleId != track.Id || _lastPosition != track.PositionSeconds)
            {
                _sampleId = track.Id;
                _lastPosition = track.PositionSeconds;
                _advancedAt = now;
            }
            else if (now - _advancedAt >= 2000) track = null;
            if (track == null && _track == null && _holdUntil == 0) return;
            if (track != null && _track != null && _language == Loc.Code &&
                Continuous(_track, track, (now - _observedAt) / 1000d)) return;

            _holdUntil = 0;
            _track = track;
            _language = Loc.Code;
            _observedAt = now;
            ++_revision;
            if (_worker == null)
            {
                _worker = new Thread(Run) { IsBackground = true, Name = "ONDA Discord RPC" };
                _worker.Start();
            }
            else Monitor.Pulse(_gate);
        }
    }

    internal static bool Continuous(DiscordTrack last, DiscordTrack next, double elapsed) =>
        last.Id == next.Id && last.Title == next.Title && last.Artist == next.Artist &&
        last.Album == next.Album && last.Cover == next.Cover &&
        Math.Abs(last.DurationSeconds - next.DurationSeconds) < 1 &&
        Math.Abs(last.PositionSeconds + elapsed - next.PositionSeconds) < 2;

    private void Run()
    {
        IDiscordIpc? ipc = null;
        int slot = 0;
        long sent = -1, retryAt = 0;

        void Disconnect(bool clear)
        {
            if (ipc == null) return;
            try
            {
                if (clear && sent >= 0) ipc.Send(DiscordActivity.Frame(null, DateTimeOffset.UtcNow));
            }
            finally
            {
                ipc.Dispose();
                ipc = null;
                sent = -1;
            }
        }

        try
        {
            while (true)
            {
                DiscordTrack? snapshot;
                long revision, observed;
                bool holding = false;
                lock (_gate)
                {
                    if (_closing) break;
                    snapshot = _track;
                    revision = _revision;
                    observed = _observedAt;
                    if (snapshot == null && ipc == null)
                    {
                        Monitor.Wait(_gate);
                        continue;
                    }
                    if (snapshot == null)
                    {
                        long remaining = _holdUntil - Environment.TickCount64;
                        if (remaining > 0 && sent >= 0)
                        {
                            if (Monitor.Wait(_gate, (int)Math.Min(remaining, _pollMs))) continue;
                            holding = Environment.TickCount64 < _holdUntil;
                        }
                        if (!holding) _holdUntil = 0;
                    }
                    else
                    {
                        long now = Environment.TickCount64;
                        long due = Math.Max(observed + _debounceMs, retryAt);
                        if (sent == revision || due > now)
                        {
                            int delay = sent == revision ? _pollMs : (int)Math.Min(due - now, _retryMs);
                            if (Monitor.Wait(_gate, delay)) continue;
                        }
                    }
                }

                // Recheck the latest snapshot after each wait or handshake. Never
                // publish a buffered track if the user paused during connection.
                if (holding)
                {
                    // Answer PINGs on the same connection while audio opens.
                    if (!ipc!.Poll()) Disconnect(false);
                    continue;
                }
                if (snapshot == null)
                {
                    Disconnect(true);
                    retryAt = 0;
                    continue;
                }
                if (ipc == null)
                {
                    if (Environment.TickCount64 < retryAt) continue;
                    ipc = _open();
                    if (!ipc.Connect(ref slot))
                    {
                        Disconnect(false);
                        retryAt = Environment.TickCount64 + _retryMs;
                    }
                    continue;
                }
                if (!ipc.Poll())
                {
                    Disconnect(false);
                    retryAt = Environment.TickCount64 + _retryMs;
                    continue;
                }
                if (sent == revision || Environment.TickCount64 < observed + _debounceMs) continue;

                double elapsed = (Environment.TickCount64 - observed) / 1000d;
                double position = snapshot.PositionSeconds + elapsed;
                // A seek near the end or a slow handshake can outlive the song.
                // Serializing an expired timestamp would send an explicit clear.
                if (position >= snapshot.DurationSeconds)
                {
                    lock (_gate)
                    {
                        if (_revision == revision) BeginTransition();
                    }
                    continue;
                }
                var frame = DiscordActivity.Frame(snapshot with { PositionSeconds = position }, DateTimeOffset.UtcNow);
                lock (_gate)
                {
                    if (_closing || _revision != revision) continue;
                }
                if (ipc.Send(frame)) sent = revision;
                else
                {
                    Disconnect(false);
                    retryAt = Environment.TickCount64 + _retryMs;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            // A missing optional module in a development build must not interrupt playback.
            System.Diagnostics.Debug.WriteLine("ONDA Discord RPC: " + ex.GetType().Name);
        }
        finally { Disconnect(true); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
            _track = null;
            Monitor.Pulse(_gate);
        }
        // Never hold the window open for a delayed Discord handshake.
        _worker?.Join(150);
    }
}
