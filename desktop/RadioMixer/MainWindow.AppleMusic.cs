using RadioMixer.Services.AppleMusic;
using static RadioMixer.UI.Kit;
using Page = RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private readonly AppleMusicClient _appleMusic = new();
    private readonly Dictionary<string, DateTimeOffset> _appleMusicLinkChecks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _appleMusicSyncInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Mix> _appleMusicPreviewCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _checkingAppleMusicLinks;

    internal static string AppleMusicListId(string storefront, string playlistId) =>
        $"{storefront.ToLowerInvariant()}/{playlistId}";

    internal static bool TrySplitAppleMusicListId(string? raw, out string storefront, out string playlistId)
    {
        storefront = "";
        playlistId = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (Format.TryParseAppleMusicPlaylistUrl(raw, out storefront, out playlistId, out _))
            return true;
        int slash = raw.IndexOf('/');
        if (slash != 2 || slash >= raw.Length - 1) return false;
        string sf = raw[..2].ToLowerInvariant();
        string pid = raw[(slash + 1)..];
        if (!Format.IsAppleMusicStorefront(sf) || !Format.IsAppleMusicPlaylistId(pid)) return false;
        storefront = sf;
        playlistId = pid;
        return true;
    }

    private AppleMusicStationSource? AppleMusicSourceOf(string stationId)
    {
        if (!OwnRadioList(stationId)) return null;
        string apiKey = AccountKey(_api);
        if (apiKey.Length == 0) return null;
        if (Store.Prefs.AppleMusicSources.TryGetValue(stationId, out var src) &&
            src != null && src.Profile == apiKey &&
            Format.IsAppleMusicStorefront(src.Storefront) &&
            Format.IsAppleMusicPlaylistId(src.PlaylistId))
            return src;
        return null;
    }

    private string? FindMirroredAppleMusicMixerId(string storefront, string playlistId)
    {
        string apiKey = AccountKey(_api);
        if (apiKey.Length == 0) return null;
        return Store.Prefs.AppleMusicSources
            .Where(pair => pair.Value != null &&
                pair.Value.Profile == apiKey &&
                string.Equals(pair.Value.PlaylistId, playlistId, StringComparison.OrdinalIgnoreCase) &&
                OwnRadioList(pair.Key))
            .OrderByDescending(pair => OnWheel(pair.Key))
            .ThenByDescending(pair => Store.Stations.Any(s => s.Id == pair.Key))
            .ThenByDescending(pair => string.Equals(pair.Value.Storefront, storefront, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .FirstOrDefault();
    }

    private void BindAppleMusicSource(
        string stationId,
        string storefront,
        string playlistId,
        string canonicalUrl,
        bool? customTitle = null,
        string lastModified = "",
        string lastSourceHash = "")
    {
        if (!OwnRadioList(stationId)) throw new HumanError(Loc.T("UnrecognizedPlaylist"));
        var prefs = Store.Prefs;
        bool keepCustom = customTitle ?? (prefs.AppleMusicSources.TryGetValue(stationId, out var prev) && prev is { CustomTitle: true });
        prefs.AppleMusicSources[stationId] = new AppleMusicStationSource(
            storefront.ToLowerInvariant(),
            playlistId,
            canonicalUrl,
            AccountKey(_api),
            keepCustom,
            lastModified,
            lastSourceHash);
        _stationChecks.Remove(stationId);
        PersistStationBinding();
    }

    private void UnbindAppleMusicSource(string stationId)
    {
        if (Store.Prefs.AppleMusicSources.Remove(stationId))
        {
            _stationChecks.Remove(stationId);
            PersistStationBinding();
            if (_page == Page.Stations) StationsPage();
            else if (_page == Page.Library) LibraryPage();
            else if (_page == Page.Playlist && _activeList?.Id == stationId) DrawList(_activeList);
            Notify(Loc.T("AppleMusicSyncUnlinked"));
        }
    }

    internal static string AppleMusicAccountLinkKey(string targetProvider, string targetPlaylistId) =>
        $"{targetProvider.ToLowerInvariant()}:{targetPlaylistId}";

    private AppleMusicAccountLink? AppleMusicLinkOf(Mix list)
    {
        string apiKey = AccountKey(_api);
        if (apiKey.Length == 0) return null;
        string? provider = list.Kind switch
        {
            ListKind.Personal when TidalLinked => "tidal",
            ListKind.SpotifyPlaylist when SpotifyLinked => "spotify",
            _ => null
        };
        if (provider == null) return null;
        string accountKey = provider == "tidal" ? AccountKey(_tidal) : SpotifyAccountKey();
        if (accountKey.Length == 0) return null;
        string key = AppleMusicAccountLinkKey(provider, list.Id);
        if (Store.Prefs.AppleMusicAccountLinks.TryGetValue(key, out var link) &&
            link != null &&
            link.Profile == apiKey &&
            string.Equals(link.TargetProvider, provider, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(link.TargetPlaylistId, list.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(link.TargetAccountKey, accountKey, StringComparison.Ordinal) &&
            Format.IsAppleMusicStorefront(link.Storefront) &&
            Format.IsAppleMusicPlaylistId(link.PlaylistId))
            return link;
        return null;
    }

    private void BindAppleMusicAccountLink(
        string storefront,
        string playlistId,
        string canonicalUrl,
        string targetProvider,
        string targetPlaylistId,
        string targetAccountKey,
        string lastModified = "",
        string lastSourceHash = "")
    {
        string key = AppleMusicAccountLinkKey(targetProvider, targetPlaylistId);
        Store.Prefs.AppleMusicAccountLinks[key] = new AppleMusicAccountLink(
            storefront.ToLowerInvariant(),
            playlistId,
            canonicalUrl,
            AccountKey(_api),
            targetProvider.ToLowerInvariant(),
            targetPlaylistId,
            targetAccountKey,
            lastModified,
            lastSourceHash);
        _appleMusicLinkChecks[key] = DateTimeOffset.UtcNow;
        PersistStationBinding();
    }

    private void UnbindAppleMusicAccountLink(Mix list)
    {
        string? provider = list.Kind switch
        {
            ListKind.Personal => "tidal",
            ListKind.SpotifyPlaylist => "spotify",
            _ => null
        };
        if (provider == null) return;
        string key = AppleMusicAccountLinkKey(provider, list.Id);
        if (Store.Prefs.AppleMusicAccountLinks.Remove(key))
        {
            _appleMusicLinkChecks.Remove(key);
            PersistStationBinding();
            if (_page == Page.Playlist && SamePlaylist(_activeList, list)) DrawList(_activeList!);
            else if (_page == Page.Library) LibraryPage();
            Notify(Loc.T("AppleMusicSyncUnlinked"));
        }
    }

    private static void OpenValidatedAppleMusicUrl(string url)
    {
        if (Format.AppleMusicWebUrl(url) is not { } uri)
            throw new HumanError(Loc.T("AppleMusicInvalidUrl"));
        BrowserLogin.Open(uri);
    }

    private void ShowAppleMusicPlaylist(Mix list, bool refresh, bool autoPlay, bool forceRefresh)
    {
        if (!TrySplitAppleMusicListId(list.Id, out string storefront, out string playlistId))
        {
            Notify(Loc.T("AppleMusicInvalidUrl"));
            return;
        }
        string key = AppleMusicListId(storefront, playlistId);
        if (!forceRefresh && _appleMusicPreviewCache.TryGetValue(key, out var cached) && cached.Tracks.Count > 0)
            list = cached;
        else if (list.Id != key)
            list = list with { Id = key };

        CheckListOwner();
        int initialRequest = _playRevision;
        if (_page != Page.Playlist) _return = _page;
        _typing?.Cancel();
        NavigateCore(Page.Playlist, list);
        _activeList = list;
        _playlistFilter = null;
        var token = PageToken();
        var request = _viewTask!;
        _appendPage = null;

        bool canLoad = refresh && (forceRefresh || list.Tracks.Count == 0);
        if (canLoad && (!_api.SignedIn || !_api.CanSearchCatalog))
        {
            DrawList(list, false, !_api.SignedIn ? Loc.T("SignInToLoadThisPlaylist") : Loc.T("AppleMusicPlaylistUnavailable"));
            return;
        }
        DrawList(list, canLoad);
        if (!canLoad)
        {
            if (autoPlay && initialRequest == _playRevision)
            {
                if (list.Tracks.Count == 0) Notify(Loc.T("EmptyPlaylistNotice"));
                else PlayEntireList(list);
            }
            return;
        }

        var api = _api;
        int profRev = _profileRevision;
        Run(async () =>
        {
            _readingPlaylist = request;
            try
            {
                var (info, rawTracks) = await _appleMusic.GetPlaylistTracksAsync(storefront, playlistId, token);
                if (token.IsCancellationRequested || _shutting || _viewTask != request || _page != Page.Playlist ||
                    profRev != _profileRevision || !ReferenceEquals(api, _api))
                    return;

                var matcherInputs = AppleMusicClient.ToMatcherTracks(rawTracks);
                var (matched, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(matcherInputs, api, null, token);
                if (token.IsCancellationRequested || _shutting || _viewTask != request || _page != Page.Playlist ||
                    profRev != _profileRevision || !ReferenceEquals(api, _api))
                    return;
                if (transientErrors > 0 && matched.All(t => t == null))
                    throw new HumanError(Loc.T("ServiceNotResponding"));

                var resolvedTracks = matched.OfType<Track>().Where(IsTrackAvailable).ToList();
                foreach (var t in resolvedTracks) Store.Tracks[t.Id] = t;
                string cover = info.CoverUrl.Length > 0 ? info.CoverUrl : (resolvedTracks.FirstOrDefault()?.Cover ?? "");
                var ready = new Mix(key, info.Name, cover, resolvedTracks.Count, resolvedTracks, ListKind.AppleMusicPlaylist, info.Description)
                {
                    Curator = info.CuratorName,
                    Revision = info.LastModified,
                    Owned = false
                };
                _appleMusicPreviewCache[key] = ready;
                _activeList = ready;
                DrawList(ready);
                if (autoPlay && initialRequest == _playRevision)
                {
                    if (ready.Tracks.Count == 0) Notify(Loc.T("EmptyPlaylistNotice"));
                    else PlayEntireList(ready);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && !_shutting && _viewTask == request && _page == Page.Playlist)
                    DrawList(list, false, Friendly.Error(ex));
            }
            finally
            {
                if (_readingPlaylist == request) _readingPlaylist = null;
                if (_viewTask != request) request.Dispose();
            }
        });
    }

    private void StartAppleMusicImport(
        string storefront,
        string playlistId,
        string canonicalUrl,
        Mix? existingMixerList,
        string? customName,
        string? targetProvider = null,
        bool autoAddToRadio = false)
    {
        if (!_api.SignedIn || Store.IsPersonal) { Account(); return; }
        if (targetProvider == "tidal" && (!TidalLinked || !TidalWritable || _tidal is not { SignedIn: true, UsesV2: false }))
        {
            Notify(Loc.T("AppleMusicLinkTidalFirst"));
            return;
        }
        if (targetProvider == "spotify" && (!SpotifyLinked || _spotifyClient == null))
        {
            Notify(Loc.T("LinkSpotifyToImport"));
            return;
        }

        var state = Paragraph(Loc.T("ReadingPlaylist"), 14, "Text", 600);
        var count = Paragraph(Loc.T("AppleMusicReadingPlaylist"), 13, "Muted").Spaced(0, 6);
        var cancel = CollectionAction("CancelImport", EndDialog, "x");
        var api = _api;
        var tidal = _tidal;
        var spClient = _spotifyClient;
        var operation = CancellationTokenSource.CreateLinkedTokenSource(Life);
        _dialogTask = operation;
        var token = operation.Token;
        int profRev = _profileRevision, tRev = _tidalRevision, spRev = _spotifyRevision;
        bool Valid() => !token.IsCancellationRequested && !_shutting &&
            profRev == _profileRevision && ReferenceEquals(api, _api) &&
            (targetProvider != "tidal" || (tRev == _tidalRevision && ReferenceEquals(tidal, _tidal) && TidalLinked)) &&
            (targetProvider != "spotify" || (spRev == _spotifyRevision && ReferenceEquals(spClient, _spotifyClient) && SpotifyLinked));

        Modal(Loc.T("ImportTitle"), V(state, count, cancel.Spaced(0, 18)), 460, dismissOnBackdrop: false);
        Run(async () =>
        {
            try
            {
                var (info, rawTracks) = await _appleMusic.GetPlaylistTracksAsync(storefront, playlistId, token, (n, tot) =>
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (Valid()) count.Text = tot > n ? Loc.F("SpotifyReadingProgress", n, tot) : Loc.F("SpotifyReadingCount", n);
                    }));
                if (!Valid()) return;
                if (rawTracks.Count == 0)
                {
                    EndDialog();
                    Notify(Loc.T("AppleMusicEmptyPlaylist"));
                    return;
                }

                string title = existingMixerList?.Title ?? (!string.IsNullOrWhiteSpace(customName) ? Format.SafeTitle(customName, 120) : info.Name);
                string sourceHash = AppleMusicClient.ComputeSourceHash(info, rawTracks);

                if (targetProvider == "spotify")
                {
                    await CreateAndLinkSpotifyFromAppleMusicAsync(info, rawTracks, title, sourceHash, spClient!, state, count, Valid, token, autoAddToRadio);
                    return;
                }

                state.Text = Loc.T("FindingTracksInTheCatalog");
                var matcherInputs = AppleMusicClient.ToMatcherTracks(rawTracks);
                int matchedCount = 0;
                long lastTick = 0;
                var (resolved, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(matcherInputs, api, (done, total, hit) =>
                {
                    if (hit is { Id: > 0, Unavailable: false, SpatialOnly: false }) Interlocked.Increment(ref matchedCount);
                    long now = Environment.TickCount64;
                    if (done == total || now - lastTick >= 100)
                    {
                        lastTick = now;
                        int mNow = Volatile.Read(ref matchedCount);
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (Valid()) count.Text = Loc.F("ImportSummary", done, total, mNow, done - mNow);
                        });
                    }
                }, token);
                if (!Valid()) return;
                if (transientErrors > 0)
                    throw new HumanError(Loc.T("SpotifyCatalogTransientError"));

                if (targetProvider == "tidal")
                {
                    var tidalReport = StationImport.FromSpotify(matcherInputs, resolved);
                    if (tidalReport.Songs.Count == 0)
                    {
                        ShowImportResult(title, tidalReport, "");
                        return;
                    }
                    state.Text = Loc.T("Saving");
                    var created = await tidal!.CreateTidalPlaylist(title, null, token);
                    if (!Valid()) return;
                    if (!Guid.TryParseExact(created.Id, "D", out var guid) || guid == Guid.Empty)
                        throw new HumanError(Loc.T("UnrecognizedTidalPlaylist"));
                    created = created with { Owned = true };
                    _tidalLibrary.Insert(0, created);
                    _playlistWrites.Add((tidal, created.Id));
                    try
                    {
                        int sent = 0;
                        foreach (var batch in tidalReport.Songs.Chunk(100))
                        {
                            if (!Valid()) return;
                            await tidal.AppendTidalTracks(created.Id, batch, token);
                            sent += batch.Length;
                            created.Tracks.AddRange(batch);
                            if (Valid()) state.Text = Loc.F("SyncedOfTracks", sent, tidalReport.Songs.Count);
                        }
                        var verified = await ReadSourceAsync(created, token);
                        if (!Valid()) return;
                        var covers = ExtractCovers(verified.Tracks, info.CoverUrl);
                        var ready = verified with { Owned = true, Covers = covers, Cover = covers.FirstOrDefault() ?? verified.Cover };
                        RememberPlaylist(ready);
                        BindAppleMusicAccountLink(info.Storefront, info.Id, info.Url, "tidal", ready.Id, AccountKey(tidal), info.LastModified, sourceHash);
                        if (!tidalReport.HasSkipped) EndDialog();
                        RefreshSidebar();
                        OpenList(ready, false);
                        if (autoAddToRadio && GameIntegrationEnabled)
                            MirrorTidalListToRadio(ready);
                        else
                            ShowImportResult(ready.Title, tidalReport, Loc.F("AppleMusicSyncedToAccount", ready.Title, "TIDAL", Format.Count(tidalReport.Songs.Count)));
                    }
                    finally
                    {
                        _playlistWrites.Remove((tidal, created.Id));
                    }
                    return;
                }

                Mix? destination = null;
                if (existingMixerList != null)
                {
                    destination = await api.MixerList(existingMixerList.Id, token);
                    if (!Valid()) return;
                    if (destination.Total != destination.Tracks.Count)
                        throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                }

                var report = StationImport.FromSpotify(matcherInputs, resolved, destination?.Tracks.Select(t => t.Id));
                var songs = report.Songs;
                if (songs.Count == 0)
                {
                    ShowImportResult(title, report, "");
                    return;
                }

                state.Text = Loc.T("Saving");
                Mix saved;
                if (destination != null)
                {
                    int sent = 0;
                    saved = destination;
                    foreach (var chunk in songs.Chunk(MixerApi.MaxPlaylistWriteBatch))
                    {
                        if (!Valid()) return;
                        saved = await api.AddTracksBatch(destination.Id, chunk, token);
                        sent += chunk.Length;
                        if (songs.Count > MixerApi.MaxPlaylistWriteBatch && Valid())
                            state.Text = Loc.F("SyncedOfTracks", sent, songs.Count);
                    }
                }
                else
                {
                    saved = await api.SaveStationCopy(null, title, songs, token, (sent, total) =>
                    {
                        if (total > MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(() => { if (Valid()) state.Text = Loc.F("SyncedOfTracks", sent, total); });
                    });
                    if (!Valid()) return;
                    if (_library.All(m => m.Kind != ListKind.Mixer || m.Id != saved.Id)) _library.Insert(0, saved);
                    BindAppleMusicSource(saved.Id, info.Storefront, info.Id, info.Url,
                        customTitle: !string.IsNullOrWhiteSpace(customName) ? true : false,
                        lastModified: info.LastModified,
                        lastSourceHash: sourceHash);
                }

                if (!Valid()) return;
                if (!report.HasSkipped) EndDialog();
                if (autoAddToRadio && GameIntegrationEnabled && !OnWheel(saved.Id))
                    AddStation(saved);
                RefreshSidebar();
                OpenList(saved, false);
                ShowImportResult(title, report, Loc.F(autoAddToRadio && OnWheel(saved.Id) ? "AppleMusicStationAdded" : "AppleMusicImportedAndSynced", title, Format.Count(songs.Count)));
                await RefreshLibrary(_profileRevision);
            }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth) { EndDialog(); OnSpotifySessionExpired(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { if (!token.IsCancellationRequested) { EndDialog(); throw; } }
            finally
            {
                if (ReferenceEquals(_dialogTask, operation)) EndDialog();
            }
        });
    }

    private async Task CreateAndLinkSpotifyFromAppleMusicAsync(
        AppleMusicPlaylistInfo info,
        List<AppleMusicTrackInfo> rawTracks,
        string title,
        string sourceHash,
        Services.Spotify.SpotifyClient spClient,
        TextBlock state,
        TextBlock count,
        Func<bool> valid,
        CancellationToken token,
        bool autoAddToRadio = false)
    {
        state.Text = Loc.T("FindingTracksInTheCatalog");
        var probeTracks = rawTracks.Select(t => new Track(0, t.Title, t.Artist, t.Album, "", t.Seconds, "") { Isrc = t.Isrc }).ToList();
        long lastTick = 0;
        var (resolvedSp, transientErrors) = await _spotifyMatcher.ResolveBatchToSpotifyDetailedAsync(probeTracks, spClient, (done, total, _) =>
        {
            long now = Environment.TickCount64;
            if (done == total || now - lastTick >= 120)
            {
                lastTick = now;
                Dispatcher.InvokeAsync(() => { if (valid()) count.Text = Loc.F("SpotifyFindingTracks", done, total); });
            }
        }, token);
        if (!valid()) return;
        SaveSpotifyCacheSoon();
        if (transientErrors > 0)
            throw new HumanError(Loc.T("SpotifyCatalogTransientError"));

        var targetUris = new List<string>(rawTracks.Count);
        var seenUris = new HashSet<string>(StringComparer.Ordinal);
        int skipped = 0;
        for (int i = 0; i < rawTracks.Count && i < resolvedSp.Count; i++)
        {
            if (resolvedSp[i] is { Uri.Length: > 0 } hit)
            {
                if (seenUris.Add(hit.Uri)) targetUris.Add(hit.Uri);
            }
            else skipped++;
        }
        if (targetUris.Count == 0)
            throw new HumanError(Loc.T("SpotifyCloneNoMatchedTracks"));

        state.Text = Loc.T("Saving");
        var created = await spClient.CreatePlaylistAsync(title, "", null, token);
        if (!valid()) return;
        if (!IsValidSpotifyBase62Id(created.Id) || !created.CanEditItems)
            throw new HumanError(Loc.T("UnrecognizedSpotifyPlaylist"));

        _spotifyPlaylistWrites.Add(created.Id);
        try
        {
            int appended = 0;
            foreach (var batch in targetUris.Chunk(100))
            {
                if (!valid()) return;
                await spClient.AddTracksToPlaylistAsync(created.Id, batch, token);
                appended += batch.Length;
                if (valid()) state.Text = Loc.F("SyncedOfTracks", appended, targetUris.Count);
            }
            var (verifiedInfo, verifiedRaw) = await spClient.GetPlaylistTracksAsync(created.Id, token);
            if (!valid()) return;
            verifiedInfo = verifiedInfo with { CanEditItems = true };
            ApplyHydratedSpotifyPlaylist(verifiedInfo, verifiedRaw, updateOpenView: false);
            BindAppleMusicAccountLink(info.Storefront, info.Id, info.Url, "spotify", verifiedInfo.Id, SpotifyAccountKey(), info.LastModified, sourceHash);
            EndDialog();
            RefreshSidebar();
            if (_spotifyLibrary.FirstOrDefault(m => m.Id == verifiedInfo.Id) is { } createdSpMix)
            {
                OpenList(createdSpMix, false);
                if (autoAddToRadio && GameIntegrationEnabled)
                {
                    MirrorSpotifyListToRadio(createdSpMix);
                    return;
                }
            }
            else if (_page == Page.Library) LibraryPage();
            string msg = Loc.F("AppleMusicSyncedToAccount", verifiedInfo.Name, "Spotify", Format.Count(targetUris.Count));
            if (skipped > 0) msg += Loc.F("SpotifyCloneSkippedNote", skipped);
            Notify(msg);
        }
        finally
        {
            _spotifyPlaylistWrites.Remove(created.Id);
        }
    }

    private void MirrorAppleMusicToRadio(
        string storefront,
        string playlistId,
        string canonicalUrl,
        bool forceResync = false,
        string? customTitle = null)
    {
        if (!GameIntegrationEnabled) return;
        if (!_api.SignedIn || Store.IsPersonal) { Account(); return; }
        var existing = FindMirroredAppleMusicMixerId(storefront, playlistId);
        if (!forceResync && existing != null && OnWheel(existing))
        {
            Confirm(Loc.T("SyncFromAppleMusic"), Loc.F("ConfirmResyncAppleMusicStation", StationTitle(existing)),
                Loc.T("Sync"), () => MirrorAppleMusicToRadio(storefront, playlistId, canonicalUrl, forceResync: true));
            return;
        }
        if ((existing == null || !OnWheel(existing)) && Store.Stations.Count >= 16)
        {
            Notify(Loc.T("WheelFull"));
            return;
        }

        string? explicitTitle = string.IsNullOrWhiteSpace(customTitle) ? null : Format.SafeTitle(customTitle, 120);
        var progress = Paragraph(Loc.T("AppleMusicReadingPlaylist"), 14, "Muted");
        StationOperation(Loc.T("AddToRadio"), explicitTitle ?? Loc.T("AppleMusicPlaylist"), progress, async (ct, valid) =>
        {
            var (info, rawTracks) = await _appleMusic.GetPlaylistTracksAsync(storefront, playlistId, ct, (n, tot) =>
                Dispatcher.InvokeAsync(() =>
                {
                    if (valid()) progress.Text = tot > n ? Loc.F("SpotifyReadingProgress", n, tot) : Loc.F("SpotifyReadingCount", n);
                }));
            if (!valid()) return;
            if (rawTracks.Count == 0 && existing == null)
                throw new HumanError(Loc.T("AppleMusicEmptyPlaylist"));

            var matcherInputs = AppleMusicClient.ToMatcherTracks(rawTracks);
            long lastTick = 0;
            var (matched, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(matcherInputs, _api, (done, total, _) =>
            {
                long now = Environment.TickCount64;
                if (done == total || now - lastTick >= 120)
                {
                    lastTick = now;
                    Dispatcher.InvokeAsync(() => { if (valid()) progress.Text = Loc.F("SpotifyResolvingTracks", done, total); });
                }
            }, ct);
            if (!valid()) return;
            if (transientErrors > 0)
                throw new HumanError(Loc.T("SpotifyCatalogTransientError"));

            var report = StationImport.FromSpotify(matcherInputs, matched);
            var songs = report.Songs;
            string title = explicitTitle ?? info.Name;
            if (songs.Count == 0)
            {
                ShowImportResult(title, report, "");
                return;
            }
            if (songs.Count > 10000) throw new HumanError(Loc.T("StationTooLarge"));

            string sourceHash = AppleMusicClient.ComputeSourceHash(info, rawTracks);
            progress.Text = Loc.F("SyncingItem", Format.Count(songs.Count));
            await _mirrorWriter.WaitAsync(ct);
            try
            {
                if (!valid()) return;
                Mix saved = await StationSnapshotAsync(_api, existing, title, songs, ct, (sent, total) =>
                {
                    if (total > MixerApi.MaxPlaylistWriteBatch)
                        Dispatcher.InvokeAsync(() => { if (valid()) progress.Text = Loc.F("SyncedOfTracks", sent, total); });
                });
                if (!valid()) return;
                if (_library.All(m => m.Kind != ListKind.Mixer || m.Id != saved.Id)) _library.Insert(0, saved);
                BindAppleMusicSource(saved.Id, info.Storefront, info.Id, info.Url,
                    customTitle: explicitTitle != null ? true : null,
                    lastModified: info.LastModified,
                    lastSourceHash: sourceHash);
                _stationChecks[saved.Id] = DateTimeOffset.UtcNow;
                if (!OnWheel(saved.Id) && !AddStation(saved)) return;
                PresentStation(saved);
                RefreshSidebar();
                if (_page == Page.Library) LibraryPage();
                if (_page == Page.Playlist && _activeList is { Kind: ListKind.AppleMusicPlaylist } openAm &&
                    openAm.Id == AppleMusicListId(info.Storefront, info.Id))
                    DrawList(openAm);

                ShowImportResult(PlaylistLabel(saved), report,
                    Loc.F("AppleMusicStationAdded", PlaylistLabel(saved), Format.Count(songs.Count)));
            }
            finally { _mirrorWriter.Release(); }
        });
    }

    private async Task PollLinkedAppleMusicStationAsync(string stationId, AppleMusicStationSource link, CancellationToken ct, bool force = false)
    {
        if (_shutting || !_api.SignedIn || _api.Personal || !_api.CanSearchCatalog) return;
        string syncKey = "station:" + stationId;
        if (!_appleMusicSyncInFlight.Add(syncKey)) return;
        var api = _api;
        int profRev = _profileRevision;
        bool Valid() => !ct.IsCancellationRequested && !_shutting && ReferenceEquals(api, _api) &&
            profRev == _profileRevision && OwnRadioList(stationId) && AppleMusicSourceOf(stationId) == link;
        try
        {
            if (!force && !string.IsNullOrEmpty(link.LastModified))
            {
                var summary = await _appleMusic.GetPlaylistSummaryAsync(link.Storefront, link.PlaylistId, ct);
                if (!Valid() || summary == null) return;
                if (!string.IsNullOrEmpty(summary.LastModified) &&
                    string.Equals(summary.LastModified, link.LastModified, StringComparison.Ordinal))
                    return;
            }

            var (info, rawTracks) = await _appleMusic.GetPlaylistTracksAsync(link.Storefront, link.PlaylistId, ct);
            if (!Valid() || rawTracks.Count == 0) return;

            string sourceHash = AppleMusicClient.ComputeSourceHash(info, rawTracks);
            if (!force && !string.IsNullOrEmpty(link.LastSourceHash) &&
                string.Equals(sourceHash, link.LastSourceHash, StringComparison.Ordinal))
            {
                if (!string.Equals(info.LastModified, link.LastModified, StringComparison.Ordinal))
                {
                    Store.Prefs.AppleMusicSources[stationId] = link with { LastModified = info.LastModified };
                    PersistStationBinding();
                }
                return;
            }

            var matcherInputs = AppleMusicClient.ToMatcherTracks(rawTracks);
            var (matched, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(matcherInputs, api, null, ct);
            if (!Valid() || transientErrors > 0) return;

            var songs = StationImport.FromSpotify(matcherInputs, matched).Songs;
            if (songs.Count == 0 || songs.Count > 10000) return;

            await _mirrorWriter.WaitAsync(ct);
            try
            {
                if (!Valid()) return;
                var saved = await StationSnapshotAsync(api, stationId, info.Name, songs, ct);
                if (!Valid()) return;
                Store.Prefs.AppleMusicSources[stationId] = link with
                {
                    Storefront = info.Storefront,
                    LastModified = info.LastModified,
                    LastSourceHash = sourceHash
                };
                PersistStationBinding();
                _stationChecks[stationId] = DateTimeOffset.UtcNow;
                if (GameIntegrationEnabled && OnWheel(saved.Id)) PresentStation(saved);
                else CacheMix(saved);
                if (force) Notify(Loc.F("AppleMusicStationSynced", PlaylistLabel(saved), Format.Count(saved.Total)));
            }
            finally { _mirrorWriter.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (force)
        {
            if (!_shutting) Notify(Friendly.Error(ex));
        }
        catch (Exception) { }
        finally
        {
            _appleMusicSyncInFlight.Remove(syncKey);
        }
    }

    private async Task PollAppleMusicAccountLinksAsync(bool activated)
    {
        if (_checkingAppleMusicLinks || _shutting || _isolated || _restoringProfile || _dialogTask != null ||
            !_api.SignedIn || _api.Personal || !_api.CanSearchCatalog)
            return;
        string apiKey = AccountKey(_api);
        if (apiKey.Length == 0) return;
        var now = DateTimeOffset.UtcNow;
        int interval = activated ? 120 : 300;

        KeyValuePair<string, AppleMusicAccountLink>? due = null;
        foreach (var kv in Store.Prefs.AppleMusicAccountLinks.ToList())
        {
            var link = kv.Value;
            if (link == null || link.Profile != apiKey) continue;
            if (_appleMusicSyncInFlight.Contains("link:" + kv.Key)) continue;
            if (link.TargetProvider == "tidal")
            {
                if (!TidalLinked || !TidalWritable || _tidal is not { SignedIn: true, UsesV2: false } tidal ||
                    !string.Equals(link.TargetAccountKey, AccountKey(tidal), StringComparison.Ordinal) ||
                    _playlistWrites.Contains((tidal, link.TargetPlaylistId)) ||
                    !_tidalLibrary.Any(m => string.Equals(m.Id, link.TargetPlaylistId, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }
            else if (link.TargetProvider == "spotify")
            {
                if (!SpotifyLinked || _spotifyClient == null ||
                    !string.Equals(link.TargetAccountKey, SpotifyAccountKey(), StringComparison.Ordinal) ||
                    _spotifyPlaylistWrites.Contains(link.TargetPlaylistId) ||
                    _spotifyPlaylistRefreshInFlight.Contains(link.TargetPlaylistId) ||
                    !_spotifyPlaylists.Any(p => p.Id == link.TargetPlaylistId))
                    continue;
            }
            else continue;

            if ((now - _appleMusicLinkChecks.GetValueOrDefault(kv.Key)).TotalSeconds >= interval)
            {
                due = kv;
                break;
            }
        }

        if (due == null) return;
        _checkingAppleMusicLinks = true;
        _appleMusicLinkChecks[due.Value.Key] = now;
        try
        {
            await SyncAppleMusicAccountLinkAsync(due.Value.Key, due.Value.Value, Life, userTriggered: false);
        }
        finally
        {
            _checkingAppleMusicLinks = false;
        }
    }

    private void SyncAppleMusicAccountLinkNow(Mix list)
    {
        if (AppleMusicLinkOf(list) is not { } link) return;
        string key = AppleMusicAccountLinkKey(link.TargetProvider, link.TargetPlaylistId);
        Notify(Loc.T("Syncing"));
        Run(() => SyncAppleMusicAccountLinkAsync(key, link, Life, userTriggered: true));
    }

    private async Task SyncAppleMusicAccountLinkAsync(string linkKey, AppleMusicAccountLink link, CancellationToken ct, bool userTriggered)
    {
        if (_shutting || !_api.SignedIn || _api.Personal || !_api.CanSearchCatalog) return;
        string inflightKey = "link:" + linkKey;
        if (!_appleMusicSyncInFlight.Add(inflightKey)) return;
        var api = _api;
        var tidal = _tidal;
        var spClient = _spotifyClient;
        int profRev = _profileRevision, tRev = _tidalRevision, spRev = _spotifyRevision;

        bool Valid() => !ct.IsCancellationRequested && !_shutting &&
            ReferenceEquals(api, _api) && profRev == _profileRevision &&
            Store.Prefs.AppleMusicAccountLinks.TryGetValue(linkKey, out var cur) && cur == link &&
            (link.TargetProvider != "tidal" || (tRev == _tidalRevision && ReferenceEquals(tidal, _tidal) && TidalLinked && TidalWritable)) &&
            (link.TargetProvider != "spotify" || (spRev == _spotifyRevision && ReferenceEquals(spClient, _spotifyClient) && SpotifyLinked));

        try
        {
            if (!userTriggered && !string.IsNullOrEmpty(link.LastModified))
            {
                var summary = await _appleMusic.GetPlaylistSummaryAsync(link.Storefront, link.PlaylistId, ct);
                if (!Valid() || summary == null) return;
                if (!string.IsNullOrEmpty(summary.LastModified) &&
                    string.Equals(summary.LastModified, link.LastModified, StringComparison.Ordinal))
                    return;
            }

            var (info, rawTracks) = await _appleMusic.GetPlaylistTracksAsync(link.Storefront, link.PlaylistId, ct);
            if (!Valid() || rawTracks.Count == 0) return;

            string sourceHash = AppleMusicClient.ComputeSourceHash(info, rawTracks);
            if (!userTriggered && !string.IsNullOrEmpty(link.LastSourceHash) &&
                string.Equals(sourceHash, link.LastSourceHash, StringComparison.Ordinal))
            {
                if (!string.Equals(info.LastModified, link.LastModified, StringComparison.Ordinal))
                {
                    Store.Prefs.AppleMusicAccountLinks[linkKey] = link with { LastModified = info.LastModified };
                    PersistStationBinding();
                }
                return;
            }

            if (link.TargetProvider == "tidal" && tidal != null)
            {
                var matcherInputs = AppleMusicClient.ToMatcherTracks(rawTracks);
                var (matched, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(matcherInputs, api, null, ct);
                if (!Valid() || transientErrors > 0) return;
                var desiredSongs = StationImport.FromSpotify(matcherInputs, matched).Songs;
                if (desiredSongs.Count == 0) return;

                var targetMix = _tidalLibrary.FirstOrDefault(m => string.Equals(m.Id, link.TargetPlaylistId, StringComparison.OrdinalIgnoreCase));
                if (targetMix == null || !_playlistWrites.Add((tidal, targetMix.Id))) return;
                try
                {
                    var currentFull = await ReadSourceAsync(targetMix, ct);
                    if (!Valid()) return;
                    var existingIds = currentFull.Tracks.Select(t => t.Id).ToHashSet();
                    var desiredIds = desiredSongs.Select(t => t.Id).ToHashSet();
                    var toAdd = desiredSongs.Where(t => !existingIds.Contains(t.Id)).ToList();
                    var toRemove = currentFull.Tracks.Where(t => !desiredIds.Contains(t.Id)).DistinctBy(t => t.Id).ToList();

                    foreach (var batch in toAdd.Chunk(100))
                    {
                        if (!Valid()) return;
                        await tidal.AppendTidalTracks(targetMix.Id, batch, ct);
                    }
                    foreach (var rem in toRemove)
                    {
                        if (!Valid()) return;
                        await tidal.RemoveTidalPlaylistTrack(targetMix.Id, rem.Id, ct);
                    }

                    if (toAdd.Count > 0 || toRemove.Count > 0)
                    {
                        var refreshed = await ReadSourceAsync(targetMix, ct);
                        if (!Valid()) return;
                        ApplyHydratedTidalPlaylist(refreshed, true);
                    }

                    Store.Prefs.AppleMusicAccountLinks[linkKey] = link with
                    {
                        Storefront = info.Storefront,
                        LastModified = info.LastModified,
                        LastSourceHash = sourceHash
                    };
                    PersistStationBinding();
                    if (userTriggered)
                        Notify(Loc.F("AppleMusicAccountSyncedDelta", targetMix.Title, toAdd.Count, toRemove.Count));
                }
                finally
                {
                    _playlistWrites.Remove((tidal, targetMix.Id));
                }
            }
            else if (link.TargetProvider == "spotify" && spClient != null)
            {
                var probeTracks = rawTracks.Select(t => new Track(0, t.Title, t.Artist, t.Album, "", t.Seconds, "") { Isrc = t.Isrc }).ToList();
                var (resolvedSp, transientErrors) = await _spotifyMatcher.ResolveBatchToSpotifyDetailedAsync(probeTracks, spClient, null, ct);
                if (!Valid() || transientErrors > 0) return;
                SaveSpotifyCacheSoon();

                var desiredUris = resolvedSp.Where(x => x is { Uri.Length: > 0 }).Select(x => x!.Uri).Distinct(StringComparer.Ordinal).ToList();
                if (desiredUris.Count == 0) return;

                if (!_spotifyPlaylistWrites.Add(link.TargetPlaylistId)) return;
                try
                {
                    var (currentInfo, currentRaw) = await spClient.GetPlaylistTracksAsync(link.TargetPlaylistId, ct);
                    if (!Valid()) return;
                    var existingUris = currentRaw.Select(t => t.Uri).ToHashSet(StringComparer.Ordinal);
                    var desiredSet = desiredUris.ToHashSet(StringComparer.Ordinal);
                    var toAdd = desiredUris.Where(u => !existingUris.Contains(u)).ToList();
                    var toRemove = currentRaw
                        .Where(t => !string.IsNullOrEmpty(t.Uri) && !desiredSet.Contains(t.Uri))
                        .Select(t => (t.Uri, t.ItemId))
                        .ToList();

                    foreach (var batch in toAdd.Chunk(100))
                    {
                        if (!Valid()) return;
                        await spClient.AddTracksToPlaylistAsync(link.TargetPlaylistId, batch, ct);
                    }
                    foreach (var batch in toRemove.Chunk(100))
                    {
                        if (!Valid()) return;
                        await spClient.RemoveTracksFromPlaylistAsync(link.TargetPlaylistId, batch, ct);
                    }

                    if (toAdd.Count > 0 || toRemove.Count > 0)
                    {
                        var (verifiedInfo, verifiedRaw) = await spClient.GetPlaylistTracksAsync(link.TargetPlaylistId, ct);
                        if (!Valid()) return;
                        ApplyHydratedSpotifyPlaylist(verifiedInfo, verifiedRaw, updateOpenView: true, triggerMirrorSync: true);
                    }

                    Store.Prefs.AppleMusicAccountLinks[linkKey] = link with
                    {
                        Storefront = info.Storefront,
                        LastModified = info.LastModified,
                        LastSourceHash = sourceHash
                    };
                    PersistStationBinding();
                    if (userTriggered)
                        Notify(Loc.F("AppleMusicAccountSyncedDelta", currentInfo.Name, toAdd.Count, toRemove.Count));
                }
                finally
                {
                    _spotifyPlaylistWrites.Remove(link.TargetPlaylistId);
                }
            }
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (userTriggered)
        {
            if (!_shutting) Notify(Friendly.Error(ex));
        }
        catch (Exception) { }
        finally
        {
            _appleMusicSyncInFlight.Remove(inflightKey);
        }
    }

    private void SyncAppleMusicPlaylistToAccount(string storefront, string playlistId, string canonicalUrl, string defaultTitle, bool toTidal)
    {
        string providerName = toTidal ? "TIDAL" : "Spotify";
        Prompt(Loc.F("AppleMusicSyncToProvider", providerName), Loc.T("PlaylistName"),
            Format.SafeTitle(defaultTitle, 120), Loc.T("Import"),
            name => StartAppleMusicImport(storefront, playlistId, canonicalUrl, null, name, toTidal ? "tidal" : "spotify"));
    }
}
