using Microsoft.Extensions.Caching.Memory;

namespace RadioMixer.Personal;

internal sealed partial class Catalog
{
    private readonly SemaphoreSlim _rotationGate = new(1, 1);

    // Both endpoints are local rotations of the current user's own music. No recommendations scope,
    // provider mix lookup, external station or cross-account seed is involved.
    private sealed class Rotation
    {
        internal int SnapshotOffset;
        internal int FavoritesOffset;
        internal int PlaylistIndex;
        internal int PlaylistOffset;
        internal bool PreferPlaylist;
    }

    private static TrackPage CandidatePage(IEnumerable<TrackInfo> source, long seed, int count)
    {
        var items = source.Where(song => song.Id != seed && !song.ExplicitlyUnavailable)
            .DistinctBy(song => song.Id).Take(count).ToArray();
        return new(items, 0, count, items.Length, items.Length);
    }

    private async Task<TrackPage> RotateV2(long seed, int count, CancellationToken token)
    {
        if (!account.PlaybackRequested) throw new LocalFailure(403, "library_only");
        var lifetime = account.Lifetime;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        request.CancelAfter(TimeSpan.FromSeconds(7));
        token = request.Token;
        var key = (lifetime, "v2/dj");
        await _rotationGate.WaitAsync(token);
        try
        {
            var rotation = _v2Windows.Get<Rotation>(key) ?? new();
            CacheV2(key, rotation, 1, lifetime);
            TrackInfo[]? snapshot;
            lock (_stationGate)
            {
                snapshot = lifetime != _collectionSession ? null :
                    _stations.Values.Where(s => s.View is { Tracks.Length: > 0 })
                        .OrderByDescending(s => s.Touch).FirstOrDefault()?.View?.Tracks;
            }
            if (snapshot is { Length: > 0 })
            {
                int start = rotation.SnapshotOffset % snapshot.Length;
                var result = CandidatePage(snapshot.Skip(start).Concat(snapshot.Take(start)), seed, count);
                rotation.SnapshotOffset = (start + result.Consumed) % snapshot.Length;
                if (result.Consumed != 0) return result;
            }
            // A cold DJ request is bounded. Prefer favorites first, then move through library playlists.
            for (int pass = 0; pass < 4; pass++)
            {
                token.ThrowIfCancellationRequested();
                if (!account.PlaybackRequested) throw new LocalFailure(403, "library_only");
                TrackPage page;
                if (!rotation.PreferPlaylist)
                {
                    try { page = await FavoritesV2(rotation.FavoritesOffset, count, token); }
                    catch (LocalFailure failure) when (failure.Status == 404)
                    {
                        rotation.FavoritesOffset = 0;
                        rotation.PreferPlaylist = true;
                        continue;
                    }
                    rotation.FavoritesOffset = page.HasMore ? page.NextOffset : 0;
                    rotation.PreferPlaylist = !page.HasMore;
                }
                else
                {
                    var library = await V2Collection(rotation.PlaylistIndex, 1, null, token);
                    if (library.Items.Length == 0)
                    {
                        rotation.PlaylistIndex = rotation.PlaylistOffset = 0;
                        rotation.PreferPlaylist = false;
                        if (library.Total == 0 && pass > 0) break;
                        continue;
                    }
                    try
                    {
                        page = await PlaylistItemsV2(library.Items[0].Id, rotation.PlaylistOffset, count, true, token);
                    }
                    catch (LocalFailure failure) when (failure.Status == 404)
                    {
                        rotation.PlaylistIndex++;
                        rotation.PlaylistOffset = 0;
                        continue;
                    }
                    rotation.PlaylistOffset = page.HasMore ? page.NextOffset : 0;
                    if (!page.HasMore && ++rotation.PlaylistIndex >= library.Total)
                    {
                        rotation.PlaylistIndex = 0;
                        rotation.PreferPlaylist = false;
                    }
                }
                var result = CandidatePage(page.Items, seed, count);
                if (result.Consumed != 0) return result;
            }
            return new([], 0, count, 0, 0);
        }
        finally { _rotationGate.Release(); }
    }
}
