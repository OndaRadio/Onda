using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Services.Spotify;

/// Real-time Spotify Dealer WebSocket push client (2026 zero-subscribe protocol).
/// Connects strictly to allowlisted wss://*-dealer.spotify.com:443 hosts, validates the
/// initial Spotify-Connection-Id handshake, maintains 25s ping / 15s pong keepalives,
/// silently rotates every ~50 minutes before OAuth access_token expiry, and dispatches
/// debounced CollectionChanged / RootlistChanged / PlaylistChanged events.
internal sealed class SpotifyDealer : IDisposable
{
    internal const int MaxMessageBytes = 256 * 1024;
    private const int ReceiveChunkBytes = 16 * 1024;
    private const int MaxFragmentsPerMessage = 64;
    private const int MaxWatchedPlaylists = 10_000;
    private const int MaxPendingPlaylistDebounces = 256;
    private static readonly TimeSpan ForcedTokenRefreshCooldown = TimeSpan.FromSeconds(60);

    private static readonly ReadOnlyMemory<byte> PingPayloadBytes = Encoding.UTF8.GetBytes("{\"type\":\"ping\"}");
    private static readonly int[] BackoffSeconds = [2, 5, 10, 20, 45];

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan MaxConnectionLifetime = TimeSpan.FromMinutes(50);
    private static readonly TimeSpan MinRotationLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TokenExpirySafetyMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MinTokenRemainingBeforeConnect = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ProactiveRefreshThreshold = TimeSpan.FromMinutes(20);

    private static readonly TimeSpan HealthySessionResetThreshold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CollectionDebounce = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RootlistDebounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PlaylistDebounce = TimeSpan.FromMilliseconds(350);

    private readonly SpotifySession _session;
    private readonly object _lifecycleGate = new();
    private readonly object _debounceGate = new();
    private readonly object _watchedGate = new();

    private sealed record PlaylistDebounceToken(string Key, long Gen);

    private Timer? _collectionTimer;
    private Timer? _rootlistTimer;
    private long _collectionGen;
    private long _rootlistGen;
    private long _playlistGenSeq;
    private readonly Dictionary<string, (Timer Timer, long Gen)> _playlistTimers = new(StringComparer.Ordinal);

    private HashSet<string> _watchedPlaylists = new(StringComparer.Ordinal);
    private bool _watchedPlaylistsConfigured;

    private CancellationTokenSource? _runCts;
    private bool _collectionPending;
    private bool _rootlistPending;
    private bool _stopped = true;
    private bool _debouncesDisposed;
    private bool _disposed;
    private volatile bool _isConnected;

    public SpotifyDealer(SpotifySession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _session.SessionExpired += OnSessionExpired;
    }

    public bool IsConnected => _isConnected;

    public event Action? Connected;
    public event Action? Disconnected;
    public event Action? CollectionChanged;
    public event Action? RootlistChanged;
    public event Action<string>? PlaylistChanged;

    public override string ToString() => nameof(SpotifyDealer);

