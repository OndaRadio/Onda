using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Services.Spotify;

/// Native Spotify desktop client talking exclusively to live-verified zero-429 endpoints:
/// - Pathfinder v2 (https://api-partner.spotify.com/pathfinder/v2/query)
/// - Regional SpClient (rootlist, playlist/v2, collection/v2, extended-metadata/v0)
/// Never calls public Web API endpoints.
internal sealed class SpotifyClient
{
    private const string PathfinderUrl = "https://api-partner.spotify.com/pathfinder/v2/query";
    private const string ProfileAttributesHash = "53bcb064f6cd18c23f752bc324a791194d20df612d8e1239c735144ab0399ced";
    private const string SearchTracksHash = "1d021289df50166c61630e02f002ec91182b518e56bcd681ac6b0640390c0245";
    private const string ModifyLibraryHash = "a3c1ff58e6a36fec5fe1e3a193dc95d9071d96b9ba53c5ba9c1494fb1ee73915";

    private const int MaxSpClientReadTransientRetries = 3;
    private const int MaxMetadataItemRetryPasses = 3;

    private readonly SpotifySession _session;
    private readonly SemaphoreSlim _profileLock = new(1, 1);
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private SpotifyProfile? _profile;

    public SpotifyClient(SpotifySession session)
        : this(session, delayAsync: null)
    {
    }

