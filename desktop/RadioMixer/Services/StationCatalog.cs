using System.Net;

namespace RadioMixer.Services;

// The linked TIDAL account supplies the playlist. Radio playback uses the
// ONDA catalog, which can have a different market. Keep its answers in memory
// only, scoped to the current account, and never edit the library tracks.
internal sealed class StationCatalog(MixerApi api)
{
    private readonly Dictionary<long, (bool Available, long Until)> _checked = [];
    private readonly SemaphoreSlim _reader = new(1, 1);
    private const int LifetimeMs = 10 * 60_000;
    internal bool BelongsTo(MixerApi current) => ReferenceEquals(current, api);

    internal Track ForRadio(Track song)
    {
        if (song.SpatialOnly || !_checked.TryGetValue(song.Id, out var answer) ||
            answer.Available == !song.Unavailable) return song;
        return song with { Unavailable = !answer.Available, StreamConfirmed = answer.Available };
    }

    // Called on the dispatcher. Only the HTTP lookups below run concurrently.
    internal async Task CheckAsync(IReadOnlyList<Track> songs, string? publicId, CancellationToken ct,
        Action<int, int>? progress = null, bool restored = false)
    {
        if (!api.CanSearchCatalog || api.Personal || songs.Count == 0) return;
        await _reader.WaitAsync(ct);
        try
        {
            long now = Environment.TickCount64;
            var pending = songs.Where(t => t.Id > 0 && !t.SpatialOnly && (restored || t.StreamConfirmed || t.Unavailable) &&
                (!_checked.TryGetValue(t.Id, out var check) || check.Until <= now))
                .Select(t => t.Id).ToHashSet();
            int total = pending.Count;
            if (total == 0) return;
            var verified = new Dictionary<long, bool>(total);
            progress?.Invoke(0, total);

            // Only explicitly public playlists can be read in pages by the
            // playback catalog. Never forward a private playlist ID.
            if (publicId != null && total > 1)
            {
                try
                {
                    var shared = await api.PublicPlaylist(publicId, ct);
                    foreach (var t in shared.Tracks)
                        if (pending.Remove(t.Id))
                            verified[t.Id] = StationImport.Playable(t);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    // The playlist may have become private. Check individual IDs instead.
                }
            }

            int done = verified.Count;
            if (done > 0) progress?.Invoke(done, total);
            foreach (var batch in pending.Chunk(4))
            {
                ct.ThrowIfCancellationRequested();
                long started = Environment.TickCount64;
                var answers = await Task.WhenAll(batch.Select(id => CheckTrackAsync(id, ct)));
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < batch.Length; i++)
                    verified[batch[i]] = answers[i];
                done += batch.Length;
                progress?.Invoke(done, total);
                // Match Spotify's bulk lookup pacing. No request per duplicate.
                int delay = (int)(180 - (Environment.TickCount64 - started));
                if (total > 24 && done < total && delay > 0) await Task.Delay(delay, ct);
            }
            // A partial lookup (cancellation or service error) must not change
            // the next background sync of an already working station.
            ct.ThrowIfCancellationRequested();
            long until = Environment.TickCount64 + LifetimeMs;
            if (_checked.Count > 50000)
                foreach (long id in _checked.Keys.Where(id => _checked[id].Until <= now && !pending.Contains(id)).ToArray())
                    _checked.Remove(id);
            foreach (var (id, available) in verified) _checked[id] = (available, until);
        }
        finally { _reader.Release(); }
    }

    private async Task<bool> CheckTrackAsync(long id, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var track = await api.TrackInfo(id, ct).ConfigureAwait(false);
                if (track?.Id != id) throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                return StationImport.Playable(track);
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { return false; }
            catch (PageBackoff pause) when (attempt < 3 && pause.Seconds <= 60)
            {
                await Task.Delay(TimeSpan.FromSeconds(pause.Seconds), ct).ConfigureAwait(false);
            }
            // A timeout, authentication failure or service error is not a
            // missing track. Let the caller abort before any station write.
        }
    }
}
