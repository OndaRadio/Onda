using RadioMixer.Services.Spotify;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Display rows come from the original playlist even when sorted or filtered.
    // A track URI identifies a recording, whereas an itemId identifies one occurrence.
    private static List<(string TrackUri, string? ItemId)> SpotifyRemovalTargets(
        Mix list, List<Track> songs, List<SpotifyTrackInfo> raw)
    {
        List<(string TrackUri, string? ItemId)> targets = [];
        if (list.Tracks.Count != raw.Count) return targets;

        var positions = new Dictionary<Track, int>(ReferenceEqualityComparer.Instance);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < raw.Count; i++)
        {
            var row = list.Tracks[i];
            if (!positions.TryAdd(row, i)) positions[row] = -1;
            if (raw[i].ItemId is { } id && !ids.Add(id.Trim())) ambiguous.Add(id.Trim());
        }

        foreach (var song in songs)
        {
            if (!positions.Remove(song, out int index) || index < 0) continue;
            var item = raw[index];
            var id = item.ItemId;
            if (string.IsNullOrWhiteSpace(id) || id != id.Trim() || ambiguous.Contains(id)) continue;
            string uri = SpotifyProtobuf.NormalizeTrackUri(song.SpotifyUri);
            if (uri.Length == 0 || uri != item.Uri || Format.ParseSpotifyTrackId(uri) != item.Id) continue;
            targets.Add((uri, id));
        }
        return targets;
    }

    // The picker can be opened from Favorites, the player or another playlist.
    // In that case the source row carries no position in the destination.
    private List<(string TrackUri, string? ItemId)> SpotifyPickerRemovalTargets(
        Mix list, Track song, List<SpotifyTrackInfo> raw)
    {
        string uri = SpotifyProtobuf.NormalizeTrackUri(song.SpotifyUri);
        if (uri.Length == 0 && song.Id > 0 && _spotifyMatcher.TryGetCachedSpotifyUri(song.Id, out var cached))
            uri = cached;
        var matches = list.Tracks.Where(row => uri.Length > 0
            ? row.SpotifyUri == uri
            : (song.Id > 0 && song.Id == row.Id) ||
              (song.NormalizedIsrc.Length > 0 && row.NormalizedIsrc == song.NormalizedIsrc)).Take(2).ToList();
        return matches.Count == 1 ? SpotifyRemovalTargets(list, matches, raw) : [];
    }

    private async Task RemoveSpotifySelectionAsync(Mix list, List<Track> songs, bool fromPicker = false)
    {
        if (_shutting || songs.Count == 0) return;
        void Incomplete() => Notify(Loc.F("SelectionRemovalIncomplete", list.Title));
        if (fromPicker && _page == Page.Playlist && _activeList is { } open && SamePlaylist(open, list) &&
            open.Tracks.Any(row => ReferenceEquals(row, songs[0])))
        {
            list = open;
            fromPicker = false;
        }
        if ((fromPicker ? songs.Count != 1 :
                _page != Page.Playlist || !SamePlaylist(_activeList, list) ||
                !ReferenceEquals(_activeList?.Tracks, list.Tracks)) ||
            !IsValidSpotifyBase62Id(list.Id) || !CanEditSpotifyPlaylist(list) ||
            _spotifyClient is not { } client || OwnedPlaylist(list) is not { } current ||
            !CanEditSpotifyPlaylist(current) || current.Revision != list.Revision ||
            !_spotifyPlaylistWrites.Add(list.Id))
        {
            Incomplete();
            return;
        }

        int rev = _spotifyRevision, profile = _profileRevision;
        bool SameSession() => rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient);
        bool Current() => !_shutting && SameSession() && SpotifyLinked && OwnedPlaylist(list) != null;
        bool CanWrite() => Current() && profile == _profileRevision &&
            OwnedPlaylist(list) is { } live && CanEditSpotifyPlaylist(live) && live.Revision == list.Revision;
        void FenceReads() => _spotifyPlaylistMutationVersions[list.Id] =
            _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id) + 1;
        bool syncMirror = false, verified = false, writing = false;
        void Reconcile(SpotifyPlaylistInfo info, List<SpotifyTrackInfo> tracks)
        {
            FenceReads();
            syncMirror = GameIntegrationEnabled && (!AreSpotifyRawTracksEqual(_spotifyPlaylistRawTracks.GetValueOrDefault(list.Id), tracks) || IsSpotifySourceDrifted(list.Id));
            ApplyHydratedSpotifyPlaylist(info, tracks, updateOpenView: true, triggerMirrorSync: false);
        }
        try
        {
            FenceReads();
            _refreshPlaylistRow?.Invoke(list);
            // Metadata resolution can replace display objects during an await.
            var snapshot = list with { Tracks = [.. list.Tracks] };
            var raw = _spotifyPlaylistRawTracks.GetValueOrDefault(list.Id);
            var targets = raw != null && _spotifyHydratedIds.Contains(list.Id) &&
                _spotifyPlaylistRevisions.GetValueOrDefault(list.Id) == list.Revision
                ? (fromPicker ? SpotifyPickerRemovalTargets(snapshot, songs[0], raw)
                              : SpotifyRemovalTargets(snapshot, songs, raw)) : [];
            SpotifyPlaylistInfo? before;
            bool readFullList = raw == null || targets.Count != songs.Count || string.IsNullOrWhiteSpace(list.Revision);
            if (!readFullList)
            {
                before = await client.GetPlaylistSummaryAsync(list.Id, Life);
            }
            else
            {
                // Recently appended items may not yet have a server-issued itemId.
                (before, raw) = await client.GetPlaylistTracksAsync(list.Id, BuildKnownSpotifyMetadataMap(list.Id), Life);
                if (!Current()) return;
                targets = fromPicker
                    ? SpotifyPickerRemovalTargets(BuildSpotifyMix(before, raw), songs[0], raw)
                    : SpotifyRemovalTargets(snapshot, songs, raw);
            }
            if (!CanWrite()) return;
            if (before is not { CanView: true, CanEditItems: true } || before.Id != list.Id ||
                string.IsNullOrWhiteSpace(before.Revision) ||
                (before.Revision != list.Revision && !(fromPicker && string.IsNullOrWhiteSpace(list.Revision))))
            {
                if (readFullList && before is { CanView: true } && before.Id == list.Id && raw != null)
                    Reconcile(before, raw);
                else
                    _pendingSpotifyPlaylistIds.Add(list.Id);
                return;
            }
            if (raw == null || targets.Count == 0) return;

            // Never send a URI-only removal, even on a retry. The user may have
            // selected just one of several identical entries in this playlist.
            int sent = 0;
            try
            {
                foreach (var batch in targets.Chunk(100))
                {
                    if (!CanWrite()) break;
                    writing = true;
                    await client.RemoveTracksFromPlaylistAsync(list.Id, batch, Life);
                    sent += batch.Length;
                }
            }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth) { throw; }
            catch (Exception) when (writing && Current())
            {
                // A failed request may already have committed. Reconcile once
                // against the server instead of retrying a destructive request.
            }
            if (!writing || !Current()) return;
            // This read also covers pushes queued while submitting the batches.
            // Keep pushes that arrive after the read starts for the next refresh.
            _pendingSpotifyPlaylistIds.Remove(list.Id);
            var (after, remaining) = await client.GetPlaylistTracksAsync(list.Id, BuildKnownSpotifyMetadataMap(list.Id), Life);
            if (!Current() || after.Id != list.Id || !after.CanView) return;
            Reconcile(after, remaining);
            writing = false;
            var removedIds = targets.Select(t => t.ItemId).ToHashSet(StringComparer.Ordinal);
            verified = sent == songs.Count && after.Length == before.Length - sent &&
                raw.Where(t => !removedIds.Contains(t.ItemId)).Select(t => (t.Uri, t.ItemId))
                    .SequenceEqual(remaining.Select(t => (t.Uri, t.ItemId)));
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth)
        {
            if (SameSession()) OnSpotifySessionExpired();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA Spotify playlist removal: " + ex.GetType().Name);
        }
        finally
        {
            if (SameSession())
            {
                _spotifyPlaylistWrites.Remove(list.Id);
                if (Current())
                {
                    if (writing)
                    {
                        // Never persist an unverified snapshot as a complete playlist.
                        _spotifyHydratedIds.Remove(list.Id);
                        _spotifyPlaylistRevisions.Remove(list.Id);
                        SaveSpotifyCacheSoon();
                        _pendingSpotifyPlaylistIds.Add(list.Id);
                    }
                    _refreshPlaylistRow?.Invoke(list);
                    if (verified) Notify(songs.Count == 1 ? Loc.F("RemovedFromPlaylist", list.Title)
                        : Loc.F("RemovedSelected", Format.Count(songs.Count), list.Title));
                    else Incomplete();
                }
                DrainPendingSpotifyDealerWork(rev);
                if (GameIntegrationEnabled && syncMirror && Current() && profile == _profileRevision)
                    Run(() => AutoSyncMirroredSpotifyStationAsync(list.Id, sourceChanged: true), true);
            }
        }
    }
}