    internal SpotifyClient(SpotifySession session, Func<TimeSpan, CancellationToken, Task>? delayAsync)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _delayAsync = delayAsync ?? DefaultDelayAsync;
        _profile = session.CachedProfile;
    }

    private static Task DefaultDelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

    public SpotifySession Session => _session;

    public SpotifyProfile? CurrentProfile => _profile ?? _session.CachedProfile;

    public void ClearCachedProfile() => _profile = null;

    /// Fetches the authenticated Spotify user profile via Pathfinder v2 profileAttributes.
    public async Task<SpotifyProfile> GetProfileAsync(CancellationToken ct = default, bool forceRefresh = false)
    {
        if (!forceRefresh && _profile is { Username.Length: > 0 } cached)
            return cached;

        await _profileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _profile is { Username.Length: > 0 } cachedInside)
                return cachedInside;

            using var doc = await QueryPathfinderAsync(
                "profileAttributes",
                ProfileAttributesHash,
                new { },
                ct).ConfigureAwait(false);

            var profileNode = doc.RootElement.Get("data").Get("me").Get("profile");
            string username = profileNode.Str("username").Trim();
            if (!IsSafeUsername(username))
                throw new SpotifyAuthException("Impossibile leggere il profilo Spotify.", requiresReauth: true);

            string displayName = profileNode.Str("name");
            if (displayName.Length == 0) displayName = username;
            string uri = profileNode.Str("uri", "spotify:user:" + username);
            string avatar = ExtractAvatarUrl(profileNode.Get("avatar"));

            var profile = new SpotifyProfile(
                Username: username,
                DisplayName: Format.SafeTitle(displayName, 160),
                Uri: uri,
                AvatarUrl: avatar);

            _profile = profile;
            _session.UpdateProfile(profile);
            return profile;
        }
        finally
        {
            _profileLock.Release();
        }
    }

    /// Fetches all playlists in the user's Spotify rootlist.
    /// Uses inline contents.metaItems returned by SpClient (1 HTTP call for up to 120 playlists),
    /// falling back to GetPlaylistSummaryAsync only for entries missing inline metadata.
    /// Snapshot of remote Spotify folders parsed during the most recent successful rootlist read.
    /// Null when rootlist was unavailable (fallback profile read) so callers never wipe existing folders.
    public IReadOnlyList<RemotePlaylistFolder>? LastUserFolders { get; private set; }

    private static bool TryParseSpotifyFolderStart(string? uri, out string folderId, out string folderName)
    {
        folderId = "";
        folderName = "";
        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("spotify:start-group:", StringComparison.Ordinal))
            return false;
        string rest = uri["spotify:start-group:".Length..];
        int colon = rest.IndexOf(':');
        if (colon <= 0 || colon >= rest.Length - 1) return false;
        string id = rest[..colon].Trim();
        if (id.Length == 0 || id.Length > 96 || id.Any(char.IsControl)) return false;
        string rawName = rest[(colon + 1)..];
        string decoded;
        try { decoded = Uri.UnescapeDataString(rawName); }
        catch (UriFormatException) { decoded = rawName; }
        string clean = Format.SafeTitle(decoded, Services.PlaylistFolder.MaxNameLength);
        if (clean.Length == 0) return false;
        folderId = id;
        folderName = clean;
        return true;
    }

    private static bool TryParseSpotifyFolderEnd(string? uri, out string folderId)
    {
        folderId = "";
        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("spotify:end-group:", StringComparison.Ordinal))
            return false;
        folderId = uri["spotify:end-group:".Length..].Trim();
        return folderId.Length > 0;
    }

    public async Task<List<SpotifyPlaylistInfo>> GetUserPlaylistsAsync(CancellationToken ct = default) =>
        (await GetUserPlaylistsWithFoldersAsync(ct).ConfigureAwait(false)).Playlists;

    public async Task<(List<SpotifyPlaylistInfo> Playlists, IReadOnlyList<RemotePlaylistFolder>? Folders)> GetUserPlaylistsWithFoldersAsync(CancellationToken ct = default)
    {
        var profile = await GetProfileAsync(ct).ConfigureAwait(false);
        string encodedUser = Uri.EscapeDataString(profile.Username);

        var orderedIds = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var inlineSummaries = new Dictionary<string, SpotifyPlaylistInfo>(StringComparer.Ordinal);
        var deletedIds = new HashSet<string>(StringComparer.Ordinal);
        var folderStack = new Stack<(string Id, string Name)>();
        var folderOrder = new List<string>();
        var folderMeta = new Dictionary<string, (string Name, List<string> Playlists)>(StringComparer.Ordinal);
        bool rootlistComplete = false;
        string initialRevision = "";
        int offset = 0;
        const int pageSize = 120;

        while (offset < 5000)
        {
            ct.ThrowIfCancellationRequested();
            string path = $"/playlist/v2/user/{encodedUser}/rootlist?decorate=revision,attributes,length,owner,capabilities&from={offset}&length={pageSize}";
            byte[] bytes;
            try
            {
                bytes = await SendSpClientAsync(HttpMethod.Get, path, null, null, "application/json", isMutation: false, ct).ConfigureAwait(false);
            }
            catch (SpotifyTrackNotFoundException)
            {
                rootlistComplete = false;
                break;
            }
            catch (SpotifyAuthException ex) when (!ex.RequiresReauth)
            {
                rootlistComplete = false;
                break;
            }

            using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
            var root = doc.RootElement;
            string pageRev = root.Str("revision");
            if (initialRevision.Length == 0 && pageRev.Length > 0)
                initialRevision = pageRev;
            else if (initialRevision.Length > 0 && pageRev.Length > 0 && !string.Equals(initialRevision, pageRev, StringComparison.Ordinal))
            {
                rootlistComplete = false;
                break;
            }

            int totalLength = root.Num("length", 0);
            var contents = root.Get("contents");
            var items = contents.Get("items").Items().ToList();
            if (items.Count == 0)
            {
                rootlistComplete = totalLength == 0 || offset >= totalLength;
                break;
            }

            var metaItems = contents.Get("metaItems").Or(contents.Get("meta_items")).Items().ToList();
            bool alignedMeta = metaItems.Count == items.Count;
            Dictionary<string, JsonElement>? metaById = null;
            if (!alignedMeta && metaItems.Count > 0)
            {
                metaById = new Dictionary<string, JsonElement>(metaItems.Count, StringComparer.Ordinal);
                foreach (var metaEl in metaItems)
                {
                    if (metaEl.ValueKind != JsonValueKind.Object) continue;
                    string metaId = Format.ParseSpotifyPlaylistId(metaEl.Str("uri"));
                    if (metaId.Length == 22 && !metaById.ContainsKey(metaId))
                        metaById[metaId] = metaEl;
                }
            }

            for (int j = 0; j < items.Count; j++)
            {
                string rawUri = items[j].Str("uri");
                if (TryParseSpotifyFolderStart(rawUri, out string fId, out string fName))
                {
                    string displayName = folderStack.Count > 0
                        ? Format.SafeTitle(folderStack.Peek().Name + " / " + fName, Services.PlaylistFolder.MaxNameLength)
                        : fName;
                    if (displayName.Length == 0) displayName = fName;
                    folderStack.Push((fId, displayName));
                    if (!folderMeta.ContainsKey(fId))
                    {
                        folderOrder.Add(fId);
                        folderMeta[fId] = (displayName, new List<string>());
                    }
                    continue;
                }
                if (TryParseSpotifyFolderEnd(rawUri, out string endId))
                {
                    if (folderStack.Count > 0)
                    {
                        if (string.Equals(folderStack.Peek().Id, endId, StringComparison.Ordinal))
                            folderStack.Pop();
                        else
                        {
                            var temp = new Stack<(string Id, string Name)>();
                            bool found = false;
                            while (folderStack.Count > 0)
                            {
                                var top = folderStack.Pop();
                                if (string.Equals(top.Id, endId, StringComparison.Ordinal)) { found = true; break; }
                                temp.Push(top);
                            }
                            if (!found)
                                while (temp.Count > 0) folderStack.Push(temp.Pop());
                        }
                    }
                    continue;
                }

                string id = Format.ParseSpotifyPlaylistId(rawUri);
                if (id.Length != 22 || !seen.Add(id)) continue;

                orderedIds.Add(id);
                if (folderStack.Count > 0 && folderMeta.TryGetValue(folderStack.Peek().Id, out var activeFolder))
                    activeFolder.Playlists.Add(id);

                JsonElement metaEl = default;
                if (alignedMeta)
                    metaEl = metaItems[j];
                else if (metaById != null)
                    metaById.TryGetValue(id, out metaEl);

                if (metaEl.ValueKind == JsonValueKind.Object)
                {
                    string metaUri = metaEl.Str("uri");
                    if (metaUri.Length > 0 && !string.Equals(Format.ParseSpotifyPlaylistId(metaUri), id, StringComparison.Ordinal))
                        continue;
                    var attrs = metaEl.Get("attributes");
                    if (attrs.Yes("deletedByOwner") || attrs.Yes("deleted_by_owner"))
                    {
                        deletedIds.Add(id);
                        continue;
                    }
                    var caps = metaEl.Get("capabilities");
                    if (caps.Get("canView").ValueKind == JsonValueKind.False ||
                        caps.Get("can_view").ValueKind == JsonValueKind.False)
                    {
                        deletedIds.Add(id);
                        continue;
                    }
                    if (metaEl.Str("revision").Length > 0 ||
                        (attrs.ValueKind == JsonValueKind.Object && attrs.Str("name").Length > 0))
                    {
                        var parsed = ParsePlaylistInfo(id, metaEl);
                        if (parsed != null)
                            inlineSummaries[id] = parsed;
                    }
                }
            }

            bool hasPos = contents.Get("pos").ValueKind is JsonValueKind.Number or JsonValueKind.String;
            int pos = hasPos ? contents.Num("pos", offset) : offset;
            if (hasPos && pos < offset && pos + items.Count <= offset)
            {
                rootlistComplete = false;
                break;
            }

            int nextOffset = Math.Max(offset + items.Count, pos + items.Count);
            if (nextOffset <= offset)
            {
                rootlistComplete = false;
                break;
            }
            offset = nextOffset;

            bool truncated = contents.Yes("truncated");
            if (totalLength > 0 ? offset >= totalLength : !truncated)
            {
                rootlistComplete = true;
                break;
            }
        }

        IReadOnlyList<RemotePlaylistFolder>? BuildFolders(ISet<string>? excludeDeleted)
        {
            if (!rootlistComplete) return null;
            var synced = new List<RemotePlaylistFolder>(folderOrder.Count);
            foreach (string fid in folderOrder)
            {
                var (name, rawPlIds) = folderMeta[fid];
                var liveIds = rawPlIds
                    .Where(pid => excludeDeleted == null || !excludeDeleted.Contains(pid))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                synced.Add(new RemotePlaylistFolder(fid, name, liveIds));
            }
            return synced;
        }

        if (orderedIds.Count == 0)
            await TryCollectProfilePlaylistsAsync(encodedUser, orderedIds, seen, ct).ConfigureAwait(false);

        if (orderedIds.Count == 0)
        {
            var emptyFolders = BuildFolders(deletedIds);
            if (emptyFolders != null) LastUserFolders = emptyFolders;
            return ([], emptyFolders);
        }

        var results = new SpotifyPlaylistInfo?[orderedIds.Count];
        var missingIndices = new List<int>();
        for (int i = 0; i < orderedIds.Count; i++)
        {
            string id = orderedIds[i];
            if (deletedIds.Contains(id)) continue;
            if (inlineSummaries.TryGetValue(id, out var inlineInfo))
                results[i] = inlineInfo;
            else
                missingIndices.Add(i);
        }

        var permanentlyUnavailableIds = new HashSet<string>(deletedIds, StringComparer.Ordinal);
        if (missingIndices.Count > 0)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken workCt = linkedCts.Token;
            SpotifyAuthException? fatalAuth = null;
            using var gate = new SemaphoreSlim(4, 4);
            var permanentBag = new System.Collections.Concurrent.ConcurrentBag<string>();
            var tasks = missingIndices.Select(async idx =>
            {
                string id = orderedIds[idx];
                bool entered = false;
                try
                {
                    await gate.WaitAsync(workCt).ConfigureAwait(false);
                    entered = true;
                    var summary = await GetPlaylistSummaryAsync(id, workCt).ConfigureAwait(false);
                    results[idx] = summary;
                    if (summary == null || !summary.CanView)
                        permanentBag.Add(id);
                }
                catch (SpotifyAuthException ex) when (ex.RequiresReauth)
                {
                    Interlocked.CompareExchange(ref fatalAuth, ex, null);
                    try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
                    throw;
                }
                catch (OperationCanceledException) when (workCt.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // Sibling hit fatal auth error; abort remaining fetches promptly.
                }
                catch (SpotifyTrackNotFoundException)
                {
                    permanentBag.Add(id);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    permanentBag.Add(id);
                }
                catch (Exception ex) when (!workCt.IsCancellationRequested &&
                    (ex is HttpRequestException or SpotifyWriteException or JsonException or InvalidDataException or IOException ||
                     ex is SpotifyAuthException { RequiresReauth: false }))
                {
                    // Skip transiently unreachable playlist summaries without stripping them from folder memberships.
                }
                finally
                {
                    if (entered) gate.Release();
                }
            }).ToList();

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                if (fatalAuth != null) throw fatalAuth;
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                throw;
            }
            if (fatalAuth != null) throw fatalAuth;
            foreach (string pid in permanentBag) permanentlyUnavailableIds.Add(pid);
        }

        var finalList = new List<SpotifyPlaylistInfo>(orderedIds.Count);
        foreach (var info in results)
        {
            if (info != null && info.CanView)
                finalList.Add(info);
        }
        var syncedFolders = BuildFolders(permanentlyUnavailableIds);
        if (syncedFolders != null) LastUserFolders = syncedFolders;
        return (finalList, syncedFolders);
    }

    /// Secondary SpClient fallback when rootlist is empty or unavailable (404/403):
    /// collects the authenticated user's public profile playlists from user-profile-view/v3.
    private async Task TryCollectProfilePlaylistsAsync(
        string encodedUser,
        List<string> orderedIds,
        HashSet<string> seen,
        CancellationToken ct)
    {
        try
        {
            string path = $"/user-profile-view/v3/profile/{encodedUser}?playlist_limit=200&artist_limit=0&episode_limit=0&market=from_token";
            byte[] bytes = await SendSpClientAsync(HttpMethod.Get, path, null, null, "application/json", isMutation: false, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
            var root = doc.RootElement;
            foreach (var item in root.Get("public_playlists").Or(root.Get("publicPlaylists")).Items())
            {
                string id = Format.ParseSpotifyPlaylistId(item.Str("uri"));
                if (id.Length == 22 && seen.Add(id))
                    orderedIds.Add(id);
            }
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or SpotifyTrackNotFoundException or SpotifyWriteException or JsonException or InvalidDataException or IOException ||
            ex is SpotifyAuthException { RequiresReauth: false })
        {
            // Keep empty playlist list when profile view is also unavailable.
        }
    }

    /// Fetches playlist summary metadata (length, owner, capabilities, cover, revision) without downloading tracks.
    public async Task<SpotifyPlaylistInfo?> GetPlaylistSummaryAsync(string playlistIdOrUrl, CancellationToken ct = default)
    {
        string id = ResolvePlaylistId(playlistIdOrUrl);
        if (id.Length != 22) return null;

        string path = $"/playlist/v2/playlist/{id}?decorate=revision,attributes,length,owner,capabilities&from=0&length=0";
        byte[] bytes = await SendSpClientAsync(HttpMethod.Get, path, null, null, "application/json", isMutation: false, ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
        return ParsePlaylistInfo(id, doc.RootElement);
    }

    /// Fetches a user or public Spotify playlist's metadata and all tracks hydrated with exact ISRCs via TRACK_V4.
    public Task<(SpotifyPlaylistInfo Info, List<SpotifyTrackInfo> Tracks)> GetPlaylistTracksAsync(
        string playlistIdOrUrl,
        CancellationToken ct = default,
        Action<int, int>? onProgress = null) =>
        GetPlaylistTracksAsync(playlistIdOrUrl, knownMetadata: null, ct, onProgress);

    /// Incremental variant: reuses immutable track metadata (title/artist/ISRC/cover) from <paramref name="knownMetadata"/>
    /// for unchanged track URIs and only fetches TRACK_V4 metadata for genuinely new URIs.
    public async Task<(SpotifyPlaylistInfo Info, List<SpotifyTrackInfo> Tracks)> GetPlaylistTracksAsync(
        string playlistIdOrUrl,
        IReadOnlyDictionary<string, SpotifyTrackInfo>? knownMetadata,
        CancellationToken ct = default,
        Action<int, int>? onProgress = null)
    {
        string id = ResolvePlaylistId(playlistIdOrUrl);
        if (id.Length != 22)
            throw new HumanError("Link o URI playlist Spotify non valido.");

        SpotifyPlaylistInfo? info = null;
        string initialRevision = "";
        var rawEntries = new List<(string Uri, DateTimeOffset? AddedAt, string? ItemId)>();
        int offset = 0;
        int lastTotalLength = 0;
        bool reachedEnd = false;
        const int pageSize = 200;

        while (offset < 20000)
        {
            ct.ThrowIfCancellationRequested();
            string path = $"/playlist/v2/playlist/{id}?decorate=revision,attributes,length,owner,capabilities&from={offset}&length={pageSize}";
            byte[] bytes = await SendSpClientAsync(HttpMethod.Get, path, null, null, "application/json", isMutation: false, ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
            var root = doc.RootElement;
            var pageInfo = ParsePlaylistInfo(id, root);
            if (pageInfo != null)
            {
                if (info == null)
                {
                    info = pageInfo;
                    initialRevision = pageInfo.Revision;
                }
                else if (initialRevision.Length > 0 && pageInfo.Revision.Length > 0 &&
                         !string.Equals(initialRevision, pageInfo.Revision, StringComparison.Ordinal))
                {
                    // Playlist changed mid-pagination — never merge pages from two revisions.
                    throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                }
            }

            int totalLength = root.Num("length", info?.Length ?? 0);
            if (totalLength > 0) lastTotalLength = totalLength;
            var contents = root.Get("contents");
            var items = contents.Get("items").Items().ToList();
            if (items.Count == 0)
            {
                reachedEnd = lastTotalLength == 0 || offset >= lastTotalLength;
                break;
            }

            foreach (var item in items)
            {
                string rawUri = item.Str("uri");
                string trackId = Format.ParseSpotifyTrackId(rawUri);
                if (trackId.Length != 22) continue; // Ignore podcast episodes / local files

                var attrs = item.Get("attributes");
                DateTimeOffset? addedAt = ParseTimestampMs(attrs.Get("timestamp"));
                string? itemId = attrs.Str("itemId", attrs.Str("item_id")) is { Length: > 0 } iid ? iid : null;
                rawEntries.Add(("spotify:track:" + trackId, addedAt, itemId));
            }

            offset += items.Count;
            onProgress?.Invoke(rawEntries.Count, Math.Max(totalLength, rawEntries.Count));

            bool truncated = contents.Yes("truncated");
            if (!truncated || (totalLength > 0 && offset >= totalLength))
            {
                reachedEnd = true;
                break;
            }

            // Fast parallel fetch for remaining pages of large playlists (>200 tracks) once totalLength is known.
            int effectiveTotal = Math.Min(lastTotalLength, 20000);
            if (offset == items.Count && items.Count == pageSize && effectiveTotal > offset)
            {
                var remainingOffsets = new List<int>();
                for (int nextOff = offset; nextOff < effectiveTotal; nextOff += pageSize)
                    remainingOffsets.Add(nextOff);

                if (remainingOffsets.Count > 1)
                {
                    var pageBuckets = new List<(string Uri, DateTimeOffset? AddedAt, string? ItemId)>[remainingOffsets.Count];
                    bool revisionMismatch = false;
                    using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    CancellationToken pCt = pageCts.Token;
                    using var pageGate = new SemaphoreSlim(4, 4);
                    var pageTasks = remainingOffsets.Select(async (pageOff, bucketIdx) =>
                    {
                        bool entered = false;
                        try
                        {
                            await pageGate.WaitAsync(pCt).ConfigureAwait(false);
                            entered = true;
                            string pPath = $"/playlist/v2/playlist/{id}?decorate=revision,attributes,length,owner,capabilities&from={pageOff}&length={pageSize}";
                            byte[] pBytes = await SendSpClientAsync(HttpMethod.Get, pPath, null, null, "application/json", isMutation: false, pCt).ConfigureAwait(false);
                            using var pDoc = JsonDocument.Parse(pBytes, SpotifySession.SafeJsonOptions);
                            var pRoot = pDoc.RootElement;
                            string pRev = Format.SafeTitle(pRoot.Str("revision"), 120);
                            if (initialRevision.Length > 0 && pRev.Length > 0 && !string.Equals(initialRevision, pRev, StringComparison.Ordinal))
                            {
                                Volatile.Write(ref revisionMismatch, true);
                                try { pageCts.Cancel(); } catch (ObjectDisposedException) { }
                                return;
                            }
                            var bucket = new List<(string Uri, DateTimeOffset? AddedAt, string? ItemId)>(pageSize);
                            foreach (var pItem in pRoot.Get("contents").Get("items").Items())
                            {
                                string pUri = pItem.Str("uri");
                                string pTid = Format.ParseSpotifyTrackId(pUri);
                                if (pTid.Length != 22) continue;
                                var pAttrs = pItem.Get("attributes");
                                DateTimeOffset? pAdded = ParseTimestampMs(pAttrs.Get("timestamp"));
                                string? pItemId = pAttrs.Str("itemId", pAttrs.Str("item_id")) is { Length: > 0 } piid ? piid : null;
                                bucket.Add(("spotify:track:" + pTid, pAdded, pItemId));
                            }
                            pageBuckets[bucketIdx] = bucket;
                        }
                        finally
                        {
                            if (entered) pageGate.Release();
                        }
                    }).ToList();

                    try
                    {
                        await Task.WhenAll(pageTasks).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (Volatile.Read(ref revisionMismatch) && !ct.IsCancellationRequested)
                    {
                        throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                    }
                    if (Volatile.Read(ref revisionMismatch))
                        throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));

                    foreach (var bucket in pageBuckets)
                    {
                        if (bucket != null) rawEntries.AddRange(bucket);
                    }
                    onProgress?.Invoke(rawEntries.Count, Math.Max(effectiveTotal, rawEntries.Count));
                    reachedEnd = true;
                    break;
                }
            }
        }

        if (info == null)
            throw new SpotifyTrackNotFoundException("Playlist Spotify non trovata o non accessibile.");
        if (!reachedEnd)
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));

        Dictionary<string, SpotifyTrackInfo> metadata;
        if (knownMetadata is { Count: > 0 } && rawEntries.Count > 0)
        {
            metadata = new Dictionary<string, SpotifyTrackInfo>(rawEntries.Count, StringComparer.Ordinal);
            var missingUris = new List<string>();
            var seenMissing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in rawEntries)
            {
                if (metadata.ContainsKey(entry.Uri)) continue;
                if (knownMetadata.TryGetValue(entry.Uri, out var cached) &&
                    cached != null &&
                    !string.IsNullOrWhiteSpace(cached.Title) &&
                    !string.IsNullOrWhiteSpace(cached.Artist))
                {
                    metadata[entry.Uri] = cached;
                }
                else if (seenMissing.Add(entry.Uri))
                {
                    missingUris.Add(entry.Uri);
                }
            }
            if (missingUris.Count > 0)
            {
                var fetched = await GetTracksMetadataAsync(missingUris, ct).ConfigureAwait(false);
                if (fetched.Count == 0 && metadata.Count == 0)
                    throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                foreach (var kv in fetched)
                    metadata[kv.Key] = kv.Value;
            }
        }
        else
        {
            metadata = await GetTracksMetadataAsync(rawEntries.Select(e => e.Uri), ct).ConfigureAwait(false);
            if (rawEntries.Count > 0 && metadata.Count == 0)
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        }

        var tracks = new List<SpotifyTrackInfo>(rawEntries.Count);
        foreach (var entry in rawEntries)
        {
            if (metadata.TryGetValue(entry.Uri, out var meta))
            {
                tracks.Add(meta with
                {
                    AddedAt = entry.AddedAt,
                    ItemId = entry.ItemId
                });
            }
        }

        info = info with { Length = Math.Max(info.Length, tracks.Count) };
        return (info, tracks);
    }

    /// Fetches all Liked Songs ("Brani che ti piacciono") via spclient collection/v2/paging + batch TRACK_V4 hydration.
    public async Task<(List<SpotifyTrackInfo> Tracks, string SyncToken)> GetLikedSongsAsync(
        CancellationToken ct = default,
        Action<int>? onProgress = null)
    {
        var profile = await GetProfileAsync(ct).ConfigureAwait(false);
        var rawEntries = new List<(string Uri, DateTimeOffset? AddedAt)>();
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string paginationToken = "";
        string syncToken = "";
        bool reachedEnd = false;

        for (int page = 0; page < 200; page++)
        {
            ct.ThrowIfCancellationRequested();
            object pagingBody = paginationToken.Length > 0
                ? new
                {
                    username = profile.Username,
                    set = "collection",
                    pagination_token = paginationToken,
                    limit = 300
                }
                : new
                {
                    username = profile.Username,
                    set = "collection",
                    limit = 300
                };
            byte[] reqJson = JsonSerializer.SerializeToUtf8Bytes(pagingBody);

            byte[] bytes = await SendSpClientAsync(
                HttpMethod.Post,
                "/collection/v2/paging",
                reqJson,
                "application/json",
                "application/json",
                isMutation: false,
                ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
            var root = doc.RootElement;
            string foundSync = root.Str("sync_token", root.Str("syncToken"));
            if (foundSync.Length > 0) syncToken = foundSync;

            var items = root.Get("items").Items().ToList();
            foreach (var item in items)
            {
                if (item.Yes("is_removed") || item.Yes("isRemoved")) continue;
                string trackId = Format.ParseSpotifyTrackId(item.Str("uri"));
                if (trackId.Length != 22) continue;

                DateTimeOffset? addedAt = ParseTimestampSeconds(item.Get("added_at").Or(item.Get("addedAt")));
                rawEntries.Add(("spotify:track:" + trackId, addedAt));
            }

            onProgress?.Invoke(rawEntries.Count);

            string nextToken = root.Str("next_page_token", root.Str("nextPageToken"));
            if (nextToken.Length == 0)
            {
                reachedEnd = true;
                break;
            }
            if (!seenTokens.Add(nextToken))
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            paginationToken = nextToken;
        }

        if (!reachedEnd)
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        if (rawEntries.Count == 0) return ([], syncToken);

        var metadata = await GetTracksMetadataAsync(rawEntries.Select(e => e.Uri), ct).ConfigureAwait(false);
        if (metadata.Count == 0)
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        var tracks = new List<SpotifyTrackInfo>(rawEntries.Count);
        foreach (var entry in rawEntries)
        {
            if (metadata.TryGetValue(entry.Uri, out var meta))
                tracks.Add(meta with { AddedAt = entry.AddedAt });
        }
        tracks.Sort((a, b) => (b.AddedAt ?? DateTimeOffset.MinValue).CompareTo(a.AddedAt ?? DateTimeOffset.MinValue));
        return (tracks, syncToken);
    }

    /// Lightweight delta sync for Liked Songs via /collection/v2/delta (~100ms).
    /// Returns only tracks added or removed since lastSyncToken, or DeltaPossible=false if a full re-sync is needed.
    public async Task<(bool DeltaPossible, List<(string Uri, DateTimeOffset? AddedAt, bool IsRemoved)> Changes, string SyncToken)>
        GetLikedSongsDeltaAsync(string lastSyncToken, CancellationToken ct = default)
    {
        var changes = new List<(string Uri, DateTimeOffset? AddedAt, bool IsRemoved)>();
        if (string.IsNullOrWhiteSpace(lastSyncToken))
            return (false, changes, "");

        var profile = await GetProfileAsync(ct).ConfigureAwait(false);
        byte[] reqJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            username = profile.Username,
            set = "collection",
            last_sync_token = lastSyncToken.Trim()
        });

        byte[] bytes = await SendSpClientAsync(
            HttpMethod.Post,
            "/collection/v2/delta",
            reqJson,
            "application/json",
            "application/json",
            isMutation: false,
            ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
        var root = doc.RootElement;
        bool deltaPossible = root.Get("delta_update_possible").ValueKind == JsonValueKind.True ||
                             root.Get("deltaUpdatePossible").ValueKind == JsonValueKind.True;
        string newSyncToken = root.Str("sync_token", root.Str("syncToken", lastSyncToken));
        if (!deltaPossible)
            return (false, changes, newSyncToken);

        foreach (var item in root.Get("items").Items())
        {
            string uri = SpotifyProtobuf.NormalizeTrackUri(item.Str("uri"));
            if (uri.Length == 0) continue;
            bool isRemoved = item.Get("is_removed").ValueKind == JsonValueKind.True ||
                             item.Get("isRemoved").ValueKind == JsonValueKind.True;
            var addedAt = ParseTimestampSeconds(item.Get("added_at").Or(item.Get("addedAt")));
            changes.Add((uri, addedAt, isRemoved));
        }

        return (true, changes, newSyncToken);
    }

    /// Checks whether one or more Spotify track URIs are saved in the user's Liked Songs collection.
    public async Task<Dictionary<string, bool>> ContainsLikedTracksAsync(
        IReadOnlyList<string> trackUris,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (trackUris.Count == 0) return result;

        var normalized = trackUris
            .Select(SpotifyProtobuf.NormalizeTrackUri)
            .Where(u => u.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (normalized.Count == 0) return result;

        var profile = await GetProfileAsync(ct).ConfigureAwait(false);

        foreach (var chunk in normalized.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            byte[] reqJson = JsonSerializer.SerializeToUtf8Bytes(new
            {
                username = profile.Username,
                set = "collection",
                items = chunk.Select(u => new { uri = u }).ToArray()
            });

            byte[] bytes = await SendSpClientAsync(
                HttpMethod.Post,
                "/collection/v2/contains",
                reqJson,
                "application/json",
                "application/json",
                isMutation: false,
                ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
            var foundArr = doc.RootElement.Get("found").Items().ToList();
            for (int i = 0; i < chunk.Length && i < foundArr.Count; i++)
                result[chunk[i]] = foundArr[i].ValueKind == JsonValueKind.True;
        }

        return result;
    }

    public async Task<bool> IsTrackLikedAsync(string trackUri, CancellationToken ct = default)
    {
        string norm = SpotifyProtobuf.NormalizeTrackUri(trackUri);
        if (norm.Length == 0) return false;
        var map = await ContainsLikedTracksAsync([norm], ct).ConfigureAwait(false);
        return map.TryGetValue(norm, out bool liked) && liked;
    }

    /// Batch-fetches full Spotify track metadata + exact ISRC via /extended-metadata/v0/extended-metadata
    /// (100 tracks per protobuf HTTP call, bounded concurrency 4), with 1-hop canonical_uri resolution
    /// for country-restricted / metadata-hidden relinked tracks.
    public async Task<Dictionary<string, SpotifyTrackInfo>> GetTracksMetadataAsync(
        IEnumerable<string> trackUris,
        CancellationToken ct = default)
    {
        var distinct = trackUris
            .Select(SpotifyProtobuf.NormalizeTrackUri)
            .Where(u => u.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var combined = new Dictionary<string, SpotifyTrackInfo>(distinct.Count, StringComparer.Ordinal);
        if (distinct.Count == 0) return combined;

        var redirects = new Dictionary<string, string>(StringComparer.Ordinal);
        await FetchMetadataBatchesAsync(distinct, combined, redirects, ct).ConfigureAwait(false);

        if (redirects.Count > 0)
        {
            var missingTargets = redirects.Values
                .Where(target => !combined.ContainsKey(target))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            Dictionary<string, SpotifyTrackInfo>? targetMeta = null;
            if (missingTargets.Count > 0)
            {
                targetMeta = new Dictionary<string, SpotifyTrackInfo>(missingTargets.Count, StringComparer.Ordinal);
                await FetchMetadataBatchesAsync(missingTargets, targetMeta, redirects: null, ct).ConfigureAwait(false);
            }

            foreach (var (originalUri, canonicalUri) in redirects)
            {
                if (combined.ContainsKey(originalUri)) continue;
                SpotifyTrackInfo? resolved = null;
                if (!combined.TryGetValue(canonicalUri, out resolved) && targetMeta != null)
                    targetMeta.TryGetValue(canonicalUri, out resolved);
                if (resolved == null) continue;

                string origId = Format.ParseSpotifyTrackId(originalUri);
                if (origId.Length == 22)
                    combined[originalUri] = resolved with { Uri = originalUri, Id = origId };
            }
        }

        return combined;
    }

    private async Task FetchMetadataBatchesAsync(
        List<string> uris,
        Dictionary<string, SpotifyTrackInfo> destination,
        Dictionary<string, string>? redirects,
        CancellationToken ct)
    {
        List<string> pending = uris;

        for (int pass = 0; pass <= MaxMetadataItemRetryPasses && pending.Count > 0; pass++)
        {
            ct.ThrowIfCancellationRequested();
            if (pass > 0)
                await _delayAsync(ComputeBackoffDelay(pass - 1), ct).ConfigureAwait(false);

            var requestedInPass = new HashSet<string>(pending, StringComparer.Ordinal);
            var transientFailed = new HashSet<string>(StringComparer.Ordinal);
            var chunks = pending.Chunk(100).ToList();

            if (chunks.Count == 1)
            {
                var decoded = await FetchMetadataChunkAsync(chunks[0], ct).ConfigureAwait(false);
                MergeDecodedMetadata(decoded, requestedInPass, destination, redirects, transientFailed);
            }
            else
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                CancellationToken workCt = linkedCts.Token;
                SpotifyAuthException? fatalAuth = null;
                using var gate = new SemaphoreSlim(4, 4);
                var chunkResults = new BatchedTrackMetadataResult?[chunks.Count];
                var tasks = chunks.Select(async (chunk, idx) =>
                {
                    bool entered = false;
                    try
                    {
                        await gate.WaitAsync(workCt).ConfigureAwait(false);
                        entered = true;
                        chunkResults[idx] = await FetchMetadataChunkAsync(chunk, workCt).ConfigureAwait(false);
                    }
                    catch (SpotifyAuthException ex)
                    {
                        Interlocked.CompareExchange(ref fatalAuth, ex, null);
                        try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
                        throw;
                    }
                    catch (OperationCanceledException) when (workCt.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        // Cancelled promptly after sibling fatal auth failure.
                    }
                    finally
                    {
                        if (entered) gate.Release();
                    }
                }).ToList();

                var allTask = Task.WhenAll(tasks);
                try
                {
                    await allTask.ConfigureAwait(false);
                }
                catch
                {
                    if (fatalAuth != null) throw fatalAuth;
                    if (allTask.Exception != null)
                    {
                        var authEx = allTask.Exception.InnerExceptions.FirstOrDefault(e => e is SpotifyAuthException);
                        if (authEx != null) throw authEx;
                        if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                    }
                    throw;
                }
                if (fatalAuth != null) throw fatalAuth;

                foreach (var decoded in chunkResults)
                {
                    if (decoded != null)
                        MergeDecodedMetadata(decoded, requestedInPass, destination, redirects, transientFailed);
                }
            }

            transientFailed.RemoveWhere(u =>
                destination.ContainsKey(u) || (redirects != null && redirects.ContainsKey(u)));

            if (transientFailed.Count == 0)
                return;

            pending = pending.Where(transientFailed.Contains).ToList();
        }

        if (pending.Count > 0)
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
    }

    private static void MergeDecodedMetadata(
        BatchedTrackMetadataResult decoded,
        HashSet<string> requestedInPass,
        Dictionary<string, SpotifyTrackInfo> destination,
        Dictionary<string, string>? redirects,
        HashSet<string> transientFailed)
    {
        foreach (var kv in decoded.Tracks)
        {
            destination[kv.Key] = kv.Value;
            redirects?.Remove(kv.Key);
            transientFailed.Remove(kv.Key);
        }
        if (redirects != null)
        {
            foreach (var kv in decoded.CanonicalRedirects)
            {
                if (!destination.ContainsKey(kv.Key))
                {
                    redirects[kv.Key] = kv.Value;
                    transientFailed.Remove(kv.Key);
                }
            }
        }
        foreach (string failedUri in decoded.TransientFailedUris)
        {
            if (requestedInPass.Contains(failedUri) &&
                !destination.ContainsKey(failedUri) &&
                (redirects == null || !redirects.ContainsKey(failedUri)))
            {
                transientFailed.Add(failedUri);
            }
        }
    }

    private async Task<BatchedTrackMetadataResult> FetchMetadataChunkAsync(
        string[] chunk,
        CancellationToken ct)
    {
        byte[] reqBytes = SpotifyProtobuf.EncodeBatchedTrackMetadataRequest(chunk);
        byte[] respBytes;
        try
        {
            respBytes = await SendSpClientAsync(
                HttpMethod.Post,
                "/extended-metadata/v0/extended-metadata",
                reqBytes,
                "application/x-protobuf",
                "application/x-protobuf",
                isMutation: false,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransientMetadataBatchException(ex, ct))
        {
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        }

        if (respBytes.Length == 0 && chunk.Length > 0)
        {
            return new BatchedTrackMetadataResult(
                new Dictionary<string, SpotifyTrackInfo>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal),
                new HashSet<string>(chunk, StringComparer.Ordinal),
                HasProviderTransientError: true);
        }

        var decoded = SpotifyProtobuf.DecodeBatchedTrackMetadata(respBytes);
        if (decoded.HasProviderTransientError)
        {
            foreach (string uri in chunk)
            {
                if (!decoded.Tracks.ContainsKey(uri) && !decoded.CanonicalRedirects.ContainsKey(uri))
                    decoded.TransientFailedUris.Add(uri);
            }
        }
        return decoded;
    }

    private static bool IsTransientMetadataBatchException(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        return ex switch
        {
            OperationCanceledException => true,
            IOException => true,
            HttpRequestException hre => hre.StatusCode == null || SpotifyProtobuf.IsTransientStatusCode((int)hre.StatusCode.Value),
            _ => false
        };
    }

    /// Searches Spotify tracks via Pathfinder v2 searchTracks (supports both "isrc:<ISRC>" and text queries).
    public async Task<List<SpotifyTrackInfo>> SearchTracksAsync(
        string searchTerm,
        int limit = 5,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(searchTerm)) return [];
        limit = Math.Clamp(limit, 1, 25);

        using var doc = await QueryPathfinderAsync(
            "searchTracks",
            SearchTracksHash,
            new
            {
                searchTerm = searchTerm.Trim(),
                offset = 0,
                limit,
                numberOfTopResults = Math.Min(limit, 5),
                includeAudiobooks = false,
                includeArtistHasConcertsField = false,
                includePreReleases = false,
                includeAuthors = false
            },
            ct).ConfigureAwait(false);

        var data = doc.RootElement.Get("data");
        var searchRoot = data.Get("searchV2").Or(data.Get("search"));
        var tracksNode = searchRoot.Get("tracksV2").Or(searchRoot.Get("tracks"));

        int totalCount = tracksNode.Num("totalCount", -1);
        if (totalCount == 0) return [];

        var results = new List<SpotifyTrackInfo>(limit);
        foreach (var wrapper in tracksNode.Get("items").Items())
        {
            var item = wrapper.Get("item").Get("data")
                .Or(wrapper.Get("item"))
                .Or(wrapper.Get("data"))
                .Or(wrapper);

            if (item.ValueKind != JsonValueKind.Object) continue;
            string typeName = item.Str("__typename");
            if (typeName.Length > 0 && !typeName.Equals("Track", StringComparison.OrdinalIgnoreCase))
                continue;

            string rawUri = item.Str("uri");
            string id = Format.ParseSpotifyTrackId(rawUri);
            if (id.Length != 22)
            {
                string rawId = item.Str("id");
                if (rawId.Length == 22 && SpotifyProtobuf.Base62ToGid(rawId) != null)
                    id = rawId;
            }
            if (id.Length != 22) continue;

            string title = Format.SafeTitle(item.Str("name"), 300);
            if (title.Length == 0) continue;

            var artistNames = new List<string>(4);
            foreach (var artistEntry in item.Get("artists").Get("items").Items())
            {
                string aName = Format.SafeTitle(
                    artistEntry.Get("profile").Str("name", artistEntry.Str("name")),
                    200);
                if (aName.Length > 0 && !artistNames.Contains(aName, StringComparer.Ordinal))
                    artistNames.Add(aName);
            }

            var albumNode = item.Get("albumOfTrack").Or(item.Get("album"));
            string albumName = Format.SafeTitle(albumNode.Str("name"), 300);
            string coverUrl = ExtractBestCoverFromSources(albumNode.Get("coverArt").Get("sources"));

            int durationMs = item.Get("duration").Num("totalMilliseconds",
                item.Get("trackDuration").Num("totalMilliseconds", item.Num("durationMs", 0)));
            bool isExplicit = string.Equals(
                item.Get("contentRating").Str("label"),
                "EXPLICIT",
                StringComparison.OrdinalIgnoreCase);

            results.Add(new SpotifyTrackInfo(
                Uri: "spotify:track:" + id,
                Id: id,
                Title: title,
                Artist: Format.SafeTitle(string.Join(", ", artistNames.Take(8)), 320),
                Album: albumName,
                DurationMs: Math.Max(0, durationMs),
                Isrc: null,
                CoverUrl: coverUrl,
                Explicit: isExplicit,
                Artists: artistNames.Count > 0 ? artistNames.Take(8).ToArray() : null));
        }

        return results;
    }

    /// Saves or removes a track in the user's Spotify Liked Songs via /collection/v2/write
    /// (JSON without client_update_id — live-verified HTTP 200), with Pathfinder addToLibrary/removeFromLibrary fallback.
    public async Task SetTrackLikedAsync(string trackUri, bool liked, CancellationToken ct = default)
    {
        string normUri = SpotifyProtobuf.NormalizeTrackUri(trackUri);
        if (normUri.Length == 0)
            throw new SpotifyWriteException("URI brano Spotify non valido.");

        var profile = await GetProfileAsync(ct).ConfigureAwait(false);
        int nowSec = (int)Math.Clamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1, int.MaxValue);

        byte[] jsonBody = JsonSerializer.SerializeToUtf8Bytes(new
        {
            username = profile.Username,
            set = "collection",
            items = new[]
            {
                new
                {
                    uri = normUri,
                    added_at = nowSec,
                    is_removed = !liked
                }
            }
        });

        try
        {
            await SendSpClientAsync(
                HttpMethod.Post,
                "/collection/v2/write",
                jsonBody,
                "application/json",
                "application/json",
                isMutation: true,
                ct).ConfigureAwait(false);
            return;
        }
        catch (SpotifyWriteException ex) when (ex.StatusCode is 400 or 404 or 415)
        {
            // Fallback to Pathfinder addToLibrary / removeFromLibrary mutation
        }

        string operation = liked ? "addToLibrary" : "removeFromLibrary";
        try
        {
            using var doc = await QueryPathfinderAsync(
                operation,
                ModifyLibraryHash,
                new { uris = new[] { normUri } },
                ct).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("errors", out var errs) &&
                errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
            {
                throw new SpotifyWriteException("Modifica Spotify non riuscita.", 400);
            }
        }
        catch (HttpRequestException ex)
        {
            int status = ex.StatusCode is { } code ? (int)code : 0;
            throw new SpotifyWriteException(
                status > 0 ? $"Modifica Spotify non riuscita (HTTP {status})." : "Modifica Spotify non riuscita.",
                status);
        }
    }

    /// Adds one track to the end of an editable Spotify playlist via /playlist/v2/playlist/{id}/changes.
    public Task<string> AddTrackToPlaylistAsync(string playlistIdOrUrl, string trackUri, CancellationToken ct = default) =>
        AddTracksToPlaylistAsync(playlistIdOrUrl, [trackUri], ct);

    /// Adds one or more tracks to the end of an editable Spotify playlist (batched by 100).
    public async Task<string> AddTracksToPlaylistAsync(
        string playlistIdOrUrl,
        IReadOnlyList<string> trackUris,
        CancellationToken ct = default)
    {
        string playlistId = ResolvePlaylistId(playlistIdOrUrl);
        if (playlistId.Length != 22)
            throw new SpotifyWriteException("ID playlist Spotify non valido.");

        var normalized = trackUris
            .Select(SpotifyProtobuf.NormalizeTrackUri)
            .Where(u => u.Length > 0)
            .ToList();
        if (normalized.Count == 0) return "";

        string lastRevision = "";
        foreach (var chunk in normalized.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            string nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                deltas = new[]
                {
                    new
                    {
                        ops = new[]
                        {
                            new
                            {
                                kind = "ADD",
                                add = new
                                {
                                    items = chunk.Select(u => new
                                    {
                                        uri = u,
                                        attributes = new { timestamp = nowMs }
                                    }).ToArray(),
                                    addLast = true
                                }
                            }
                        },
                        info = new { source = new { client = "CLIENT" } }
                    }
                },
                wantResultingRevisions = true
            });

            byte[] respBytes = await SendSpClientAsync(
                HttpMethod.Post,
                $"/playlist/v2/playlist/{playlistId}/changes",
                body,
                "application/json",
                "application/json",
                isMutation: true,
                ct).ConfigureAwait(false);

            lastRevision = ExtractRevision(respBytes);
        }

        return lastRevision;
    }

    /// Removes a track from an editable Spotify playlist via /playlist/v2/playlist/{id}/changes.
    /// Uses exact itemId when provided so duplicate occurrences are targeted accurately.
    public Task<string> RemoveTrackFromPlaylistAsync(
        string playlistIdOrUrl,
        string trackUri,
        string? itemId = null,
        CancellationToken ct = default) =>
        RemoveTracksFromPlaylistAsync(playlistIdOrUrl, [(trackUri, itemId)], ct);

    /// Removes one or more tracks from an editable Spotify playlist via /playlist/v2/playlist/{id}/changes.
    public async Task<string> RemoveTracksFromPlaylistAsync(
        string playlistIdOrUrl,
        IReadOnlyList<(string TrackUri, string? ItemId)> items,
        CancellationToken ct = default)
    {
        string playlistId = ResolvePlaylistId(playlistIdOrUrl);
        if (playlistId.Length != 22)
            throw new SpotifyWriteException("ID playlist Spotify non valido.");

        var normalized = new List<object>(items.Count);
        foreach (var (rawUri, itemId) in items)
        {
            string uri = SpotifyProtobuf.NormalizeTrackUri(rawUri);
            if (uri.Length == 0) continue;
            if (!string.IsNullOrWhiteSpace(itemId))
                normalized.Add(new { uri, attributes = new { itemId = itemId.Trim() } });
            else
                normalized.Add(new { uri });
        }
        if (normalized.Count == 0) return "";

        string lastRevision = "";
        foreach (var chunk in normalized.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                deltas = new[]
                {
                    new
                    {
                        ops = new[]
                        {
                            new
                            {
                                kind = "REM",
                                rem = new
                                {
                                    items = chunk,
                                    itemsAsKey = true
                                }
                            }
                        },
                        info = new { source = new { client = "CLIENT" } }
                    }
                },
                wantResultingRevisions = true
            });

            byte[] respBytes = await SendSpClientAsync(
                HttpMethod.Post,
                $"/playlist/v2/playlist/{playlistId}/changes",
                body,
                "application/json",
                "application/json",
                isMutation: true,
                ct).ConfigureAwait(false);

            lastRevision = ExtractRevision(respBytes);
        }

        return lastRevision;
    }

    /// Creates a new Spotify playlist, attaches it to the user's rootlist, and optionally appends initial tracks.
    public async Task<SpotifyPlaylistInfo> CreatePlaylistAsync(
        string name,
        string description = "",
        IReadOnlyList<string>? initialTrackUris = null,
        CancellationToken ct = default)
    {
        string safeName = Format.SafeTitle(name ?? "", 100);
        if (safeName.Length == 0)
            throw new SpotifyWriteException("Inserisci un nome valido per la playlist Spotify.");
        string safeDesc = Format.SafeTitle(description ?? "", 300);

        var profile = await GetProfileAsync(ct).ConfigureAwait(false);

        object values = safeDesc.Length > 0
            ? new { name = safeName, description = safeDesc }
            : new { name = safeName };

        byte[] createBody = JsonSerializer.SerializeToUtf8Bytes(new
        {
            ops = new[]
            {
                new
                {
                    kind = "UPDATE_LIST_ATTRIBUTES",
                    updateListAttributes = new
                    {
                        newAttributes = new { values }
                    }
                }
            }
        });

        byte[] createResp = await SendSpClientAsync(
            HttpMethod.Post,
            "/playlist/v2/playlist",
            createBody,
            "application/json",
            "application/json",
            isMutation: true,
            ct).ConfigureAwait(false);

        string playlistUri;
        string revision;
        using (var doc = JsonDocument.Parse(createResp, SpotifySession.SafeJsonOptions))
        {
            playlistUri = doc.RootElement.Str("uri");
            revision = doc.RootElement.Str("revision");
        }

        string playlistId = Format.ParseSpotifyPlaylistId(playlistUri);
        if (playlistId.Length != 22)
            throw new SpotifyWriteException("Spotify non ha restituito un URI valido per la nuova playlist.");

        // Attach the newly created playlist to the top of the user's rootlist.
        string nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        byte[] rootlistBody = JsonSerializer.SerializeToUtf8Bytes(new
        {
            deltas = new[]
            {
                new
                {
                    ops = new[]
                    {
                        new
                        {
                            kind = "ADD",
                            add = new
                            {
                                items = new[]
                                {
                                    new
                                    {
                                        uri = "spotify:playlist:" + playlistId,
                                        attributes = new { timestamp = nowMs }
                                    }
                                },
                                addFirst = true
                            }
                        }
                    },
                    info = new { source = new { client = "CLIENT" } }
                }
            },
            wantResultingRevisions = true
        });

        string encodedUser = Uri.EscapeDataString(profile.Username);
        await SendSpClientAsync(
            HttpMethod.Post,
            $"/playlist/v2/user/{encodedUser}/rootlist/changes",
            rootlistBody,
            "application/json",
            "application/json",
            isMutation: true,
            ct).ConfigureAwait(false);

        int trackCount = 0;
        if (initialTrackUris is { Count: > 0 })
        {
            var validInitial = initialTrackUris
                .Select(SpotifyProtobuf.NormalizeTrackUri)
                .Where(u => u.Length > 0)
                .ToList();
            if (validInitial.Count > 0)
            {
                string updatedRev = await AddTracksToPlaylistAsync(playlistId, validInitial, ct).ConfigureAwait(false);
                if (updatedRev.Length > 0) revision = updatedRev;
                trackCount = validInitial.Count;
            }
        }

        return new SpotifyPlaylistInfo(
            Id: playlistId,
            Uri: "spotify:playlist:" + playlistId,
            Name: safeName,
            Length: trackCount,
            OwnerUsername: profile.Username,
            CanView: true,
            CanEditItems: true,
            CoverUrl: "",
            Revision: revision,
            Description: safeDesc);
    }

    private readonly record struct RootlistItem(string Uri, string? ItemId);

    private static object MakeRootlistItemObject(RootlistItem item, bool includeItemId = true) =>
        includeItemId && !string.IsNullOrWhiteSpace(item.ItemId)
            ? new { uri = item.Uri, attributes = new { itemId = item.ItemId!.Trim() } }
            : new { uri = item.Uri };

    private async Task<(string EncodedUser, string Revision, List<RootlistItem> Items)> ReadRawRootlistItemsAsync(CancellationToken ct)
    {
        var profile = await GetProfileAsync(ct).ConfigureAwait(false);
        string encodedUser = Uri.EscapeDataString(profile.Username);
        var entries = new List<RootlistItem>();
        string initialRevision = "";
        bool reachedEnd = false;
        int offset = 0;
        const int pageSize = 200;
        while (offset < 5000)
        {
            ct.ThrowIfCancellationRequested();
            string path = $"/playlist/v2/user/{encodedUser}/rootlist?decorate=revision,attributes,length&from={offset}&length={pageSize}";
            byte[] bytes = await SendSpClientAsync(HttpMethod.Get, path, null, null, "application/json", isMutation: false, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes, SpotifySession.SafeJsonOptions);
            var root = doc.RootElement;
            string pageRev = root.Str("revision");
            if (initialRevision.Length == 0 && pageRev.Length > 0)
                initialRevision = pageRev;
            else if (initialRevision.Length > 0 && pageRev.Length > 0 && !string.Equals(initialRevision, pageRev, StringComparison.Ordinal))
                throw new SpotifyWriteException("Spotify rootlist changed during read; retry.");

            int totalLength = root.Num("length", 0);
            var contents = root.Get("contents");
            var items = contents.Get("items").Items().ToList();
            if (items.Count == 0)
            {
                reachedEnd = totalLength == 0 || offset >= totalLength;
                break;
            }
            foreach (var item in items)
            {
                var attrs = item.Get("attributes");
                string? itemId = attrs.Str("itemId", attrs.Str("item_id")) is { Length: > 0 } iid ? iid : null;
                entries.Add(new RootlistItem(item.Str("uri"), itemId));
            }

            bool hasPos = contents.Get("pos").ValueKind is JsonValueKind.Number or JsonValueKind.String;
            int pos = hasPos ? contents.Num("pos", offset) : offset;
            if (hasPos && pos < offset && pos + items.Count <= offset)
                break;
            int nextOffset = Math.Max(offset + items.Count, pos + items.Count);
            if (nextOffset <= offset)
                break;
            offset = nextOffset;

            bool truncated = contents.Yes("truncated");
            if (totalLength > 0 ? offset >= totalLength : !truncated)
            {
                reachedEnd = true;
                break;
            }
        }
        if (!reachedEnd)
            throw new SpotifyWriteException("Incomplete Spotify rootlist read.");
        return (encodedUser, initialRevision, entries);
    }

    private async Task PostRootlistOpsAsync(string encodedUser, object[] ops, CancellationToken ct, string? baseRevision = null)
    {
        if (ops.Length == 0) return;
        object delta = new { ops, info = new { source = new { client = "CLIENT" } } };
        object payload = string.IsNullOrEmpty(baseRevision)
            ? new { deltas = new[] { delta }, wantResultingRevisions = true }
            : new { baseRevision, deltas = new[] { delta }, wantResultingRevisions = true };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload);
        await SendSpClientAsync(
            HttpMethod.Post,
            $"/playlist/v2/user/{encodedUser}/rootlist/changes",
            body,
            "application/json",
            "application/json",
            isMutation: true,
            ct).ConfigureAwait(false);
    }

    private static string? EnclosingFolderIdAt(IReadOnlyList<string> uris, int index)
    {
        var stack = new Stack<string>();
        for (int i = 0; i < index && i < uris.Count; i++)
        {
            string u = uris[i];
            if (TryParseSpotifyFolderStart(u, out string fId, out _))
                stack.Push(fId);
            else if (TryParseSpotifyFolderEnd(u, out string endId) && stack.Count > 0)
            {
                if (string.Equals(stack.Peek(), endId, StringComparison.Ordinal))
                    stack.Pop();
                else
                {
                    var temp = new Stack<string>();
                    bool found = false;
                    while (stack.Count > 0)
                    {
                        string top = stack.Pop();
                        if (string.Equals(top, endId, StringComparison.Ordinal)) { found = true; break; }
                        temp.Push(top);
                    }
                    if (!found)
                        while (temp.Count > 0) stack.Push(temp.Pop());
                }
            }
        }
        return stack.Count > 0 ? stack.Peek() : null;
    }

    private static string ParentFolderDisplayPrefixAt(IReadOnlyList<string> uris, int index)
    {
        var stack = new Stack<(string Id, string Name)>();
        for (int i = 0; i < index && i < uris.Count; i++)
        {
            string u = uris[i];
            if (TryParseSpotifyFolderStart(u, out string fId, out string fName))
            {
                string display = stack.Count > 0
                    ? Format.SafeTitle(stack.Peek().Name + " / " + fName, Services.PlaylistFolder.MaxNameLength)
                    : fName;
                stack.Push((fId, display.Length > 0 ? display : fName));
            }
            else if (TryParseSpotifyFolderEnd(u, out string endId) && stack.Count > 0)
            {
                if (string.Equals(stack.Peek().Id, endId, StringComparison.Ordinal))
                    stack.Pop();
                else
                {
                    var temp = new Stack<(string Id, string Name)>();
                    bool found = false;
                    while (stack.Count > 0)
                    {
                        var top = stack.Pop();
                        if (string.Equals(top.Id, endId, StringComparison.Ordinal)) { found = true; break; }
                        temp.Push(top);
                    }
                    if (!found)
                        while (temp.Count > 0) stack.Push(temp.Pop());
                }
            }
        }
        return stack.Count > 0 ? stack.Peek().Name + " / " : "";
    }

    public async Task<string> CreateFolderAsync(string name, CancellationToken ct = default)
    {
        string safeName = Format.SafeTitle(name ?? "", Services.PlaylistFolder.MaxNameLength);
        if (safeName.Length == 0)
            throw new SpotifyWriteException("Invalid Spotify folder name.");
        var profile = await GetProfileAsync(ct).ConfigureAwait(false);
        string encodedUser = Uri.EscapeDataString(profile.Username);
        string folderId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        string encodedName = Uri.EscapeDataString(safeName);
        string nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        await PostRootlistOpsAsync(encodedUser,
        [
            new
            {
                kind = "ADD",
                add = new
                {
                    items = new object[]
                    {
                        new { uri = $"spotify:start-group:{folderId}:{encodedName}", attributes = new { timestamp = nowMs } },
                        new { uri = $"spotify:end-group:{folderId}", attributes = new { timestamp = nowMs } }
                    },
                    addFirst = true
                }
            }
        ], ct).ConfigureAwait(false);
        return folderId;
    }

    public async Task RenameFolderAsync(string folderId, string newName, CancellationToken ct = default)
    {
        string safeName = Format.SafeTitle(newName ?? "", Services.PlaylistFolder.MaxNameLength);
        if (string.IsNullOrWhiteSpace(folderId) || safeName.Length == 0) return;
        var (encodedUser, rev, items) = await ReadRawRootlistItemsAsync(ct).ConfigureAwait(false);
        var uris = items.Select(x => x.Uri).ToList();
        string prefix = $"spotify:start-group:{folderId}:";
        int startIdx = items.FindIndex(x => x.Uri.StartsWith(prefix, StringComparison.Ordinal));
        if (startIdx < 0) return;
        string parentPrefix = ParentFolderDisplayPrefixAt(uris, startIdx);
        if (parentPrefix.Length > 0 && safeName.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase) &&
            safeName.Length > parentPrefix.Length)
            safeName = Format.SafeTitle(safeName[parentPrefix.Length..], Services.PlaylistFolder.MaxNameLength);
        if (safeName.Length == 0) return;
        var oldItem = items[startIdx];
        string encodedName = Uri.EscapeDataString(safeName);
        string newStartUri = $"spotify:start-group:{folderId}:{encodedName}";
        if (string.Equals(oldItem.Uri, newStartUri, StringComparison.Ordinal)) return;

        // Primary: atomic in-place UPDATE_ITEM_URIS (playlist4_external.proto Op.Kind.UPDATE_ITEM_URIS = 7).
        try
        {
            await PostRootlistOpsAsync(encodedUser,
            [
                new
                {
                    kind = "UPDATE_ITEM_URIS",
                    updateItemUris = new
                    {
                        uriReplacements = new[]
                        {
                            new
                            {
                                item = MakeRootlistItemObject(oldItem, includeItemId: true),
                                newUri = newStartUri
                            }
                        }
                    }
                }
            ], ct).ConfigureAwait(false);
            return;
        }
        catch (SpotifyWriteException ex) when (ex.StatusCode == 400) { }

        string nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var newStartEntry = new[] { new { uri = newStartUri, attributes = new { timestamp = nowMs } } };

        // Fallback 1: Keyed REM + item-anchored ADD (no fragile index or baseVersion required).
        try
        {
            object anchoredAdd = startIdx == 0
                ? new { addFirst = true, items = newStartEntry }
                : startIdx + 1 < items.Count
                    ? new { addBeforeItem = MakeRootlistItemObject(items[startIdx + 1], includeItemId: true), items = newStartEntry }
                    : new { addLast = true, items = newStartEntry };
            await PostRootlistOpsAsync(encodedUser,
            [
                new { kind = "REM", rem = new { items = new[] { MakeRootlistItemObject(oldItem, includeItemId: true) }, itemsAsKey = true } },
                new { kind = "ADD", add = anchoredAdd }
            ], ct).ConfigureAwait(false);
            return;
        }
        catch (SpotifyWriteException ex) when (ex.StatusCode == 400) { }

        // Fallback 2: Keyed REM + index ADD with top-level ListChanges.baseRevision.
        object indexAdd = startIdx == 0
            ? new { addFirst = true, items = newStartEntry }
            : new { fromIndex = startIdx, items = newStartEntry };
        await PostRootlistOpsAsync(encodedUser,
        [
            new { kind = "REM", rem = new { items = new[] { MakeRootlistItemObject(oldItem, includeItemId: false) }, itemsAsKey = true } },
            new { kind = "ADD", add = indexAdd }
        ], ct, string.IsNullOrEmpty(rev) ? null : rev).ConfigureAwait(false);
    }

    public async Task DeleteFolderAsync(string folderId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderId)) return;
        var (encodedUser, _, items) = await ReadRawRootlistItemsAsync(ct).ConfigureAwait(false);
        string startPrefix = $"spotify:start-group:{folderId}:";
        string endUri = $"spotify:end-group:{folderId}";
        int startIdx = items.FindIndex(x => x.Uri.StartsWith(startPrefix, StringComparison.Ordinal));
        int endIdx = items.FindIndex(x => string.Equals(x.Uri, endUri, StringComparison.Ordinal));
        if (startIdx < 0 && endIdx < 0) return;
        // Keyed REM by exact unique folder marker URI: impossible to accidentally remove any user playlist even on concurrent edits.
        object[] BuildRemItems(bool includeItemId)
        {
            var list = new List<object>(2);
            if (endIdx >= 0) list.Add(MakeRootlistItemObject(items[endIdx], includeItemId));
            if (startIdx >= 0) list.Add(MakeRootlistItemObject(items[startIdx], includeItemId));
            return list.ToArray();
        }
        bool hasAnyItemId = (startIdx >= 0 && !string.IsNullOrWhiteSpace(items[startIdx].ItemId)) ||
                            (endIdx >= 0 && !string.IsNullOrWhiteSpace(items[endIdx].ItemId));
        try
        {
            await PostRootlistOpsAsync(encodedUser,
            [
                new { kind = "REM", rem = new { items = BuildRemItems(includeItemId: hasAnyItemId), itemsAsKey = true } }
            ], ct).ConfigureAwait(false);
        }
        catch (SpotifyWriteException ex) when (ex.StatusCode == 400 && hasAnyItemId)
        {
            await PostRootlistOpsAsync(encodedUser,
            [
                new { kind = "REM", rem = new { items = BuildRemItems(includeItemId: false), itemsAsKey = true } }
            ], ct).ConfigureAwait(false);
        }
    }

    public async Task MovePlaylistsToFolderAsync(IReadOnlyList<string> playlistIds, string? targetFolderId, CancellationToken ct = default)
    {
        if (playlistIds.Count == 0) return;
        var (encodedUser, rev, items) = await ReadRawRootlistItemsAsync(ct).ConfigureAwait(false);
        if (items.Count == 0) return;

        var uris = items.Select(x => x.Uri).ToList();
        string? startPrefix = string.IsNullOrWhiteSpace(targetFolderId) ? null : $"spotify:start-group:{targetFolderId}:";
        int initialStartIdx = startPrefix == null
            ? -1
            : items.FindIndex(x => x.Uri.StartsWith(startPrefix, StringComparison.Ordinal));
        if (startPrefix != null && initialStartIdx < 0)
            return;

        // Collect unique exact rootlist entries that genuinely need moving.
        var toMoveItems = new List<RootlistItem>();
        var seenPids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawId in playlistIds)
        {
            string pid = ResolvePlaylistId(rawId);
            if (pid.Length != 22 || !seenPids.Add(pid)) continue;
            int idx = items.FindIndex(x => string.Equals(Format.ParseSpotifyPlaylistId(x.Uri), pid, StringComparison.Ordinal));
            if (idx < 0) continue;
            string? enclosing = EnclosingFolderIdAt(uris, idx);
            if (startPrefix != null)
            {
                if (string.Equals(enclosing, targetFolderId, StringComparison.Ordinal)) continue;
            }
            else
            {
                if (enclosing == null) continue;
            }
            toMoveItems.Add(items[idx]);
        }
        if (toMoveItems.Count == 0) return;

        RootlistItem? targetStartItem = initialStartIdx >= 0 ? items[initialStartIdx] : null;
        bool hasAnyItemId = toMoveItems.Any(x => !string.IsNullOrWhiteSpace(x.ItemId)) ||
                            (targetStartItem.HasValue && !string.IsNullOrWhiteSpace(targetStartItem.Value.ItemId));

        object[] BuildKeyedMoveOps(bool includeItemId)
        {
            var movedObjs = toMoveItems.Select(x => MakeRootlistItemObject(x, includeItemId)).ToArray();
            object movPayload = targetStartItem.HasValue
                ? new { items = movedObjs, addAfterItem = MakeRootlistItemObject(targetStartItem.Value, includeItemId) }
                : new { items = movedObjs, addFirst = true };
            return [new { kind = "MOV", mov = movPayload }];
        }

        // Primary: Spotify 1.2.52 item-keyed MOV (playlist4_external.proto Mov.items + add_after_item / add_first).
        // Atomic, immune to concurrent index drift, and requires no baseVersion inside Delta.
        try
        {
            await PostRootlistOpsAsync(encodedUser, BuildKeyedMoveOps(includeItemId: hasAnyItemId), ct).ConfigureAwait(false);
            return;
        }
        catch (SpotifyWriteException ex) when (ex.StatusCode == 400) { }

        if (hasAnyItemId)
        {
            try
            {
                await PostRootlistOpsAsync(encodedUser, BuildKeyedMoveOps(includeItemId: false), ct).ConfigureAwait(false);
                return;
            }
            catch (SpotifyWriteException ex) when (ex.StatusCode == 400) { }
        }

        if (!string.IsNullOrEmpty(rev))
        {
            try
            {
                await PostRootlistOpsAsync(encodedUser, BuildKeyedMoveOps(includeItemId: hasAnyItemId), ct, rev).ConfigureAwait(false);
                return;
            }
            catch (SpotifyWriteException ex) when (ex.StatusCode == 400) { }
        }

        // Index-based MOV fallback (with top-level ListChanges.baseRevision, then revisionless).
        var simUris = new List<string>(uris);
        var indexOps = new List<object>();
        foreach (var moving in toMoveItems)
        {
            string pid = Format.ParseSpotifyPlaylistId(moving.Uri);
            int fromIdx = simUris.FindIndex(u => string.Equals(Format.ParseSpotifyPlaylistId(u), pid, StringComparison.Ordinal));
            if (fromIdx < 0) continue;
            string? enclosing = EnclosingFolderIdAt(simUris, fromIdx);
            int toIdx;
            if (startPrefix != null)
            {
                if (string.Equals(enclosing, targetFolderId, StringComparison.Ordinal)) continue;
                int startIdx = simUris.FindIndex(u => u.StartsWith(startPrefix, StringComparison.Ordinal));
                if (startIdx < 0) continue;
                toIdx = startIdx + 1;
            }
            else
            {
                if (enclosing == null) continue;
                toIdx = 0;
            }
            if (fromIdx == toIdx || fromIdx + 1 == toIdx) continue;
            indexOps.Add(new { kind = "MOV", mov = new { fromIndex = fromIdx, length = 1, toIndex = toIdx } });
            string movedUri = simUris[fromIdx];
            simUris.RemoveAt(fromIdx);
            int insertAt = fromIdx < toIdx ? toIdx - 1 : toIdx;
            simUris.Insert(Math.Clamp(insertAt, 0, simUris.Count), movedUri);
        }
        if (indexOps.Count == 0) return;

        if (!string.IsNullOrEmpty(rev))
        {
            try
            {
                await PostRootlistOpsAsync(encodedUser, indexOps.ToArray(), ct, rev).ConfigureAwait(false);
                return;
            }
            catch (SpotifyWriteException ex) when (ex.StatusCode == 400) { }
        }

        await PostRootlistOpsAsync(encodedUser, indexOps.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> QueryPathfinderAsync(
        string operationName,
        string sha256Hash,
        object variables,
        CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            operationName,
            variables,
            extensions = new
            {
                persistedQuery = new
                {
                    version = 1,
                    sha256Hash
                }
            }
        });

        bool refreshedAuth = false;
        bool forceRefreshThisAttempt = false;
        string? rejectedAccess = null;
        string? rejectedClient = null;
        int transientRetries = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Post, PathfinderUrl)
            {
                Content = new ByteArrayContent(payload)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "UTF-8" };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            bool doRefresh = forceRefreshThisAttempt;
            string? rejAccess = rejectedAccess;
            string? rejClient = rejectedClient;
            forceRefreshThisAttempt = false;
            rejectedAccess = null;
            rejectedClient = null;
            await _session.ApplyHeadersAsync(req, ct, forceRefreshAccess: doRefresh, forceRefreshClient: doRefresh,
                rejectedAccessToken: rejAccess, rejectedClientToken: rejClient).ConfigureAwait(false);
            string? sentAccess = req.Headers.Authorization?.Parameter;
            string? sentClient = req.Headers.TryGetValues("client-token", out var cVals) ? cVals.FirstOrDefault() : null;

            using var res = await _session.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            byte[] raw = await SpotifySession.ReadBoundedBytesAsync(res, SpotifySession.MaxApiResponseBytes, ct).ConfigureAwait(false);

            if (res.StatusCode == HttpStatusCode.Unauthorized && !refreshedAuth)
            {
                refreshedAuth = true;
                forceRefreshThisAttempt = true;
                rejectedAccess = sentAccess;
                rejectedClient = sentClient;
                continue;
            }
            if (res.StatusCode == HttpStatusCode.TooManyRequests && transientRetries < 2)
            {
                await DelayRetryAfterAsync(res, transientRetries, ct).ConfigureAwait(false);
                transientRetries++;
                continue;
            }
            if ((int)res.StatusCode is 502 or 503 or 504 && transientRetries < 2)
            {
                await _delayAsync(TimeSpan.FromMilliseconds(350 * (transientRetries + 1)), ct).ConfigureAwait(false);
                transientRetries++;
                continue;
            }
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new SpotifyAuthException($"Accesso Spotify negato (HTTP {(int)res.StatusCode}).", requiresReauth: res.StatusCode == HttpStatusCode.Unauthorized);
            if (!res.IsSuccessStatusCode)
                throw new HttpRequestException($"Pathfinder {operationName} fallito (HTTP {(int)res.StatusCode}).", null, res.StatusCode);

            return JsonDocument.Parse(raw, SpotifySession.SafeJsonOptions);
        }
    }

    private async Task<byte[]> SendSpClientAsync(
        HttpMethod method,
        string pathAndQuery,
        byte[]? body,
        string? contentType,
        string accept,
        bool isMutation,
        CancellationToken ct)
    {
        if (!IsSafeSpClientPath(pathAndQuery))
            throw new ArgumentException("Invalid spclient path.", nameof(pathAndQuery));

        bool refreshedAuth = false;
        bool forceRefreshThisAttempt = false;
        string? rejectedAccess = null;
        string? rejectedClient = null;
        int maxTransientRetries = isMutation ? 0 : MaxSpClientReadTransientRetries;
        int transientRetries = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string baseUrl = await _session.GetSpClientBaseUrlAsync(ct).ConfigureAwait(false);
            string url = baseUrl + pathAndQuery;

            using var req = new HttpRequestMessage(method, url);
            if (body != null)
            {
                req.Content = new ByteArrayContent(body);
                if (!string.IsNullOrEmpty(contentType))
                {
                    // SpClient /collection/v2/* strictly rejects "; charset=UTF-8" with HTTP 400.
                    // Send exact media type ("application/json" per RFC 8259, or "application/x-protobuf").
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                }
            }
            if (!string.IsNullOrEmpty(accept))
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));

            bool doRefresh = forceRefreshThisAttempt;
            string? rejAccess = rejectedAccess;
            string? rejClient = rejectedClient;
            forceRefreshThisAttempt = false;
            rejectedAccess = null;
            rejectedClient = null;
            await _session.ApplyHeadersAsync(req, ct, forceRefreshAccess: doRefresh, forceRefreshClient: doRefresh,
                rejectedAccessToken: rejAccess, rejectedClientToken: rejClient).ConfigureAwait(false);
            string? sentAccess = req.Headers.Authorization?.Parameter;
            string? sentClient = req.Headers.TryGetValues("client-token", out var cVals) ? cVals.FirstOrDefault() : null;

            HttpResponseMessage? res = null;
            byte[] raw;
            try
            {
                res = await _session.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                raw = await SpotifySession.ReadBoundedBytesAsync(res, SpotifySession.MaxApiResponseBytes, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!isMutation && IsTransientTransportException(ex, ct))
            {
                res?.Dispose();
                _session.ReportSpClientFailure(baseUrl);
                if (transientRetries < maxTransientRetries)
                {
                    await _delayAsync(ComputeBackoffDelay(transientRetries), ct).ConfigureAwait(false);
                    transientRetries++;
                    continue;
                }
                if (ex is OperationCanceledException)
                    throw new HttpRequestException("Richiesta Spotify scaduta (timeout).", ex, HttpStatusCode.RequestTimeout);
                throw;
            }
            catch
            {
                res?.Dispose();
                throw;
            }

            using (res)
            {
                if (res.StatusCode == HttpStatusCode.Unauthorized && !refreshedAuth)
                {
                    refreshedAuth = true;
                    forceRefreshThisAttempt = true;
                    rejectedAccess = sentAccess;
                    rejectedClient = sentClient;
                    continue;
                }

                int statusCode = (int)res.StatusCode;
                if (!isMutation && SpotifyProtobuf.IsTransientStatusCode(statusCode) && transientRetries < maxTransientRetries)
                {
                    if (res.StatusCode != HttpStatusCode.TooManyRequests)
                        _session.ReportSpClientFailure(baseUrl);
                    await DelayRetryAfterAsync(res, transientRetries, ct).ConfigureAwait(false);
                    transientRetries++;
                    continue;
                }

                if (res.StatusCode == HttpStatusCode.Unauthorized)
                    throw new SpotifyAuthException("Sessione Spotify scaduta. Ricollega il tuo account.", requiresReauth: true);

                if (!res.IsSuccessStatusCode)
                {
                    if (isMutation)
                    {
                        if (raw.Length > 0)
                        {
                            string snippet = Encoding.UTF8.GetString(raw, 0, Math.Min(raw.Length, 180));
                            snippet = new string(snippet.Where(c => !char.IsControl(c) || c == ' ').ToArray()).Trim();
                            if (snippet.Length > 0)
                                System.Diagnostics.Debug.WriteLine($"ONDA Spotify mutation HTTP {statusCode}: {snippet}");
                        }
                        throw new SpotifyWriteException($"Modifica Spotify non riuscita (HTTP {statusCode}).", statusCode);
                    }
                    if (res.StatusCode == HttpStatusCode.NotFound)
                        throw new SpotifyTrackNotFoundException("Contenuto Spotify non trovato.");
                    if (res.StatusCode == HttpStatusCode.Forbidden)
                        throw new SpotifyAuthException("Accesso negato alla risorsa Spotify.");
                    throw new HttpRequestException($"Richiesta Spotify fallita (HTTP {statusCode}).", null, res.StatusCode);
                }

                return raw;
            }
        }
    }

    private static SpotifyPlaylistInfo? ParsePlaylistInfo(string id, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var attrs = root.Get("attributes");
        if (attrs.Yes("deletedByOwner") || attrs.Yes("deleted_by_owner")) return null;

        string name = Format.SafeTitle(attrs.Str("name"), 130);
        if (name.Length == 0) name = "Playlist Spotify";
        string description = Format.SafeTitle(attrs.Str("description"), 220);
        int length = Math.Max(0, root.Num("length", 0));
        string owner = Format.SafeTitle(root.Str("ownerUsername", root.Str("owner_username")), 120);
        string revision = Format.SafeTitle(root.Str("revision"), 120);

        var caps = root.Get("capabilities");
        bool canView = caps.Get("canView").ValueKind == JsonValueKind.False
            ? false
            : caps.Get("can_view").ValueKind != JsonValueKind.False;
        bool canEditItems = caps.Yes("canEditItems") || caps.Yes("can_edit_items");

        string coverUrl = ExtractPlaylistCoverUrl(attrs);

        return new SpotifyPlaylistInfo(
            Id: id,
            Uri: "spotify:playlist:" + id,
            Name: name,
            Length: length,
            OwnerUsername: owner,
            CanView: canView,
            CanEditItems: canEditItems,
            CoverUrl: coverUrl,
            Revision: revision,
            Description: description);
    }

    private static string ExtractPlaylistCoverUrl(JsonElement attrs)
    {
        var sizes = attrs.Get("pictureSize").Or(attrs.Get("picture_size")).Items().ToList();
        if (sizes.Count > 0)
        {
            string bestUrl = "";
            int bestRank = -1;
            foreach (var entry in sizes)
            {
                string valid = Format.SpotifyCoverUrl(entry.Str("url"));
                if (valid.Length == 0) continue;
                string target = entry.Str("targetName", entry.Str("target_name")).ToLowerInvariant();
                int rank = target switch
                {
                    "large" or "xlarge" => 4,
                    "default" => 3,
                    "medium" => 2,
                    "small" => 1,
                    _ => 2
                };
                if (rank > bestRank)
                {
                    bestRank = rank;
                    bestUrl = valid;
                }
            }
            if (bestUrl.Length > 0) return bestUrl;
        }

        string pictureB64 = attrs.Str("picture");
        if (pictureB64.Length is >= 16 and <= 128)
        {
            try
            {
                byte[] raw = Convert.FromBase64String(pictureB64);
                if (raw.Length is >= 16 and <= 64)
                {
                    string hex = Convert.ToHexString(raw).ToLowerInvariant();
                    string url = Format.SpotifyCoverUrl("https://i.scdn.co/image/" + hex);
                    if (url.Length > 0) return url;
                }
            }
            catch (FormatException)
            {
                // Ignore malformed base64 picture attribute
            }
        }
        return "";
    }

    private static string ExtractAvatarUrl(JsonElement avatarNode)
    {
        if (avatarNode.ValueKind == JsonValueKind.String)
            return Format.SpotifyCoverUrl(avatarNode.GetString());
        if (avatarNode.ValueKind == JsonValueKind.Object)
        {
            string direct = Format.SpotifyCoverUrl(avatarNode.Str("url"));
            if (direct.Length > 0) return direct;
            return ExtractBestCoverFromSources(avatarNode.Get("sources"));
        }
        return "";
    }

    private static string ExtractBestCoverFromSources(JsonElement sources)
    {
        string bestUrl = "";
        int bestScore = -1;
        foreach (var src in sources.Items())
        {
            string valid = Format.SpotifyCoverUrl(src.Str("url"));
            if (valid.Length == 0) continue;
            int width = src.Num("width", 0);
            int score = width is >= 600 and <= 700 ? 4 :
                        width is >= 280 and <= 360 ? 3 :
                        width >= 200 ? 2 : 1;
            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = valid;
            }
        }
        return bestUrl;
    }

    private static string ResolvePlaylistId(string playlistIdOrUrl)
    {
        if (string.IsNullOrWhiteSpace(playlistIdOrUrl)) return "";
        string parsed = Format.ParseSpotifyPlaylistId(playlistIdOrUrl);
        if (parsed.Length == 22) return parsed;
        string trimmed = playlistIdOrUrl.Trim();
        return trimmed.Length == 22 && SpotifyProtobuf.Base62ToGid(trimmed) != null ? trimmed : "";
    }

    private const long MinUnixSeconds = 946_684_800L;       // 2000-01-01T00:00:00Z
    private const long MaxUnixSeconds = 4_102_444_800L;     // 2100-01-01T00:00:00Z
    private const long MinUnixMs = 946_684_800_000L;        // 2000-01-01T00:00:00Z
    private const long MaxUnixMs = 4_102_444_800_000L;      // 2100-01-01T00:00:00Z

    private static bool IsSafeUsername(string username)
    {
        if (string.IsNullOrEmpty(username) || username.Length > 128) return false;
        if (username is "." or "..") return false;
        for (int i = 0; i < username.Length; i++)
        {
            char c = username[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '?' or '#')
                return false;
        }
        return true;
    }

    private static bool IsSafeSpClientPath(string pathAndQuery)
    {
        if (string.IsNullOrEmpty(pathAndQuery) || pathAndQuery.Length > 2048) return false;
        if (pathAndQuery[0] != '/' || pathAndQuery.StartsWith("//", StringComparison.Ordinal)) return false;
        for (int i = 0; i < pathAndQuery.Length; i++)
        {
            char c = pathAndQuery[i];
            if (char.IsControl(c) || c == '\\') return false;
        }
        return true;
    }

    private static DateTimeOffset? ParseTimestampMs(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long ms) && ms is >= MinUnixMs and <= MaxUnixMs)
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        if (el.ValueKind == JsonValueKind.String &&
            long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sms) &&
            sms is >= MinUnixMs and <= MaxUnixMs)
            return DateTimeOffset.FromUnixTimeMilliseconds(sms);
        return null;
    }

    private static DateTimeOffset? ParseTimestampSeconds(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long val))
        {
            if (val is >= MinUnixSeconds and <= MaxUnixSeconds) return DateTimeOffset.FromUnixTimeSeconds(val);
            if (val is >= MinUnixMs and <= MaxUnixMs) return DateTimeOffset.FromUnixTimeMilliseconds(val);
            return null;
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString() ?? "";
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sval))
            {
                if (sval is >= MinUnixSeconds and <= MaxUnixSeconds) return DateTimeOffset.FromUnixTimeSeconds(sval);
                if (sval is >= MinUnixMs and <= MaxUnixMs) return DateTimeOffset.FromUnixTimeMilliseconds(sval);
                return null;
            }
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) && dt.Year is >= 2000 and <= 2100)
                return dt;
        }
        return null;
    }

    private static string ExtractRevision(byte[] respBytes)
    {
        if (respBytes.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(respBytes, SpotifySession.SafeJsonOptions);
            var root = doc.RootElement;
            string rev = root.Str("revision");
            if (rev.Length > 0) return rev;
            foreach (var r in root.Get("resultingRevisions").Or(root.Get("resulting_revisions")).Items())
            {
                if (r.GetString() is { Length: > 0 } s) rev = s;
            }
            return rev;
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static bool IsTransientTransportException(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested &&
        ex is HttpRequestException or IOException or OperationCanceledException;

    private static TimeSpan ComputeBackoffDelay(int retryIndex) =>
        TimeSpan.FromMilliseconds(Math.Min(5000, 250 * (1 << Math.Clamp(retryIndex, 0, 5))));

    private static TimeSpan? TryGetRetryAfterDelay(HttpResponseMessage res)
    {
        var retryAfter = res.Headers.RetryAfter;
        if (retryAfter == null) return null;
        if (retryAfter.Delta is { } delta) return delta;
        if (retryAfter.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }

    private async Task DelayRetryAfterAsync(HttpResponseMessage res, int retryIndex, CancellationToken ct)
    {
        TimeSpan? headerDelay = TryGetRetryAfterDelay(res);
        TimeSpan delay = headerDelay.HasValue
            ? TimeSpan.FromMilliseconds(Math.Clamp(headerDelay.Value.TotalMilliseconds, 100, 5000))
            : ComputeBackoffDelay(retryIndex);
        await _delayAsync(delay, ct).ConfigureAwait(false);
    }
}
