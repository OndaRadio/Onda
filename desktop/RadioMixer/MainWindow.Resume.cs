namespace RadioMixer;

public partial class MainWindow
{
    private readonly record struct ResumePoint(long TrackId, long PositionMs, long DurationMs);
    private ResumePoint? _resumePoint;
    private Task _radioPoll = Task.CompletedTask;
    internal bool CheckResumeInTest { get; init; }

    private string? DesktopSessionFile => !_api.SignedIn
        ? Path.Combine(Store.Storage, "playback-local.json")
        : _api.CanStreamDesktop && _api.User?.Id is { Length: > 0 } id ? Store.PlaybackFile(_api.Origin, id) : null;
    private bool HasResumePoint => _resumePoint is { } mark && _current?.Id == mark.TrackId &&
        CanPlayOnDesktop(_current) && !GameAudio;

    private void SaveDesktopSession()
    {
        if ((_isolated && !CheckResumeInTest) || DesktopSessionFile is not { } file) return;
        bool localOnly = !_api.SignedIn;
        // A logout or an unverified profile must not overwrite a guest's bookmark.
        if (localOnly && _current is not { IsLocal: true }) return;
        bool Keep(Track t) => t.IsLocal ? Track.IsLocalId(t.Id) : !localOnly && t.Id > 0;
        try
        {
            if (GameAudio || _current is not { } song || !Keep(song) ||
                (!_player.Open && !HasResumePoint && _loadingAudio == null && !_failedSelection))
            {
                // Closing while the profile is still being restored must not erase a valid save.
                if (_playRevision != _sourceStartRevision || GameAudio) File.Delete(file);
                return;
            }
            bool playing = _player.IsPlaying || _loadingAudio != null;
            // Selection changes before the decoder opens. Closing during that gap
            // must keep the new queue, even when its duration is not known yet.
            long duration = _player.Open ? _player.Duration : _resumePoint?.DurationMs ?? song.Seconds * 1000L;
            long position = _player.Open ? _player.Position : _resumePoint?.PositionMs ?? 0;
            if (_dragging) position = (long)(duration * Progress.Value);
            if (position < 0 || (position >= duration && (duration > 0 || position != 0)))
            {
                File.Delete(file);
                return;
            }

            // Keep duplicate entries and the exact occurrence selected, including
            // shuffled queues. The user may have removed the current row while listening.
            int index = _queueIndex;
            var queue = new List<Track>(_queue);
            if (index >= 0 && index < queue.Count && queue[index].Id == song.Id) queue[index] = song;
            else if (RemovedFromSource)
            {
                // A library edit removed the playing row. Resume its successor
                // instead of putting the removed song back into the playlist.
                index++;
                if (index >= queue.Count) { File.Delete(file); return; }
                position = 0;
                duration = queue[index].Seconds * 1000L;
            }
            else
            {
                index = Math.Clamp(index + 1, 0, queue.Count);
                queue.Insert(index, song);
            }
            if (queue.Any(t => !Keep(t)))
            {
                int droppedBefore = 0;
                for (int i = 0; i < index && i < queue.Count; i++)
                    if (!Keep(queue[i])) droppedBefore++;
                queue.RemoveAll(t => !Keep(t));
                index = Math.Clamp(index - droppedBefore, 0, Math.Max(0, queue.Count - 1));
                if (queue.Count == 0) { File.Delete(file); return; }
            }
            if (queue.Count > PlaybackSession.QueueLimit)
            {
                int first = Math.Max(0, index - PlaybackSession.QueueLimit / 2);
                queue = queue.GetRange(first, Math.Min(queue.Count - first, PlaybackSession.QueueLimit));
                index -= first;
            }
            var original = _originalOrder.Count > 0 && !_originalOrder.SequenceEqual(queue)
                ? _originalOrder.Where(Keep).Take(PlaybackSession.QueueLimit).ToArray() : null;
            int? selectedSlot = null;
            if (original != null && _queueIndex >= 0 && _queueIndex < _queue.Count &&
                _queue[_queueIndex].Id == queue[index].Id)
            {
                var active = _queue[_queueIndex];
                int slot = Array.FindIndex(original, t => ReferenceEquals(t, active));
                if (slot >= 0 && original.Any(t => !ReferenceEquals(t, active) &&
                    t.Id == active.Id && t.AddedAt == active.AddedAt)) selectedSlot = slot;
            }
            // Persist only references to device files. Do this after matching
            // duplicate occurrences, while the original object identities exist.
            for (int i = 0; i < queue.Count; i++)
                if (queue[i].IsLocal) queue[i] = new Track(queue[i].Id, "", "");
            var source = SessionPlaylist.Capture(_playbackOrigin, _playbackFavoritesAccount);
            new PlaybackSession(queue, index, position, duration, playing, _repeat, !localOnly && _playingDjMix,
                original?.Select(t => t.Id).ToArray(),
                localOnly && source is not { Kind: ListKind.Local, Id: "local-files" } ? null : source,
                localOnly ? null : _followingPlaylist?.Pages ?? _pendingPages,
                DesktopShuffle, PlaybackSession.CaptureDuplicateDates(original), selectedSlot,
                CaptureRecentShuffleIds(localOnly), _queueTrimmed).Write(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // A locked or unavailable profile must not prevent the window from closing.
            System.Diagnostics.Debug.WriteLine("ONDA resume: " + ex.GetType().Name);
        }
    }

    private void ForgetDesktopSession()
    {
        _resumePoint = null;
        if ((_isolated && !CheckResumeInTest) || DesktopSessionFile is not { } file) return;
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // A user can press Play as soon as the window is painted, while the
    // account and saved queue are still loading. Defer that transport command
    // only. Choosing a different song immediately cancels restoration.
    private sealed record PreparedQueue(PlaybackSession Session, List<Track> Order, Mix? Source, List<Track>? LocalTracks);
    private sealed class PendingResume
    {
        internal int? Step;
        private (string File, Task<PreparedQueue?> Read)? _queue;

        internal Task<PreparedQueue?> Prepare(string file, CancellationToken lifetime, LocalMusicLibrary localMusic, bool localOnly)
        {
            if (_queue is { } queued && queued.File == file) return queued.Read;
            // The queue can contain 50,000 rows. Build the duplicate-aware
            // order and the independent source list on the same worker as I/O.
            var read = Task.Run<PreparedQueue?>(() =>
            {
                if (lifetime.IsCancellationRequested || PlaybackSession.Read(file) is not { } saved ||
                    lifetime.IsCancellationRequested) return null;
                if (localOnly)
                {
                    if (saved.Queue.Any(t => !Track.IsLocalId(t.Id))) return null;
                    long[]? localRecent = saved.RecentShuffleIds?.Where(Track.IsLocalId).ToArray();
                    saved = saved with { DjMix = false, More = null,
                        RecentShuffleIds = localRecent is { Length: > 0 } ? localRecent : null,
                        Source = saved.Source is { Kind: ListKind.Local, Id: "local-files" } ? saved.Source : null };
                }
                List<Track>? localTracks = null;
                if (localOnly || saved.Queue.Any(t => Track.IsLocalId(t.Id)))
                {
                    localTracks = localMusic.LoadCached();
                    if (lifetime.IsCancellationRequested || saved.BindLocalTracks(localTracks) is not { } bound) return null;
                    saved = bound;
                }
                var order = saved.RestoreOriginalOrder();
                return new PreparedQueue(saved, order, saved.Source?.Restore(order), localTracks);
            });
            _queue = (file, read);
            return read;
        }
    }
    private PendingResume? _pendingResume;

    // Overlap local metadata I/O with startup verification. Only the matching
    // confirmed account can apply the result through DesktopSessionFile below.
    private void PreloadDesktopQueue(PendingResume pending, UserSession login)
    {
        if (_shutting || _pendingResume != pending || GameAudio ||
            string.IsNullOrEmpty(login.Endpoint) ||
            (login.Endpoint != Endpoints.Existing && login.Endpoint != Endpoints.Protected) ||
            login.Endpoint != _api.Origin || login.User is not { Id.Length: > 0 }) return;
        _ = pending.Prepare(Store.PlaybackFile(login.Endpoint, login.User.Id), Life, _localMusic, localOnly: false);
    }

    private bool WaitForQueue(int step)
    {
        if (_pendingResume is not { } pending || GameAudio) return false;
        pending.Step = step;
        return true;
    }

    private async Task RestoreDesktopSession(bool autoPlay)
    {
        if (DesktopSessionFile is not { } file || GameAudio || _player.Open || _loadingAudio != null || _shutting) return;
        int profile = _profileRevision, request = _playRevision;
        var pending = _pendingResume ??= new PendingResume();
        bool Interrupted() => _shutting || profile != _profileRevision || request != _playRevision ||
            _pendingResume != pending || _player.Open || _loadingAudio != null || GameAudio || file != DesktopSessionFile;
        try
        {
            var prepared = await pending.Prepare(file, Life, _localMusic, localOnly: !_api.SignedIn);
            if (Interrupted() || (prepared == null && pending.Step == null)) return;

            // Do not open desktop audio over an existing game.
            bool resume = autoPlay && prepared?.Session.Playing == true;
            if (GameLinkEnabled && (pending.Step != null || resume) && (!_isolated || CheckResumeInTest))
            {
                if (_radioPoll.IsCompleted) _radioPoll = _link.Poll(_api, GameIntegrationToken, LocalOnly);
                await _radioPoll;
                if (Interrupted()) return;
            }
            if (GameIntegrationEnabled && _gameDetected && !_isolated)
                resume = false;
            if (prepared != null)
            {
                var saved = prepared.Session;
                if (prepared.LocalTracks != null) AdoptCachedLocalTracks(prepared.LocalTracks);
                StopFollowingPlaylist();
                _queue = saved.Queue;
                _queueIndex = saved.Index;
                _current = _queue[_queueIndex];
                _originalOrder = prepared.Order;
                _repeat = saved.Repeat;
                SetPlaybackOrigin(prepared.Source, saved.DjMix);
                _queueTrimmed = saved.QueueTrimmed || (saved.Queue.Count == 1 && saved.OriginalOrder is { Length: > 1 });
                // A legacy save without account information remains playable
                // as recorded. Do not assign it to whoever is linked today.
                if (prepared.Source?.Kind is ListKind.Favorites or ListKind.SpotifyFavorites)
                    _playbackFavoritesAccount = saved.Source?.FavoritesAccount;
                if (saved.Shuffle is { } shuffle)
                    Store.Prefs.Shuffle = shuffle;
                RestoreRecentShuffleIds(saved.RecentShuffleIds, localOnly: !_api.SignedIn);
                if (_playbackOrigin?.Kind is ListKind.Personal or ListKind.Favorites &&
                    saved.More is { Received: > 0 and <= PlaybackSession.QueueLimit, Filter.Length: <= 128 })
                    _pendingPages = saved.More;
                _resumePoint = new ResumePoint(_current.Id, saved.PositionMs, saved.DurationMs);
                DiscardUnavailableQueueItems();
                if (_current==null) return;
                if (_resumePoint==null) resume=false;
                // The startup library refresh can finish before the saved queue.
                // Reconcile exactly as if its complete playlist had arrived last.
                if (autoPlay && _playbackOrigin is { } origin)
                {
                    var latest = origin.Kind switch
                    {
                        ListKind.Favorites when TidalLinked && _tidalFavoritesHydrated => CurrentTidalFavoritesMix(),
                        ListKind.Personal when TidalLinked && _tidalHydratedIds.Contains(origin.Id) => LibraryVersion(origin),
                        ListKind.Mixer => _library.FirstOrDefault(m => m.Tracks.Count > 0 && SamePlaylist(m, origin)),
                        _ => null
                    };
                    if (latest != null) RefreshPlayingPlaylist(latest);
                }
                CompleteSingleShuffle();
                UpdateOrder();
                if (_page == Models.Page.Queue) QueuePage();
            }
            _pendingResume = null;
            if (pending.Step is -1 or 1) Advance(pending.Step.Value);
            else if (pending.Step == 0 || resume) TogglePlayback();
            else NowPlaying(true);
        }
        finally
        {
            if (_pendingResume == pending) _pendingResume = null;
        }
    }
}