    /// Starts the background Dealer WebSocket loop if signed in and not already running.
    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _runCts != null || !_session.IsSignedIn)
                return;

            lock (_debounceGate)
            {
                if (_debouncesDisposed) return;
                _stopped = false;
            }

            var cts = new CancellationTokenSource();
            _runCts = cts;
            _ = Task.Run(() => RunLoopAsync(cts));
        }
    }

    /// Stops the background WebSocket loop and cancels all pending debounced notifications.
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_lifecycleGate)
        {
            cts = _runCts;
            _runCts = null;
            _isConnected = false;
            CancelPendingDebounces(markStopped: true);
        }

        if (cts != null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// Updates the local playlist ID allowlist used to filter incoming hm://playlist/v2/playlist/{id} pushes
    /// (preventing internal virtual playlists such as Liked Songs from triggering spurious playlist refreshes).
    /// Passing null disables local filtering and passes through all valid 22-char Base62 playlist IDs.
    public void UpdateWatchedPlaylists(IEnumerable<string>? playlistIds)
    {
        if (playlistIds == null)
        {
            lock (_watchedGate)
            {
                _watchedPlaylistsConfigured = false;
                _watchedPlaylists.Clear();
            }
            return;
        }

        var next = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in playlistIds)
        {
            if (next.Count >= MaxWatchedPlaylists) break;
            string id = Format.IsSpotifyBase62Id(raw) ? raw : Format.ParseSpotifyPlaylistId(raw);
            if (id.Length == 22)
                next.Add(id);
        }

        lock (_watchedGate)
        {
            _watchedPlaylists = next;
            _watchedPlaylistsConfigured = true;
        }

        lock (_debounceGate)
        {
            if (_debouncesDisposed || _playlistTimers.Count == 0) return;
            List<string>? toRemove = null;
            foreach (string pendingId in _playlistTimers.Keys)
            {
                if (!next.Contains(pendingId))
                    (toRemove ??= []).Add(pendingId);
            }
            if (toRemove != null)
            {
                foreach (string id in toRemove)
                {
                    if (_playlistTimers.Remove(id, out var entry))
                        entry.Timer.Dispose();
                }
            }
        }
    }

    private void OnSessionExpired() => Stop();

    private bool IsCurrentRun(CancellationTokenSource ownCts)
    {
        lock (_lifecycleGate)
            return !_disposed && ReferenceEquals(_runCts, ownCts);
    }

    private void SetDisconnectedAndNotify(CancellationTokenSource ownCts)
    {
        bool shouldNotify = false;
        lock (_lifecycleGate)
        {
            if (ReferenceEquals(_runCts, ownCts) && _isConnected)
            {
                _isConnected = false;
                shouldNotify = !_disposed;
            }
        }

        if (shouldNotify)
            QueueAction(() => SafeInvoke(Disconnected));
    }

    private async Task RunLoopAsync(CancellationTokenSource ownCts)
    {
        CancellationToken runCt = ownCts.Token;
        int backoffAttempt = 0;
        bool forceTokenRefresh = false;
        long lastForcedRefreshTick = 0;

        try
        {
            while (!runCt.IsCancellationRequested && _session.IsSignedIn && IsCurrentRun(ownCts))
            {
                string dealerBaseUrl = "";
                bool handshaked = false;
                bool proactiveRotation = false;

                try
                {
                    DateTimeOffset tokenExpiry = _session.AccessTokenExpiresUtc;
                    bool needFreshToken = forceTokenRefresh ||
                        (tokenExpiry > DateTimeOffset.MinValue &&
                         tokenExpiry - DateTimeOffset.UtcNow < MinTokenRemainingBeforeConnect);

                    if (forceTokenRefresh)
                        lastForcedRefreshTick = Environment.TickCount64;
                    string accessToken = await _session.GetAccessTokenAsync(runCt, forceRefresh: needFreshToken).ConfigureAwait(false);
                    forceTokenRefresh = false;

                    if (!SpotifySession.IsSafeToken(accessToken))
                    {
                        SetDisconnectedAndNotify(ownCts);
                        await DelayBackoffAsync(backoffAttempt, runCt).ConfigureAwait(false);
                        backoffAttempt = Math.Min(backoffAttempt + 1, BackoffSeconds.Length - 1);
                        continue;
                    }

                    dealerBaseUrl = await _session.GetDealerBaseUrlAsync(runCt).ConfigureAwait(false);
                    if (!TryBuildDealerConnectUri(dealerBaseUrl, accessToken, out Uri? wsUri) || wsUri == null)
                    {
                        _session.ReportDealerFailure(dealerBaseUrl);
                        SetDisconnectedAndNotify(ownCts);
                        await DelayBackoffAsync(backoffAttempt, runCt).ConfigureAwait(false);
                        backoffAttempt = Math.Min(backoffAttempt + 1, BackoffSeconds.Length - 1);
                        continue;
                    }

                    accessToken = string.Empty;

                    (handshaked, proactiveRotation, bool stayedHealthy) = await RunSingleConnectionAsync(wsUri, ownCts, runCt).ConfigureAwait(false);
                    wsUri = null;

                    if (proactiveRotation)
                    {
                        // Transparent ~50-minute rotation: reconnect immediately with fresh token and zero backoff.
                        backoffAttempt = 0;
                        forceTokenRefresh = _session.AccessTokenExpiresUtc <= DateTimeOffset.UtcNow + ProactiveRefreshThreshold;
                        continue;
                    }

                    if (stayedHealthy)
                        backoffAttempt = 0;
                    else
                        _session.ReportDealerFailure(dealerBaseUrl);
                }
                catch (OperationCanceledException) when (runCt.IsCancellationRequested)
                {
                    break;
                }
                catch (SpotifyAuthException ex) when (ex.RequiresReauth)
                {
                    SetDisconnectedAndNotify(ownCts);
                    break;
                }
                catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or TimeoutException or OperationCanceledException or SpotifyAuthException or InvalidOperationException or JsonException or InvalidDataException)
                {
                    if (!string.IsNullOrEmpty(dealerBaseUrl) && !handshaked)
                        _session.ReportDealerFailure(dealerBaseUrl);

                    if (!handshaked && ex is WebSocketException)
                    {
                        long nowTick = Environment.TickCount64;
                        if (lastForcedRefreshTick == 0 ||
                            nowTick - lastForcedRefreshTick >= (long)ForcedTokenRefreshCooldown.TotalMilliseconds)
                        {
                            forceTokenRefresh = true;
                        }
                    }
                }

                if (runCt.IsCancellationRequested || !_session.IsSignedIn || !IsCurrentRun(ownCts))
                    break;

                SetDisconnectedAndNotify(ownCts);
                await DelayBackoffAsync(backoffAttempt, runCt).ConfigureAwait(false);
                backoffAttempt = Math.Min(backoffAttempt + 1, BackoffSeconds.Length - 1);
            }
        }
        finally
        {
            lock (_lifecycleGate)
            {
                if (ReferenceEquals(_runCts, ownCts))
                {
                    _runCts = null;
                    _isConnected = false;
                }
            }
            ownCts.Dispose();
        }
    }

    private async Task<(bool Handshaked, bool ProactiveRotation, bool StayedHealthy)> RunSingleConnectionAsync(
        Uri wsUri,
        CancellationTokenSource ownCts,
        CancellationToken runCt)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        try
        {
            ws.Options.SetRequestHeader("User-Agent", $"Spotify/{SpotifySession.AppVersion} {SpotifySession.AppPlatform}/0 (PC desktop)");
        }
        catch (Exception)
        {
            // Safe to proceed with platform default if custom User-Agent is restricted.
        }

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(runCt))
        {
            connectCts.CancelAfter(ConnectTimeout);
            try
            {
                await ws.ConnectAsync(wsUri, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!runCt.IsCancellationRequested)
            {
                throw new TimeoutException("Dealer WebSocket connect timed out.");
            }
        }

        TimeSpan rotationDelay = ComputeRotationDelay(_session.AccessTokenExpiresUtc);
        long rotateAtTick = Environment.TickCount64 + (long)rotationDelay.TotalMilliseconds;

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
        var state = new ConnectionState();

        Task keepaliveTask = Task.Run(() => RunKeepaliveAsync(ws, state, rotateAtTick, connCts), CancellationToken.None);

        byte[] recvBuffer = new byte[ReceiveChunkBytes];
        using var msgStream = new MemoryStream(4096);
        try
        {
            while (!connCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                msgStream.SetLength(0);
                int totalBytes = 0;
                int fragmentCount = 0;
                bool firstFrame = true;
                WebSocketMessageType messageType = WebSocketMessageType.Text;
                bool oversized = false;
                bool tooManyFragments = false;

                while (true)
                {
                    ValueWebSocketReceiveResult result = await ws.ReceiveAsync(recvBuffer.AsMemory(), connCts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return BuildConnectionOutcome(state);

                    if (firstFrame)
                    {
                        messageType = result.MessageType;
                        firstFrame = false;
                    }

                    fragmentCount++;
                    if (fragmentCount > MaxFragmentsPerMessage)
                    {
                        tooManyFragments = true;
                        break;
                    }

                    if (result.Count > 0)
                    {
                        totalBytes += result.Count;
                        if (totalBytes > MaxMessageBytes)
                        {
                            oversized = true;
                            break;
                        }
                        if (messageType == WebSocketMessageType.Text)
                            msgStream.Write(recvBuffer, 0, result.Count);
                    }

                    if (result.EndOfMessage)
                        break;
                }

                if (oversized || tooManyFragments)
                {
                    try { connCts.Cancel(); } catch (ObjectDisposedException) { }
                    try { await keepaliveTask.ConfigureAwait(false); } catch (Exception) { }
                    await TryCloseOutputOrAbortAsync(ws, oversized ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.PolicyViolation).ConfigureAwait(false);
                    return (Volatile.Read(ref state.Handshaked) != 0, false, false);
                }

                if (messageType != WebSocketMessageType.Text || msgStream.Length == 0)
                    continue;

                ReadOnlyMemory<byte> payload = msgStream.TryGetBuffer(out ArraySegment<byte> seg)
                    ? seg.AsMemory(0, (int)msgStream.Length)
                    : msgStream.ToArray();

                HandleTextFrame(payload, ownCts, state);

                // Wipe buffered frame bytes immediately (handshake frames contain Spotify-Connection-Id).
                if (msgStream.TryGetBuffer(out ArraySegment<byte> wipeSeg) && wipeSeg.Array != null)
                    CryptographicOperations.ZeroMemory(wipeSeg.Array.AsSpan(wipeSeg.Offset, (int)msgStream.Length));
                CryptographicOperations.ZeroMemory(recvBuffer);
            }

            return BuildConnectionOutcome(state);
        }
        catch (OperationCanceledException) when (!runCt.IsCancellationRequested)
        {
            return BuildConnectionOutcome(state);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(recvBuffer);
            if (msgStream.TryGetBuffer(out ArraySegment<byte> finalSeg) && finalSeg.Array != null)
                CryptographicOperations.ZeroMemory(finalSeg.Array.AsSpan(finalSeg.Offset, finalSeg.Count));

            try { connCts.Cancel(); } catch (ObjectDisposedException) { }
            try { await keepaliveTask.ConfigureAwait(false); } catch (Exception) { }

            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await TryCloseOutputOrAbortAsync(ws, WebSocketCloseStatus.NormalClosure).ConfigureAwait(false);
        }
    }

    private static (bool Handshaked, bool ProactiveRotation, bool StayedHealthy) BuildConnectionOutcome(ConnectionState state)
    {
        bool handshaked = Volatile.Read(ref state.Handshaked) != 0;
        bool proactive = Volatile.Read(ref state.ProactiveRotation) != 0;
        long handshakedTick = Volatile.Read(ref state.HandshakedAtTick);
        bool stayedHealthy = handshaked && handshakedTick > 0 &&
            Environment.TickCount64 - handshakedTick >= (long)HealthySessionResetThreshold.TotalMilliseconds;
        return (handshaked, proactive, stayedHealthy);
    }

    private static async Task RunKeepaliveAsync(
        ClientWebSocket ws,
        ConnectionState state,
        long rotateAtTick,
        CancellationTokenSource connCts)
    {
        CancellationToken ct = connCts.Token;
        try
        {
            // Require initial Spotify-Connection-Id handshake frame before starting keepalive pings.
            await state.Handshake.Task.WaitAsync(HandshakeTimeout, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                long remainingRotateMs = rotateAtTick - Environment.TickCount64;
                if (remainingRotateMs <= 0)
                {
                    Volatile.Write(ref state.ProactiveRotation, 1);
                    await TryCloseOutputOrAbortAsync(ws, WebSocketCloseStatus.NormalClosure).ConfigureAwait(false);
                    try { connCts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }

                TimeSpan waitDelay = remainingRotateMs < (long)PingInterval.TotalMilliseconds
                    ? TimeSpan.FromMilliseconds(Math.Max(1, remainingRotateMs))
                    : PingInterval;

                await Task.Delay(waitDelay, ct).ConfigureAwait(false);

                if (Environment.TickCount64 >= rotateAtTick)
                {
                    Volatile.Write(ref state.ProactiveRotation, 1);
                    await TryCloseOutputOrAbortAsync(ws, WebSocketCloseStatus.NormalClosure).ConfigureAwait(false);
                    try { connCts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }

                var pongTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref state.ActivePongWaiter, pongTcs);
                try
                {
                    using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sendCts.CancelAfter(PongTimeout);
                    await ws.SendAsync(PingPayloadBytes, WebSocketMessageType.Text, endOfMessage: true, sendCts.Token).ConfigureAwait(false);

                    await pongTcs.Task.WaitAsync(PongTimeout, ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.CompareExchange(ref state.ActivePongWaiter, null, pongTcs);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown or receive loop terminated first.
        }
        catch (Exception)
        {
            // Handshake timeout, ping send timeout, pong timeout, or ping transport failure -> trigger clean reconnect.
            try { connCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void HandleTextFrame(ReadOnlyMemory<byte> utf8Payload, CancellationTokenSource ownCts, ConnectionState state)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Payload, SpotifySession.SafeJsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            string type = root.Str("type").Trim();
            if (string.Equals(type, "pong", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Exchange(ref state.ActivePongWaiter, null)?.TrySetResult(true);
                return;
            }

            if (!string.Equals(type, "message", StringComparison.OrdinalIgnoreCase))
                return;

            string uri = root.Str("uri").Trim();
            if (uri.Length == 0) return;

            // 1. Initial pusher handshake frame delivering Spotify-Connection-Id.
            if (uri.StartsWith("hm://pusher/v1/connections/", StringComparison.OrdinalIgnoreCase))
            {
                if (HasValidConnectionIdHeader(root) && Interlocked.CompareExchange(ref state.Handshaked, 1, 0) == 0)
                {
                    Volatile.Write(ref state.HandshakedAtTick, Environment.TickCount64);
                    bool shouldNotify = false;
                    lock (_lifecycleGate)
                    {
                        if (!_disposed && ReferenceEquals(_runCts, ownCts))
                        {
                            _isConnected = true;
                            shouldNotify = true;
                        }
                    }

                    state.Handshake.TrySetResult(true);

                    if (shouldNotify)
                    {
                        QueueAction(() =>
                        {
                            if (IsCurrentRun(ownCts) && _isConnected)
                                SafeInvoke(Connected);
                        });
                    }
                }
                return;
            }

            // 2. Liked Songs / collection push (protobuf + /json frames arrive ~0-60ms apart; debounced 250ms).
            if (uri.StartsWith("hm://collection/collection/", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("hm://collection/v2/", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleCollectionChanged();
                return;
            }

            // 3. Rootlist push (created/followed/unfollowed/reordered playlists; debounced 300ms).
            if ((uri.StartsWith("hm://playlist/v2/user/", StringComparison.OrdinalIgnoreCase) ||
                 uri.StartsWith("hm://playlist/user/", StringComparison.OrdinalIgnoreCase)) &&
                uri.Contains("/rootlist", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleRootlistChanged();
                return;
            }

            // 4. Individual playlist push (strictly ignores hm://playlist/v2/list/...).
            if (uri.StartsWith("hm://playlist/v2/playlist/", StringComparison.OrdinalIgnoreCase))
            {
                string playlistId = ExtractPlaylistIdFromDealerUri(uri);
                if (playlistId.Length == 0)
                    playlistId = TryExtractPlaylistIdFromProtobufPayload(root);

                if (playlistId.Length == 22 && ShouldNotifyPlaylist(playlistId))
                    SchedulePlaylistChanged(playlistId);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed or excessive-depth JSON frames without disrupting the connection.
        }
    }

    private bool ShouldNotifyPlaylist(string playlistId)
    {
        lock (_watchedGate)
            return !_watchedPlaylistsConfigured || _watchedPlaylists.Contains(playlistId);
    }

    private void ScheduleCollectionChanged()
    {
        lock (_debounceGate)
        {
            if (_stopped || _debouncesDisposed) return;
            long gen = ++_collectionGen;
            _collectionPending = true;
            var old = _collectionTimer;
            _collectionTimer = new Timer(OnCollectionDebounce, gen, CollectionDebounce, Timeout.InfiniteTimeSpan);
            old?.Dispose();
        }
    }

    private void ScheduleRootlistChanged()
    {
        lock (_debounceGate)
        {
            if (_stopped || _debouncesDisposed) return;
            long gen = ++_rootlistGen;
            _rootlistPending = true;
            var old = _rootlistTimer;
            _rootlistTimer = new Timer(OnRootlistDebounce, gen, RootlistDebounce, Timeout.InfiniteTimeSpan);
            old?.Dispose();
        }
    }

    private void SchedulePlaylistChanged(string playlistId)
    {
        lock (_debounceGate)
        {
            if (_stopped || _debouncesDisposed) return;
            if (_playlistTimers.TryGetValue(playlistId, out var existing))
            {
                long gen = ++_playlistGenSeq;
                var nextTimer = new Timer(OnPlaylistDebounce, new PlaylistDebounceToken(playlistId, gen), PlaylistDebounce, Timeout.InfiniteTimeSpan);
                _playlistTimers[playlistId] = (nextTimer, gen);
                existing.Timer.Dispose();
                return;
            }
            if (_playlistTimers.Count >= MaxPendingPlaylistDebounces) return;
            long newGen = ++_playlistGenSeq;
            _playlistTimers[playlistId] = (
                new Timer(OnPlaylistDebounce, new PlaylistDebounceToken(playlistId, newGen), PlaylistDebounce, Timeout.InfiniteTimeSpan),
                newGen);
        }
    }

    private void OnCollectionDebounce(object? state)
    {
        if (state is not long gen) return;
        bool fire = false;
        lock (_debounceGate)
        {
            if (!_stopped && !_debouncesDisposed && _collectionPending && gen == _collectionGen)
            {
                _collectionPending = false;
                _collectionTimer?.Dispose();
                _collectionTimer = null;
                fire = true;
            }
        }
        if (fire) SafeInvoke(CollectionChanged);
    }

    private void OnRootlistDebounce(object? state)
    {
        if (state is not long gen) return;
        bool fire = false;
        lock (_debounceGate)
        {
            if (!_stopped && !_debouncesDisposed && _rootlistPending && gen == _rootlistGen)
            {
                _rootlistPending = false;
                _rootlistTimer?.Dispose();
                _rootlistTimer = null;
                fire = true;
            }
        }
        if (fire) SafeInvoke(RootlistChanged);
    }

    private void OnPlaylistDebounce(object? state)
    {
        if (state is not PlaylistDebounceToken token) return;
        bool fire = false;
        lock (_debounceGate)
        {
            if (_playlistTimers.TryGetValue(token.Key, out var entry) && entry.Gen == token.Gen)
            {
                _playlistTimers.Remove(token.Key);
                entry.Timer.Dispose();
                fire = !_stopped && !_debouncesDisposed;
            }
        }
        if (fire && ShouldNotifyPlaylist(token.Key))
            SafeInvoke(PlaylistChanged, token.Key);
    }

    private void CancelPendingDebounces(bool markStopped)
    {
        lock (_debounceGate)
        {
            if (markStopped) _stopped = true;
            _collectionPending = false;
            _rootlistPending = false;
            _collectionGen++;
            _rootlistGen++;
            _playlistGenSeq++;
            _collectionTimer?.Dispose();
            _collectionTimer = null;
            _rootlistTimer?.Dispose();
            _rootlistTimer = null;
            foreach (var entry in _playlistTimers.Values)
                entry.Timer.Dispose();
            _playlistTimers.Clear();
        }
    }

    private void DisposeDebounces()
    {
        lock (_debounceGate)
        {
            if (_debouncesDisposed) return;
            _debouncesDisposed = true;
            _stopped = true;
            _collectionPending = false;
            _rootlistPending = false;
            _collectionGen++;
            _rootlistGen++;
            _playlistGenSeq++;
            _collectionTimer?.Dispose();
            _collectionTimer = null;
            _rootlistTimer?.Dispose();
            _rootlistTimer = null;
            foreach (var entry in _playlistTimers.Values)
                entry.Timer.Dispose();
            _playlistTimers.Clear();
        }
    }

    private static async Task TryCloseOutputOrAbortAsync(ClientWebSocket ws, WebSocketCloseStatus status)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await ws.CloseOutputAsync(status, string.Empty, closeCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            try { ws.Abort(); } catch (Exception) { }
        }
    }

    private static Task DelayBackoffAsync(int attempt, CancellationToken ct) =>
        Task.Delay(ComputeBackoffDelay(attempt), ct);

    internal static TimeSpan ComputeBackoffDelay(int attempt)
    {
        int idx = Math.Clamp(attempt, 0, BackoffSeconds.Length - 1);
        double baseMs = BackoffSeconds[idx] * 1000.0;
        double jitterFactor = 0.85 + (RandomNumberGenerator.GetInt32(0, 301) / 1000.0);
        return TimeSpan.FromMilliseconds(Math.Max(500, baseMs * jitterFactor));
    }

    internal static TimeSpan ComputeRotationDelay(DateTimeOffset accessTokenExpiresUtc)
    {
        TimeSpan delay = MaxConnectionLifetime;
        if (accessTokenExpiresUtc > DateTimeOffset.MinValue)
        {
            TimeSpan untilBeforeExpiry = (accessTokenExpiresUtc - DateTimeOffset.UtcNow) - TokenExpirySafetyMargin;
            if (untilBeforeExpiry < delay)
                delay = untilBeforeExpiry;
        }
        if (delay < MinRotationLifetime) delay = MinRotationLifetime;
        if (delay > MaxConnectionLifetime) delay = MaxConnectionLifetime;
        return delay;
    }

    internal static bool TryBuildDealerConnectUri(string dealerBaseUrl, string accessToken, out Uri? wsUri)
    {
        wsUri = null;
        if (string.IsNullOrWhiteSpace(dealerBaseUrl) || !SpotifySession.IsSafeToken(accessToken))
            return false;
        if (!Uri.TryCreate(dealerBaseUrl, UriKind.Absolute, out var baseUri) || !SpotifySession.IsAllowedDealerUri(baseUri))
            return false;
        if (!string.IsNullOrEmpty(baseUri.Query))
            return false;

        string full = $"wss://{baseUri.Host.ToLowerInvariant()}/?access_token={Uri.EscapeDataString(accessToken)}";
        if (!Uri.TryCreate(full, UriKind.Absolute, out var candidate) || !SpotifySession.IsAllowedDealerUri(candidate))
            return false;

        wsUri = candidate;
        return true;
    }

    internal static bool HasValidConnectionIdHeader(JsonElement root)
    {
        var headers = root.Get("headers");
        if (headers.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in headers.EnumerateObject())
        {
            if (string.Equals(prop.Name, "Spotify-Connection-Id", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return SpotifySession.IsSafeToken(prop.Value.GetString());
            }
        }
        return false;
    }

    internal static string ExtractPlaylistIdFromDealerUri(string uri)
    {
        const string prefix = "hm://playlist/v2/playlist/";
        if (!uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
        ReadOnlySpan<char> rest = uri.AsSpan(prefix.Length);
        int end = rest.IndexOfAny('/', '?', '#');
        ReadOnlySpan<char> candidate = end >= 0 ? rest[..end] : rest;
        if (candidate.Length != 22) return "";
        string id = candidate.ToString();
        return Format.IsSpotifyBase62Id(id) ? id : "";
    }

    internal static string TryExtractPlaylistIdFromProtobufPayload(JsonElement root)
    {
        var payloads = root.Get("payloads");
        if (payloads.ValueKind != JsonValueKind.Array) return "";
        foreach (var item in payloads.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string? b64 = item.GetString();
            if (string.IsNullOrEmpty(b64) || b64.Length > 4096) continue;
            byte[] raw;
            try { raw = Convert.FromBase64String(b64); }
            catch (FormatException) { continue; }

            int pos = 0;
            while (pos < raw.Length)
            {
                if (!TryReadVarint(raw, ref pos, out ulong tag)) break;
                int fieldNum = (int)(tag >> 3);
                int wireType = (int)(tag & 0x7);
                if (wireType == 2)
                {
                    if (!TryReadVarint(raw, ref pos, out ulong lenU) || lenU > (ulong)(raw.Length - pos))
                        break;
                    int len = (int)lenU;
                    if (fieldNum == 1 && len is >= 32 and <= 128)
                    {
                        string text = Encoding.UTF8.GetString(raw, pos, len);
                        string id = Format.ParseSpotifyPlaylistId(text);
                        if (id.Length == 22) return id;
                    }
                    pos += len;
                }
                else if (wireType == 0)
                {
                    if (!TryReadVarint(raw, ref pos, out _)) break;
                }
                else if (wireType == 1)
                {
                    if (raw.Length - pos < 8) break;
                    pos += 8;
                }
                else if (wireType == 5)
                {
                    if (raw.Length - pos < 4) break;
                    pos += 4;
                }
                else
                {
                    break;
                }
            }
            break;
        }
        return "";
    }

    private static bool TryReadVarint(byte[] buf, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < buf.Length && shift < 64)
        {
            byte b = buf[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static void QueueAction(Action action) =>
        ThreadPool.UnsafeQueueUserWorkItem(static state => ((Action)state)(), action, preferLocal: false);

    private static void SafeInvoke(Action? handler)
    {
        if (handler == null) return;
        foreach (Action subscriber in handler.GetInvocationList())
        {
            try { subscriber(); }
            catch (Exception) { }
        }
    }

    private static void SafeInvoke(Action<string>? handler, string arg)
    {
        if (handler == null) return;
        foreach (Action<string> subscriber in handler.GetInvocationList())
        {
            try { subscriber(arg); }
            catch (Exception) { }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _runCts;
            _runCts = null;
            _isConnected = false;
            DisposeDebounces();
        }

        _session.SessionExpired -= OnSessionExpired;

        if (cts != null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private sealed class ConnectionState
    {
        public TaskCompletionSource<bool> Handshake { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool>? ActivePongWaiter;
        public int Handshaked;
        public long HandshakedAtTick;
        public int ProactiveRotation;
    }
}
