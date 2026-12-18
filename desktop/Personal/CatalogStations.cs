namespace RadioMixer.Personal;

internal sealed partial class Catalog
{
    private const int StationRows = 5000;
    private const int StationCount = 4;
    private const int MaxPreparing = 2;
    private readonly object _stationGate = new();
    private readonly Dictionary<string, Preparation> _stations = [];
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationToken _collectionSession;
    private CancellationTokenRegistration _logout;

    private sealed record StationView(Playlist List, TrackInfo[] Tracks, int Consumed, int Total, bool Complete, bool Truncated);

    private sealed class Preparation(string id, StationView? previous)
    {
        internal string Id { get; } = id;
        internal volatile StationView? View = previous;
        internal volatile LocalFailure? Error;
        internal Task Work = Task.CompletedTask;
        internal readonly long Started = Environment.TickCount64;
        internal long Touch = Environment.TickCount64;
        internal long RefreshAfter = long.MaxValue;
    }

    private void StopStations()
    {
        _shutdown.Cancel();
        _logout.Unregister();
        lock (_stationGate) _stations.Clear();
        _shutdown.Dispose();
    }

    private Preparation LoadStation(string id)
    {
        if (account.LibraryOnly && !account.PlaybackRequested) throw new LocalFailure(403, "library_only");
        if (id != "favorites") id = PlaylistId(id);
        var lifetime = account.Lifetime;
        if (account.Status().State != "connected") throw new LocalFailure(401, "signed_out");
        lock (_stationGate)
        {
            lifetime.ThrowIfCancellationRequested();
            if (lifetime != _collectionSession)
            {
                _logout.Unregister();
                _stations.Clear();
                _collectionSession = lifetime;
                _logout = lifetime.Register(() =>
                {
                    lock (_stationGate) if (_collectionSession == lifetime) _stations.Clear();
                });
            }
            long now = Environment.TickCount64;
            if (_stations.TryGetValue(id, out var previous))
            {
                previous.Touch = now;
                if (!previous.Work.IsCompleted || now < previous.RefreshAfter) return previous;
            }
            if (_stations.Values.Count(job => !job.Work.IsCompleted) >= MaxPreparing)
                return previous ?? throw new LocalFailure(429, "preparation_busy");
            if (previous == null && _stations.Count >= StationCount)
            {
                // Keep recently used stations. Never cancel a different playlist to start a new one.
                var oldest = _stations.Values.Where(job => job.Work.IsCompleted).MinBy(job => job.Touch);
                if (oldest == null) throw new LocalFailure(429, "preparation_busy");
                _stations.Remove(oldest.Id);
            }
            var next = new Preparation(id, previous?.View);
            _stations[id] = next;
            var stopped = _shutdown.Token;
            next.Work = Task.Run(() => PrepareAsync(next, lifetime, stopped));
            return next;
        }
    }

    private async Task PrepareAsync(Preparation job, CancellationToken lifetime, CancellationToken stopped)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime, stopped);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        var token = budget.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            bool favorites = job.Id == "favorites";
            bool v2 = account.LibraryOnly;
            int rowLimit = v2 ? 10000 : StationRows;
            int pageLimit = v2 ? 1024 : 256;
            Playlist list = favorites ? new("favorites", "Preferiti", "", 0, "") :
                v2 ? (await V2Collection(0, 0, job.Id, token)).List ?? throw new LocalFailure(404, "unknown_playlist") :
                (await Collection(token)).FirstOrDefault(x => x.Id == job.Id) ?? throw new LocalFailure(404, "unknown_playlist");
            string path = v2 ? "" : favorites ? $"users/{(await account.CurrentAsync(token)).Saved.UserId}/favorites/tracks" :
                $"playlists/{list.Id}/items";
            var seen = new HashSet<long>();
            var tracks = new List<TrackInfo>();
            bool preserveFull = job.View is { Complete: true } or { Truncated: true };
            for (int offset = 0, pages = 1; offset < rowLimit && pages <= pageLimit; pages++)
            {
                int limit = Math.Min(100, rowLimit - offset);
                int version = favorites ? Volatile.Read(ref _v1FavVersion) : Volatile.Read(ref _v1PlVersion);
                // Reuse a 50-row page if it was already opened by an earlier launcher.
                if (!v2 && limit == 100 && !_metadata.TryGetValue((lifetime, path, offset, 100, version), out _) &&
                    _metadata.TryGetValue((lifetime, path, offset, 50, version), out _)) limit = 50;
                if (v2 && !account.PlaybackRequested) throw new LocalFailure(403, "library_only");
                var page = !v2 ? await TrackList(path, offset, limit, token, preparing: true, version: version,
                    extraQuery: favorites ? [("order", "DATE"), ("orderDirection", "DESC")] : null) :
                    favorites ? await FavoritesV2(offset, limit, token) :
                    await PlaylistItemsV2(job.Id, offset, limit, true, token);
                token.ThrowIfCancellationRequested();
                if (page.Consumed == 0 && page.TotalNumberOfItems > offset)
                    throw new LocalFailure(503, "incomplete_page");
                foreach (var item in page.Items)
                    if (item.AllowStreaming != false && item.StreamReady != false && seen.Add(item.Id)) tracks.Add(item);
                offset = page.NextOffset;
                bool truncated = (offset == rowLimit || pages == pageLimit) && page.HasMore;
                bool finished = !page.HasMore || truncated;
                if (!preserveFull || finished)
                    job.View = new(list, tracks.ToArray(), offset, page.TotalNumberOfItems, !page.HasMore, truncated);
                if (finished) break;
            }
            job.RefreshAfter = Environment.TickCount64 + 180000;
        }
        catch (Exception ex)
        {
            job.Error = ex as LocalFailure ?? new LocalFailure(503, "station_unavailable");
            if (job.Error.Status is 401 or 403 or 404) job.View = null;
            job.RefreshAfter = Environment.TickCount64 + 15000;
        }
    }

    internal object PrepareStation(string id)
    {
        var job = LoadStation(id);
        var view = job.View;
        return new
        {
            id = job.Id,
            state = job.Error != null ? "error" : !job.Work.IsCompleted ? "preparing" : "ready",
            ready = view is { Tracks.Length: > 0 } or { Complete: true },
            complete = view?.Complete ?? false,
            truncated = view?.Truncated ?? false,
            consumed = view?.Consumed ?? 0,
            totalNumberOfItems = view?.Total ?? 0
        };
    }

    internal async Task<object> Station(string id, CancellationToken token)
    {
        var job = LoadStation(id);
        // The plugin waits roughly nine seconds for headers. Do not spend that budget on a long collection.
        // A later poll receives the larger snapshot. Refreshes retain the complete previous view until replaced.
        long remaining = job.Started + 6000 - Environment.TickCount64;
        if (remaining > 0 && job.View is not { Complete: true } and not { Truncated: true })
        {
            try { await job.Work.WaitAsync(TimeSpan.FromMilliseconds(remaining), token); }
            catch (TimeoutException) { }
        }
        token.ThrowIfCancellationRequested();
        var view = job.View;
        if (view == null || view.Tracks.Length == 0 && !view.Complete && !view.Truncated)
            throw job.Error ?? new LocalFailure(503, "station_preparing");
        return new
        {
            data = new
            {
                id = view.List.Id, name = view.List.Name, cover = view.List.Cover, tracks = view.Tracks,
                consumed = view.Consumed, totalNumberOfItems = view.Total, complete = view.Complete, truncated = view.Truncated
            }
        };
    }
}
