using System.Globalization;
using System.Windows.Automation;
using System.Windows.Threading;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    // A folder is a view over the library, never a playable Mix. Only the
    // sidebar uses these rows, including when a folder hides its children.
    private readonly record struct SidebarRow(Mix? Playlist,PlaylistFolder? Folder=null,int MemberCount=0)
    {
        public (ListKind? Kind,string Id) Key=>(Playlist?.Kind,Playlist?.Id??Folder!.Id);
    }

    private string? PlaylistFolderOwner()
    {
        if(_shutting || _restoringProfile)return null;
        var profile=AccountKey(_api);
        if(_api.SignedIn && profile.Length==0)return null;
        if(TidalLinked || SpotifyLinked)
        {
            string tidal=TidalLinked?AccountKey(_tidal):"";
            string spotify=SpotifyLinked?SpotifyAccountKey():"";
            if(TidalLinked && tidal.Length==0 || SpotifyLinked && spotify.Length==0)return null;
            return $"library:{profile}:{tidal}:{spotify}";
        }
        return profile.Length==0?null:(_api.Personal?"personal:":"onda:")+profile;
    }

    private PlaylistFolder? CurrentPlaylistFolder(string id)
    {
        var owner=PlaylistFolderOwner();
        return Store.Prefs.PlaylistFolders.FirstOrDefault(f=>f.Owner==owner && f.Id==id);
    }

    private List<SidebarRow> BuildSidebarRows(List<Mix> items,bool filtering)
    {
        var prefs=Store.Prefs;
        var rows=new List<SidebarRow>(items.Count);
        var owner=prefs.PlaylistFolders.Count==0?null:PlaylistFolderOwner();
        var folders=prefs.PlaylistFolders.Where(f=>f.Owner==owner).ToList();
        if(folders.Count==0)
        {
            foreach(var mix in items)rows.Add(new(mix));
            return rows;
        }

        var membership=new Dictionary<string,PlaylistFolder>(StringComparer.Ordinal);
        foreach(var folder in folders)
            foreach(var key in folder.Keys)membership.TryAdd(key,folder);
        var groups=folders.ToDictionary(f=>f.Id,_=>new List<Mix>());
        var loose=new List<Mix>();
        foreach(var mix in items)
        {
            var key=PlaylistPinKey(mix);
            // Pinning lifts a member above the folders without duplicating
            // it. Removing the pin restores its place inside the folder.
            if(mix.Kind is ListKind.Favorites or ListKind.SpotifyFavorites ||
               key!=null && prefs.PlaylistPins.ContainsKey(key))
            {
                rows.Add(new(mix));
                continue;
            }
            var parent=key==null?null:membership.GetValueOrDefault(key);
            if(filtering)rows.Add(new(mix,parent)); // search through closed folders
            else if(parent!=null)groups[parent.Id].Add(mix);
            else loose.Add(mix);
        }
        if(filtering)return rows;
        foreach(var folder in folders)
        {
            var members=groups[folder.Id];
            rows.Add(new(null,folder,members.Count));
            if(!folder.Collapsed)
                foreach(var mix in members)rows.Add(new(mix,folder));
        }
        foreach(var mix in loose)rows.Add(new(mix));
        return rows;
    }

    // Saving a move between two groups must commit both order and membership
    // in the same snapshot, including when a deferred save is already queued.
    private bool SaveSidebarPreferences(List<PlaylistFolder>? folders,
        Dictionary<string,int>? pins=null,Dictionary<string,int>? order=null,string? markPinMigratedKey=null)
    {
        if(folders!=null && (folders.Count>PlaylistFolder.MaxFolders ||
           folders.Sum(f=>f.Keys.Length)>Workspace.MaxPlaylistOrderEntries))
        {
            Notify(Loc.T("PlaylistFolderLimit"));
            return false;
        }
        var prefs=Store.Prefs;
        var previous=(prefs.PlaylistFolders,prefs.PlaylistPins,prefs.SidebarPlaylistOrder);
        bool addedMigration=false;
        try
        {
            lock(_prefsPersistGate)
            {
                if(folders!=null)prefs.PlaylistFolders=folders;
                if(pins!=null)prefs.PlaylistPins=pins;
                if(order!=null)prefs.SidebarPlaylistOrder=order;
                if(!string.IsNullOrEmpty(markPinMigratedKey))
                {
                    prefs.RemoteFolderPinMigratedOwners??=[];
                    addedMigration=prefs.RemoteFolderPinMigratedOwners.Add(markPinMigratedKey);
                }
                Store.SavePreferences();
                _prefsSaveGen++;
            }
        }
        catch(Exception ex)
        {
            (prefs.PlaylistFolders,prefs.PlaylistPins,prefs.SidebarPlaylistOrder)=previous;
            if(addedMigration && !string.IsNullOrEmpty(markPinMigratedKey))
                prefs.RemoteFolderPinMigratedOwners?.Remove(markPinMigratedKey);
            Notify(Friendly.Error(ex));
            return false;
        }
        RefreshSidebar();
        return true;
    }

    private bool SavePlaylistFolders(List<PlaylistFolder> folders,string? reveal=null)
    {
        if(!SaveSidebarPreferences(folders))return false;
        if(reveal!=null && _railFiltering && !_railCollapsed)ToggleSidebarFilter();
        if(reveal!=null)Dispatcher.InvokeAsync(()=>
        {
            int index=_railRows.FindIndex(r=>r.Playlist==null && r.Folder?.Id==reveal);
            if(!_shutting && index>=0)RevealSidebarRow(index);
        },DispatcherPriority.Loaded);
        return true;
    }

    private void TogglePlaylistFolder(string id)
    {
        if(CurrentPlaylistFolder(id) is not {} folder)return;
        var folders=Store.Prefs.PlaylistFolders;
        folders[folders.IndexOf(folder)]=folder with {Collapsed=!folder.Collapsed};
        // Opening and closing rows should not block the UI on a disk write.
        SaveSoon();
        RefreshSidebar();
    }

    private void ReorderPlaylistFolders(string source,string destination)
    {
        if(source==destination || PlaylistFolderOwner() is not {} owner)return;
        var folders=Store.Prefs.PlaylistFolders.ToList();
        var slots=Enumerable.Range(0,folders.Count).Where(i=>folders[i].Owner==owner).ToList();
        int first=slots.FindIndex(i=>folders[i].Id==source);
        int last=slots.FindIndex(i=>folders[i].Id==destination);
        if(first<0 || last<0)return;
        var moving=folders[slots[first]];
        int step=first<last?1:-1;
        for(int i=first;i!=last;i+=step)folders[slots[i]]=folders[slots[i+step]];
        folders[slots[last]]=moving;
        SavePlaylistFolders(folders,source);
    }

    private bool ValidPlaylistFolderName(string owner,string name,string? except=null)
    {
        if(string.IsNullOrWhiteSpace(name) || name.Length>PlaylistFolder.MaxNameLength || name.Any(char.IsControl))
        {
            Notify(Loc.T("EnterAValueToContinue"));
            return false;
        }
        if(!Store.Prefs.PlaylistFolders.Any(f=>f.Owner==owner && f.Id!=except &&
            string.Equals(f.Name,name,StringComparison.OrdinalIgnoreCase)))return true;
        Notify(Loc.T("PlaylistFolderNameInUse"));
        return false;
    }

    private int _tidalFolderWritesInFlight;
    private long _tidalFolderMutationVersion;
    private DateTimeOffset _tidalFolderGuardUntil = DateTimeOffset.MinValue;
    private Task _tidalFolderWriteQueue = Task.CompletedTask;
    private CancellationTokenSource? _tidalFolderWriteCts;
    private bool _tidalFolderDeferredResyncScheduled;
    private int _spotifyFolderWritesInFlight;
    private long _spotifyFolderMutationVersion;
    private DateTimeOffset _spotifyFolderGuardUntil = DateTimeOffset.MinValue;
    private Task _spotifyFolderWriteQueue = Task.CompletedTask;
    private CancellationTokenSource? _spotifyFolderWriteCts;
    private bool _spotifyFolderDeferredResyncScheduled;

    private bool HasPendingRemoteFolderWrites =>
        _tidalFolderWritesInFlight > 0 || _spotifyFolderWritesInFlight > 0 ||
        !_tidalFolderWriteQueue.IsCompleted || !_spotifyFolderWriteQueue.IsCompleted;

    internal Task FlushRemoteFolderWritesAsync() => Task.WhenAll(_tidalFolderWriteQueue, _spotifyFolderWriteQueue);

    private long CurrentRemoteFolderMutationVersion(string provider) =>
        provider == "tidal" ? _tidalFolderMutationVersion : _spotifyFolderMutationVersion;

    private CancellationToken RemoteFolderWriteToken(string provider)
    {
        if (provider == "tidal")
        {
            _tidalFolderWriteCts ??= CancellationTokenSource.CreateLinkedTokenSource(Life);
            return _tidalFolderWriteCts.Token;
        }
        _spotifyFolderWriteCts ??= CancellationTokenSource.CreateLinkedTokenSource(Life);
        return _spotifyFolderWriteCts.Token;
    }

    private void ResetRemoteFolderSyncGuards(string provider)
    {
        if (provider == "tidal")
        {
            _tidalFolderWritesInFlight = 0;
            _tidalFolderMutationVersion++;
            _tidalFolderGuardUntil = DateTimeOffset.MinValue;
            _tidalFolderDeferredResyncScheduled = false;
            var old = _tidalFolderWriteCts;
            _tidalFolderWriteCts = null;
            if (old != null) { try { old.Cancel(); } catch { } old.Dispose(); }
            _tidalFolderWriteQueue = Task.CompletedTask;
        }
        else if (provider == "spotify")
        {
            _spotifyFolderWritesInFlight = 0;
            _spotifyFolderMutationVersion++;
            _spotifyFolderGuardUntil = DateTimeOffset.MinValue;
            _spotifyFolderDeferredResyncScheduled = false;
            var old = _spotifyFolderWriteCts;
            _spotifyFolderWriteCts = null;
            if (old != null) { try { old.Cancel(); } catch { } old.Dispose(); }
            _spotifyFolderWriteQueue = Task.CompletedTask;
        }
    }

    private bool IsRemoteFolderSyncGuarded(string provider) => provider switch
    {
        "tidal" => _tidalFolderWritesInFlight > 0 || DateTimeOffset.UtcNow < _tidalFolderGuardUntil,
        "spotify" => _spotifyFolderWritesInFlight > 0 || DateTimeOffset.UtcNow < _spotifyFolderGuardUntil,
        _ => false
    };

    private void ScheduleDeferredRemoteFolderResync(string provider)
    {
        if (_shutting || _isolated) return;
        if (provider == "tidal")
        {
            if (_tidalFolderDeferredResyncScheduled || !TidalLinked) return;
            _tidalFolderDeferredResyncScheduled = true;
            int rev = _tidalRevision;
            Run(async () =>
            {
                try
                {
                    var remaining = _tidalFolderGuardUntil - DateTimeOffset.UtcNow;
                    int waitMs = (int)Math.Clamp(remaining.TotalMilliseconds + 250, 350, 3000);
                    await Task.Delay(waitMs, Life);
                }
                catch (OperationCanceledException) { return; }
                finally
                {
                    if (rev == _tidalRevision) _tidalFolderDeferredResyncScheduled = false;
                }
                if (!_shutting && rev == _tidalRevision && TidalLinked)
                    await SyncTidalFoldersFastAsync(triggeredByActivation: true);
            }, true);
        }
        else if (provider == "spotify")
        {
            if (_spotifyFolderDeferredResyncScheduled || !SpotifyLinked) return;
            _spotifyFolderDeferredResyncScheduled = true;
            int rev = _spotifyRevision;
            Run(async () =>
            {
                try
                {
                    var remaining = _spotifyFolderGuardUntil - DateTimeOffset.UtcNow;
                    int waitMs = (int)Math.Clamp(remaining.TotalMilliseconds + 250, 350, 2500);
                    await Task.Delay(waitMs, Life);
                }
                catch (OperationCanceledException) { return; }
                finally
                {
                    if (rev == _spotifyRevision) _spotifyFolderDeferredResyncScheduled = false;
                }
                if (!_shutting && rev == _spotifyRevision && SpotifyLinked)
                    await SyncSpotifyRootlistAsync(fromDealer: true);
            }, true);
        }
    }

    private bool ApplyRemotePlaylistFoldersWithFence(string provider, IReadOnlyList<RemotePlaylistFolder>? remoteFolders, long expectedMutationVersion)
    {
        if (remoteFolders == null || _shutting) return false;
        if (expectedMutationVersion != CurrentRemoteFolderMutationVersion(provider) || IsRemoteFolderSyncGuarded(provider))
        {
            ScheduleDeferredRemoteFolderResync(provider);
            return false;
        }
        return SyncRemotePlaylistFolders(provider, remoteFolders);
    }

    private static (string Provider, string RemoteId)? ParseRemoteFolderSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        if (source.StartsWith("tidal:", StringComparison.Ordinal) && source.Length > 6)
            return ("tidal", source[6..]);
        if (source.StartsWith("spotify:", StringComparison.Ordinal) && source.Length > 8)
            return ("spotify", source[8..]);
        return null;
    }

    private static string? ExtractProviderPlaylistId(string key, string provider)
    {
        string prefix = provider + ":";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
        int sep = key.LastIndexOf(':');
        if (sep < 0 || sep + 1 >= key.Length) return null;
        string raw = key[(sep + 1)..];
        if (provider == "tidal")
            return Guid.TryParseExact(raw, "D", out var g) && g != Guid.Empty ? g.ToString("D") : null;
        if (provider == "spotify")
            return Format.IsSpotifyBase62Id(raw) ? raw : null;
        return null;
    }

    private bool HasSyncedFolderForOwner(string provider, string owner)
    {
        string prefix = provider + ":";
        return Store.Prefs.PlaylistFolders.Any(f => f.Owner == owner &&
            f.Source != null && f.Source.StartsWith(prefix, StringComparison.Ordinal));
    }

    private bool CanMutateRemoteFolder(string provider) => provider switch
    {
        "tidal" => !_shutting && TidalLinked && _tidal is { SignedIn: true, Personal: true, UsesV2: false },
        "spotify" => !_shutting && SpotifyLinked && _spotifyClient != null,
        _ => false
    };

    private bool CanCreateRemoteFolder(string provider, string owner) => provider switch
    {
        "tidal" => CanMutateRemoteFolder("tidal") && (_tidal!.TidalFoldersSupported || HasSyncedFolderForOwner("tidal", owner)),
        "spotify" => CanMutateRemoteFolder("spotify") && (_spotifyClient!.LastUserFolders != null || HasSyncedFolderForOwner("spotify", owner)),
        _ => false
    };

    private void EnqueueRemoteFolderWrite(string provider, Func<CancellationToken, Task> operation)
    {
        if (_shutting || provider is not ("tidal" or "spotify")) return;
        int rev = provider == "tidal" ? _tidalRevision : _spotifyRevision;
        CancellationToken writeToken = RemoteFolderWriteToken(provider);
        if (provider == "tidal")
        {
            _tidalFolderWritesInFlight++;
            _tidalFolderMutationVersion++;
        }
        else
        {
            _spotifyFolderWritesInFlight++;
            _spotifyFolderMutationVersion++;
        }

        Task previous = provider == "tidal" ? _tidalFolderWriteQueue : _spotifyFolderWriteQueue;
        async Task RunQueued()
        {
            try { await previous; } catch { }
            bool failed = false;
            try
            {
                if (_shutting || writeToken.IsCancellationRequested) return;
                if (provider == "tidal" ? rev != _tidalRevision : rev != _spotifyRevision) return;
                await operation(writeToken);
            }
            catch (OperationCanceledException) { }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth && provider == "spotify")
            {
                OnSpotifySessionExpired();
            }
            catch (Exception ex)
            {
                failed = true;
                System.Diagnostics.Debug.WriteLine($"ONDA {provider} folder write: {ex.GetType().Name}: {ex.Message}");
                if (!_shutting && !_closingAfterFolderFlush && !_isolated)
                    Notify(Friendly.Error(ex));
            }
            finally
            {
                if (provider == "tidal" && rev == _tidalRevision)
                {
                    _tidalFolderWritesInFlight = Math.Max(0, _tidalFolderWritesInFlight - 1);
                    _tidalFolderMutationVersion++;
                    _tidalFolderGuardUntil = DateTimeOffset.UtcNow.AddSeconds(failed ? 0.5 : 2.0);
                    if (failed) ScheduleDeferredRemoteFolderResync("tidal");
                }
                else if (provider == "spotify" && rev == _spotifyRevision)
                {
                    _spotifyFolderWritesInFlight = Math.Max(0, _spotifyFolderWritesInFlight - 1);
                    _spotifyFolderMutationVersion++;
                    _spotifyFolderGuardUntil = DateTimeOffset.UtcNow.AddSeconds(failed ? 0.5 : 1.5);
                    if (failed) ScheduleDeferredRemoteFolderResync("spotify");
                }
            }
        }

        Task next = RunQueued();
        if (provider == "tidal") _tidalFolderWriteQueue = next;
        else _spotifyFolderWriteQueue = next;
    }

    private bool AttachRemoteFolderSource(string localFolderId, string owner, string provider, string remoteId)
    {
        if (_shutting || owner != PlaylistFolderOwner()) return false;
        string? sanitized = PlaylistFolder.SanitizeSource(provider + ":" + remoteId);
        if (sanitized == null) return false;
        var current = Store.Prefs.PlaylistFolders;
        int idx = current.FindIndex(f => f.Owner == owner && f.Id == localFolderId);
        if (idx < 0) return false;
        if (string.Equals(current[idx].Source, sanitized, StringComparison.Ordinal)) return true;
        var updated = current.ToList();
        updated[idx] = updated[idx] with { Source = sanitized };
        return SaveSidebarPreferences(updated);
    }

    private void PushCreateRemoteFolder(string localFolderId, string owner, string provider)
    {
        if (_shutting || !CanCreateRemoteFolder(provider, owner)) return;
        var cmp = provider == "tidal" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        EnqueueRemoteFolderWrite(provider, async ct =>
        {
            if (_shutting || owner != PlaylistFolderOwner() || !CanCreateRemoteFolder(provider, owner)) return;
            var latest = Store.Prefs.PlaylistFolders.FirstOrDefault(f => f.Owner == owner && f.Id == localFolderId);
            if (latest == null || ParseRemoteFolderSource(latest.Source) != null) return;

            string nameToCreate = latest.Name;
            string? remoteId = provider == "tidal"
                ? await _tidal!.CreateTidalFolderAsync(nameToCreate, ct)
                : await _spotifyClient!.CreateFolderAsync(nameToCreate, ct);
            if (_shutting || string.IsNullOrWhiteSpace(remoteId)) return;

            var afterCreate = Store.Prefs.PlaylistFolders.FirstOrDefault(f => f.Owner == owner && f.Id == localFolderId);
            if (afterCreate == null)
            {
                if (provider == "tidal" && CanMutateRemoteFolder("tidal"))
                    await _tidal!.DeleteTidalFolderAsync(remoteId, ct);
                else if (provider == "spotify" && CanMutateRemoteFolder("spotify"))
                    await _spotifyClient!.DeleteFolderAsync(remoteId, ct);
                return;
            }

            if (!AttachRemoteFolderSource(localFolderId, owner, provider, remoteId)) return;
            if (!string.Equals(afterCreate.Name, nameToCreate, StringComparison.Ordinal))
            {
                if (provider == "tidal" && CanMutateRemoteFolder("tidal"))
                    await _tidal!.RenameTidalFolderAsync(remoteId, afterCreate.Name, ct);
                else if (provider == "spotify" && CanMutateRemoteFolder("spotify"))
                    await _spotifyClient!.RenameFolderAsync(remoteId, afterCreate.Name, ct);
            }

            // Use only the current live keys of afterCreate so playlists removed while create was in flight are never snapped back.
            var toMove = afterCreate.Keys
                .Select(k => ExtractProviderPlaylistId(k, provider))
                .OfType<string>()
                .Distinct(cmp)
                .ToList();
            if (toMove.Count > 0)
            {
                if (provider == "tidal" && CanMutateRemoteFolder("tidal"))
                    await _tidal!.MoveTidalFolderItemsAsync(remoteId, toMove, ct);
                else if (provider == "spotify" && CanMutateRemoteFolder("spotify"))
                    await _spotifyClient!.MovePlaylistsToFolderAsync(toMove, remoteId, ct);
            }
        });
    }

    private void PushRenameRemoteFolder(string localFolderId, string owner)
    {
        var current = Store.Prefs.PlaylistFolders.FirstOrDefault(f => f.Owner == owner && f.Id == localFolderId);
        var parsed = ParseRemoteFolderSource(current?.Source);
        if (parsed == null) return;
        string provider = parsed.Value.Provider;
        if (!CanMutateRemoteFolder(provider)) return;
        EnqueueRemoteFolderWrite(provider, async ct =>
        {
            if (_shutting || owner != PlaylistFolderOwner() || !CanMutateRemoteFolder(provider)) return;
            var latest = Store.Prefs.PlaylistFolders.FirstOrDefault(f => f.Owner == owner && f.Id == localFolderId);
            if (latest == null) return;
            var latestParsed = ParseRemoteFolderSource(latest.Source);
            if (latestParsed is not { } p || p.Provider != provider) return;
            if (provider == "tidal")
                await _tidal!.RenameTidalFolderAsync(p.RemoteId, latest.Name, ct);
            else
                await _spotifyClient!.RenameFolderAsync(p.RemoteId, latest.Name, ct);
        });
    }

    private void PushDeleteRemoteFolder(string? source)
    {
        var parsed = ParseRemoteFolderSource(source);
        if (parsed == null) return;
        string provider = parsed.Value.Provider;
        string remoteId = parsed.Value.RemoteId;
        if (!CanMutateRemoteFolder(provider)) return;
        EnqueueRemoteFolderWrite(provider, async ct =>
        {
            if (_shutting || !CanMutateRemoteFolder(provider)) return;
            if (provider == "tidal")
                await _tidal!.DeleteTidalFolderAsync(remoteId, ct);
            else
                await _spotifyClient!.DeleteFolderAsync(remoteId, ct);
        });
    }

    private void PushFolderMembershipChange(
        string owner,
        string? oldFolderId,
        string? oldFolderSource,
        string? newFolderId,
        string? newFolderSource,
        IReadOnlyCollection<string> movedKeys)
    {
        if (_shutting || movedKeys.Count == 0) return;
        var keyList = movedKeys.Distinct(StringComparer.Ordinal).ToList();
        foreach (string provider in new[] { "tidal", "spotify" })
        {
            var cmp = provider == "tidal" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var providerKeys = keyList.Where(k => ExtractProviderPlaylistId(k, provider) != null).ToList();
            if (providerKeys.Count == 0 || !CanMutateRemoteFolder(provider)) continue;

            var oldParsed = ParseRemoteFolderSource(oldFolderSource);
            var newParsed = ParseRemoteFolderSource(newFolderSource);
            bool oldIsThis = oldParsed?.Provider == provider;
            bool newIsThis = newParsed?.Provider == provider;
            bool inFlightForProvider = provider == "tidal" ? _tidalFolderWritesInFlight > 0 : _spotifyFolderWritesInFlight > 0;
            bool oldMightAttach = oldFolderId != null && oldParsed == null && inFlightForProvider;
            bool canAutoPromote = newFolderId != null && newParsed == null && CanCreateRemoteFolder(provider, owner);
            if (!oldIsThis && !newIsThis && !canAutoPromote && !oldMightAttach) continue;

            EnqueueRemoteFolderWrite(provider, async ct =>
            {
                if (_shutting || owner != PlaylistFolderOwner() || !CanMutateRemoteFolder(provider)) return;
                // Re-read the live folder state so fast back-to-back drags/deletes never apply stale intentions.
                PlaylistFolder? destFolder = newFolderId != null
                    ? Store.Prefs.PlaylistFolders.FirstOrDefault(f => f.Owner == owner && f.Id == newFolderId)
                    : null;
                if (newFolderId != null && destFolder == null) return;

                var liveDestParsed = destFolder != null ? ParseRemoteFolderSource(destFolder.Source) : null;
                string? destRemoteId = null;
                var idsToMove = new List<string>();

                if (destFolder != null)
                {
                    foreach (string k in providerKeys)
                    {
                        if (destFolder.Keys.Contains(k, StringComparer.Ordinal) &&
                            ExtractProviderPlaylistId(k, provider) is { } pid && !idsToMove.Contains(pid, cmp))
                            idsToMove.Add(pid);
                    }
                    if (idsToMove.Count == 0) return;

                    if (liveDestParsed is { } dp && dp.Provider == provider)
                    {
                        destRemoteId = dp.RemoteId;
                    }
                    else if (liveDestParsed == null && CanCreateRemoteFolder(provider, owner))
                    {
                        string nameToCreate = destFolder.Name;
                        string? createdId = provider == "tidal"
                            ? await _tidal!.CreateTidalFolderAsync(nameToCreate, ct)
                            : await _spotifyClient!.CreateFolderAsync(nameToCreate, ct);
                        if (_shutting || string.IsNullOrWhiteSpace(createdId)) return;

                        var afterCreate = Store.Prefs.PlaylistFolders.FirstOrDefault(f => f.Owner == owner && f.Id == destFolder.Id);
                        if (afterCreate == null)
                        {
                            if (provider == "tidal" && CanMutateRemoteFolder("tidal"))
                                await _tidal!.DeleteTidalFolderAsync(createdId, ct);
                            else if (provider == "spotify" && CanMutateRemoteFolder("spotify"))
                                await _spotifyClient!.DeleteFolderAsync(createdId, ct);
                            return;
                        }
                        if (!AttachRemoteFolderSource(destFolder.Id, owner, provider, createdId)) return;
                        if (!string.Equals(afterCreate.Name, nameToCreate, StringComparison.Ordinal))
                        {
                            if (provider == "tidal" && CanMutateRemoteFolder("tidal"))
                                await _tidal!.RenameTidalFolderAsync(createdId, afterCreate.Name, ct);
                            else if (provider == "spotify" && CanMutateRemoteFolder("spotify"))
                                await _spotifyClient!.RenameFolderAsync(createdId, afterCreate.Name, ct);
                        }
                        destRemoteId = createdId;
                        idsToMove = afterCreate.Keys
                            .Select(k => ExtractProviderPlaylistId(k, provider))
                            .OfType<string>()
                            .Distinct(cmp)
                            .ToList();
                    }
                }

                if (destRemoteId != null)
                {
                    if (idsToMove.Count == 0) return;
                    if (provider == "tidal")
                        await _tidal!.MoveTidalFolderItemsAsync(destRemoteId, idsToMove, ct);
                    else
                        await _spotifyClient!.MovePlaylistsToFolderAsync(idsToMove, destRemoteId, ct);
                }
                else
                {
                    bool oldNowThis = oldIsThis || (oldFolderId != null &&
                        ParseRemoteFolderSource(Store.Prefs.PlaylistFolders.FirstOrDefault(f => f.Owner == owner && f.Id == oldFolderId)?.Source)?.Provider == provider);
                    if (!oldNowThis) return;

                    // Only move to root keys that are STILL not inside any remote folder of this provider.
                    var remoteMemberKeys = Store.Prefs.PlaylistFolders
                        .Where(f => f.Owner == owner && ParseRemoteFolderSource(f.Source)?.Provider == provider)
                        .SelectMany(f => f.Keys)
                        .ToHashSet(StringComparer.Ordinal);
                    var toRoot = providerKeys
                        .Where(k => !remoteMemberKeys.Contains(k))
                        .Select(k => ExtractProviderPlaylistId(k, provider))
                        .OfType<string>()
                        .Distinct(cmp)
                        .ToList();
                    if (toRoot.Count == 0) return;

                    if (provider == "tidal")
                        await _tidal!.MoveTidalFolderItemsAsync(null, toRoot, ct);
                    else
                        await _spotifyClient!.MovePlaylistsToFolderAsync(toRoot, null, ct);
                }
            });
        }
    }

    private void NewPlaylistFolder(string owner,Mix? initial=null)
    {
        if(owner!=PlaylistFolderOwner())return;
        Prompt(Loc.T("NewPlaylistFolder"),Loc.T("PlaylistFolderName"),"",Loc.T("Create"),name=>
        {
            if(owner!=PlaylistFolderOwner() || !ValidPlaylistFolderName(owner,name))return;
            var folder=new PlaylistFolder(Guid.NewGuid().ToString("N"),owner,name,false,[]);
            var folders=new List<PlaylistFolder>(Store.Prefs.PlaylistFolders){folder};
            string? initialKey=null;
            PlaylistFolder? previousFolder=null;
            if(initial!=null)
            {
                if(IsPlaylistPinned(initial) || PinnablePlaylistKey(initial) is not {} key)return;
                initialKey=key;
                previousFolder=Store.Prefs.PlaylistFolders.FirstOrDefault(f=>f.Owner==owner && f.Keys.Contains(key));
                folders=PlaylistFolder.Move(folders,owner,new HashSet<string>{key},folder.Id);
            }
            if(!SavePlaylistFolders(folders,folder.Id))return;

            string? targetProvider=null;
            if(initial!=null && initialKey!=null)
            {
                if(initial.Kind==ListKind.Personal && CanCreateRemoteFolder("tidal",owner))
                    targetProvider="tidal";
                else if(initial.Kind==ListKind.SpotifyPlaylist && CanCreateRemoteFolder("spotify",owner))
                    targetProvider="spotify";
            }
            else if(CanCreateRemoteFolder("tidal",owner) && !SpotifyLinked)
                targetProvider="tidal";
            else if(CanCreateRemoteFolder("spotify",owner) && !TidalLinked)
                targetProvider="spotify";

            if(targetProvider!=null)
                PushCreateRemoteFolder(folder.Id,owner,targetProvider);
            else if(initialKey!=null && previousFolder!=null)
                PushFolderMembershipChange(owner,previousFolder.Id,previousFolder.Source,null,null,[initialKey]);
        },PlaylistFolder.MaxNameLength);
    }

    private void PlaylistFolderMenu(MenuAnchor anchor,string id)
    {
        if(CurrentPlaylistFolder(id) is not {} folder)return;
        void Rename()
        {
            if(CurrentPlaylistFolder(id) is not {} current)return;
            Prompt(Loc.T("RenamePlaylistFolder"),Loc.T("PlaylistFolderName"),current.Name,Loc.T("Save"),name=>
            {
                if(CurrentPlaylistFolder(id) is not {} live || !ValidPlaylistFolderName(folder.Owner,name,id))return;
                if(string.Equals(live.Name,name,StringComparison.Ordinal))return;
                if(SavePlaylistFolders(Store.Prefs.PlaylistFolders.Select(f=>f.Id==id?f with {Name=name}:f).ToList()))
                    PushRenameRemoteFolder(id,folder.Owner);
            },PlaylistFolder.MaxNameLength);
        }
        void Delete()
        {
            if(CurrentPlaylistFolder(id) is not {} current)return;
            Confirm(Loc.T("DeletePlaylistFolder"),Loc.F("ConfirmDeletePlaylistFolder",current.Name),Loc.T("Delete"),()=>
            {
                if(CurrentPlaylistFolder(id) is not {} live)return;
                if(SavePlaylistFolders(Store.Prefs.PlaylistFolders.Where(f=>f.Id!=id).ToList()))
                    PushDeleteRemoteFolder(live.Source);
            });
        }
        Menu(anchor,("list-music",Loc.T("ManageFolderPlaylists"),()=>ManageFolderPlaylists(id)),
            ("pencil",Loc.T("RenamePlaylistFolder"),Rename),("trash-2",Loc.T("DeletePlaylistFolder"),Delete));
    }

    private void MoveToPlaylistFolder(Mix mix,string owner,string? id)
    {
        if(owner!=PlaylistFolderOwner() || IsPlaylistPinned(mix) || PinnablePlaylistKey(mix) is not {} key ||
           id!=null && CurrentPlaylistFolder(id)==null)return;
        var folders=Store.Prefs.PlaylistFolders;
        var oldFolder=folders.FirstOrDefault(f=>f.Owner==owner && f.Keys.Contains(key));
        if(oldFolder?.Id==id)return;
        var newFolder=id!=null ? CurrentPlaylistFolder(id) : null;
        if(SavePlaylistFolders(PlaylistFolder.Move(folders,owner,new HashSet<string>{key},id)))
            PushFolderMembershipChange(owner,oldFolder?.Id,oldFolder?.Source,newFolder?.Id,newFolder?.Source,[key]);
    }

    private void AddPlaylistFolderActions(List<(string,string,Action)> items,Mix mix)
    {
        if(IsPlaylistPinned(mix) || PlaylistFolderOwner() is not {} owner ||
           PinnablePlaylistKey(mix) is not {} key)return;
        void Choose()
        {
            if(owner!=PlaylistFolderOwner() || IsPlaylistPinned(mix) || PinnablePlaylistKey(mix)!=key)return;
            var folders=Store.Prefs.PlaylistFolders.Where(f=>f.Owner==owner && !f.Keys.Contains(key)).ToList();
            if(folders.Count==0){NewPlaylistFolder(owner,mix);return;}
            var choices=V();
            foreach(var folder in folders)
            {
                var row=GridOf("30 *");
                Icon("folder",18,"Muted").Put(row);
                Text(folder.Name,13.5,"Text",600).Spaced(8).Put(row,1);
                var button=ButtonOf(row,()=>{EndDialog();MoveToPlaylistFolder(mix,owner,folder.Id);},folder.Name).Put(choices);
                button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                button.Height=42;
                AutomationProperties.SetAutomationId(button,"MoveToFolder");
            }
            var scroll=Scroll(choices);
            scroll.MaxHeight=252;
            var create=ActionButton(Loc.T("NewPlaylistFolder"),()=>NewPlaylistFolder(owner,mix),"folder-plus");
            create.HorizontalAlignment=HorizontalAlignment.Left;
            Modal(Loc.T("MoveToPlaylistFolder"),V(Text(PlaylistLabel(mix),14,"Muted",500),scroll.Spaced(0,12,0,14),create));
        }
        items.Add(("folder-input",Loc.T("MoveToPlaylistFolder"),Choose));
        if(Store.Prefs.PlaylistFolders.Any(f=>f.Owner==owner && f.Keys.Contains(key)))
            items.Add(("folder-output",Loc.T("RemoveFromPlaylistFolder"),()=>MoveToPlaylistFolder(mix,owner,null)));
    }

    private sealed record FolderChoice(string Key,string Title,string Detail,string Cover);

    private void ManageFolderPlaylists(string id)
    {
        if(CurrentPlaylistFolder(id) is not {} folder)return;
        var parents=Store.Prefs.PlaylistFolders.Where(f=>f.Owner==folder.Owner)
            .SelectMany(f=>f.Keys.Select(key=>(key,f.Name)))
            .GroupBy(p=>p.key,StringComparer.Ordinal)
            .ToDictionary(g=>g.Key,g=>g.First().Name,StringComparer.Ordinal);
        var choices=new List<FolderChoice>();
        foreach(var mix in AccountPlaylists())
        {
            if(PlaylistPinKey(mix) is not {} key || IsPlaylistPinned(mix))continue;
            string source=mix.Kind switch
            {
                ListKind.Personal=>"TIDAL",
                ListKind.SpotifyPlaylist=>"Spotify",
                _=>AppleMusicSourceOf(mix.Id)!=null?"Apple Music · ONDA":"ONDA"
            };
            string detail=source+" · "+Format.Count(DisplayTrackCount(mix));
            if(parents.TryGetValue(key,out var name))detail+=" · "+name;
            choices.Add(new(key,PlaylistLabel(mix),detail,mix.Cover));
        }

        var initial=folder.Keys.ToHashSet(StringComparer.Ordinal);
        var selected=choices.Where(c=>initial.Contains(c.Key)).Select(c=>c.Key).ToHashSet(StringComparer.Ordinal);
        var title=GridOf("* auto");
        Text(folder.Name,14,"Text",600).Tip(folder.Name).Spaced(0,0,12).Put(title);
        var count=Text("",13,"Muted",500).Put(title,1);
        var view=V(title);
        var area=GridOf();
        var list=new ListBox
        {
            ItemTemplate=(DataTemplate)FindResource("FolderPlaylistTemplate"),
            SelectionMode=SelectionMode.Multiple,Height=48*Math.Clamp(choices.Count,1,6),
            BorderThickness=new Thickness(0),Padding=new Thickness(0)
        }.Put(area);
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(list,true);
        VirtualizingPanel.SetVirtualizationMode(list,VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(list,ScrollUnit.Pixel);
        AutomationProperties.SetAutomationId(list,"FolderPlaylists");
        AutomationProperties.SetName(list,Loc.T("ManageFolderPlaylists"));
        var empty=Text(Loc.T(choices.Count==0?"NoUnpinnedPlaylists":"NoResults"),13,"Muted").Put(area);
        empty.HorizontalAlignment=HorizontalAlignment.Center;
        bool filtering=false;
        list.SelectionChanged+=(_,e)=>
        {
            if(filtering)return;
            foreach(FolderChoice choice in e.RemovedItems)selected.Remove(choice.Key);
            foreach(FolderChoice choice in e.AddedItems)selected.Add(choice.Key);
            count.Text=Loc.LibraryCount(selected.Count,true);
        };
        void Filter(string query)
        {
            var matches=query.Length==0?choices:choices.Where(c=>Loc.Culture.CompareInfo.IndexOf(
                c.Title,query,CompareOptions.IgnoreCase|CompareOptions.IgnoreNonSpace)>=0).ToList();
            filtering=true;
            try
            {
                list.SelectedItems.Clear();
                list.ItemsSource=matches;
                foreach(var choice in matches)
                    if(selected.Contains(choice.Key))list.SelectedItems.Add(choice);
            }
            finally{filtering=false;}
            if(matches.Count>0)list.ScrollIntoView(matches[0]);
            empty.Visibility=matches.Count==0?Visibility.Visible:Visibility.Collapsed;
            count.Text=Loc.LibraryCount(selected.Count,true);
        }
        Action? cleanup=null;
        if(choices.Count>6)
        {
            FilterBox(Loc.T("FilterPlaylists"),out var input).Spaced(0,14).Put(view);
            AutomationProperties.SetAutomationId(input,"FolderPlaylistFilter");
            input.TextChanged+=(_,_)=>Filter(input.Text.Trim());
            void FindPlaylist(object sender,KeyEventArgs e)
            {
                if(e.Key!=Key.F || Keyboard.Modifiers!=ModifierKeys.Control)return;
                e.Handled=true;
                input.Focus();
                input.SelectAll();
            }
            Overlay.PreviewKeyDown+=FindPlaylist;
            cleanup=()=>Overlay.PreviewKeyDown-=FindPlaylist;
        }
        Filter("");
        area.Spaced(0,12,0,18).Put(view);

        void Save()
        {
            if(CurrentPlaylistFolder(id) is not {} liveFolder){EndDialog();return;}
            // Commit only user edits, never a partial snapshot from search
            // or a refresh that happened while the chooser was displayed.
            var live=AccountPlaylists().Where(m=>!IsPlaylistPinned(m)).Select(PlaylistPinKey).OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            var added=selected.Where(k=>!initial.Contains(k) && live.Contains(k)).ToHashSet(StringComparer.Ordinal);
            var removed=choices.Select(c=>c.Key).Where(k=>initial.Contains(k) && !selected.Contains(k) && live.Contains(k))
                .ToHashSet(StringComparer.Ordinal);
            var beforeFolders=Store.Prefs.PlaylistFolders;
            var prevByKey=beforeFolders.Where(f=>f.Owner==folder.Owner)
                .SelectMany(f=>f.Keys.Select(k=>(k,f)))
                .GroupBy(p=>p.k,StringComparer.Ordinal)
                .ToDictionary(g=>g.Key,g=>g.First().f,StringComparer.Ordinal);
            var folders=beforeFolders;
            if(removed.Count>0)folders=PlaylistFolder.Move(folders,folder.Owner,removed,null);
            if(added.Count>0)folders=PlaylistFolder.Move(folders,folder.Owner,added,id);
            if(removed.Count+added.Count==0)
            {
                EndDialog();
                return;
            }
            if(SavePlaylistFolders(folders))
            {
                if(removed.Count>0)
                    PushFolderMembershipChange(folder.Owner,liveFolder.Id,liveFolder.Source,null,null,removed);
                if(added.Count>0)
                    PushFolderMembershipChange(folder.Owner,null,null,liveFolder.Id,liveFolder.Source,added);
                EndDialog();
            }
        }
        var save=ActionButton(Loc.T("Save"),Save,null,"Text");
        AutomationProperties.SetAutomationId(save,"SaveFolderPlaylists");
        var actions=H(ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,0,8),save).Put(view);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        Modal(Loc.T("ManageFolderPlaylists"),view,470,cleanup);
    }

    // Syncs remote playlist folders from Spotify or TIDAL into the active sidebar's
    // PlaylistFolders list, preserving user-created local folders, collapsed state,
    // pinned playlists, and memberships belonging to other providers.
    private bool SyncRemotePlaylistFolders(string provider, IReadOnlyList<RemotePlaylistFolder>? remoteFolders)
    {
        if (remoteFolders == null || _shutting) return false;
        if (PlaylistFolderOwner() is not { } owner) return false;
        if (provider is not ("spotify" or "tidal")) return false;
        if (IsRemoteFolderSyncGuarded(provider)) return false;

        string sourcePrefix = provider + ":";
        string keyPrefix = provider + ":";
        string providerLabel = provider == "spotify" ? "Spotify" : "TIDAL";

        // Map remote playlist IDs to the exact pin/folder keys used by this account.
        // Fall back to deterministic canonical keys so a folder member is never dropped if library refresh lags behind.
        var idToKey = new Dictionary<string, string>(provider == "tidal" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        IEnumerable<Mix> sourceLists = provider == "spotify" ? _spotifyLibrary : _tidalLibrary;
        foreach (var mix in sourceLists)
        {
            if (PlaylistPinKey(mix) is { } key && key.StartsWith(keyPrefix, StringComparison.Ordinal))
                idToKey[mix.Id] = key;
        }
        string profileKey = AccountKey(_api);
        string providerAcctKey = provider == "spotify" ? SpotifyAccountKey() : AccountKey(_tidal);
        string? MapPlaylistKey(string pid)
        {
            if (string.IsNullOrWhiteSpace(pid)) return null;
            if (idToKey.TryGetValue(pid, out string? existingKey)) return existingKey;
            if (providerAcctKey.Length == 0 || (_api.SignedIn && profileKey.Length == 0)) return null;
            if (provider == "tidal" && Guid.TryParseExact(pid, "D", out var g) && g != Guid.Empty)
                return $"tidal:{profileKey}:{providerAcctKey}:{g:D}";
            if (provider == "spotify" && Format.IsSpotifyBase62Id(pid))
                return $"spotify:{profileKey}:{providerAcctKey}:{pid}";
            return null;
        }

        var existing = Store.Prefs.PlaylistFolders;
        var currentOwner = existing.Where(f => f.Owner == owner).ToList();

        // Collect all remote folders in order, mapping playlist IDs -> keys.
        var sourceCmp = provider == "tidal" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var remoteBySource = new Dictionary<string, (string Name, string[] Keys)>(sourceCmp);
        var remoteOrder = new List<string>(remoteFolders.Count);
        var claimedRemoteKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rf in remoteFolders)
        {
            if (rf == null || string.IsNullOrWhiteSpace(rf.Id) || string.IsNullOrWhiteSpace(rf.Name)) continue;
            string? src = PlaylistFolder.SanitizeSource(sourcePrefix + rf.Id.Trim());
            if (src == null || remoteBySource.ContainsKey(src)) continue;
            string cleanName = Format.SafeTitle(rf.Name, PlaylistFolder.MaxNameLength);
            if (cleanName.Length == 0) continue;
            var mapped = new List<string>();
            foreach (string pid in rf.PlaylistIds ?? [])
            {
                if (MapPlaylistKey(pid) is { } k && claimedRemoteKeys.Add(k))
                    mapped.Add(k);
            }
            remoteBySource[src] = (cleanName, mapped.ToArray());
            remoteOrder.Add(src);
        }

        // Fast bail-out if there are no remote folders and no previously synced folders for this provider.
        bool hadSynced = currentOwner.Any(f => f.Source != null && f.Source.StartsWith(sourcePrefix, StringComparison.Ordinal));
        if (remoteOrder.Count == 0 && !hadSynced) return false;

        // Track previous remote folder assignment per playlist key so that whenever a
        // playlist is placed or moved into a remote folder on TIDAL/Spotify, ONDA
        // automatically unpins it instead of hiding it outside the folder ("0 playlists").
        // A per-owner/provider one-time migration also resolves pins left over from earlier builds.
        var prevRemoteSourceByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in currentOwner)
        {
            if (f.Source != null && f.Source.StartsWith(sourcePrefix, StringComparison.Ordinal))
                foreach (string k in f.Keys) prevRemoteSourceByKey.TryAdd(k, f.Source);
        }

        string migrationKey = owner + "|" + provider;
        bool needPinMigration = Store.Prefs.RemoteFolderPinMigratedOwners == null || !Store.Prefs.RemoteFolderPinMigratedOwners.Contains(migrationKey);
        Dictionary<string, int>? updatedPins = null;
        if (Store.Prefs.PlaylistPins.Count > 0)
        {
            var keysToUnpin = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (src, remote) in remoteBySource)
            {
                foreach (string k in remote.Keys)
                {
                    if (!Store.Prefs.PlaylistPins.ContainsKey(k)) continue;
                    if (needPinMigration || !prevRemoteSourceByKey.TryGetValue(k, out string? prevSrc) || !sourceCmp.Equals(prevSrc, src))
                        keysToUnpin.Add(k);
                }
            }
            if (keysToUnpin.Count > 0)
            {
                var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var entry in Workspace.SanitizePlaylistOrder(Store.Prefs.PlaylistPins).OrderBy(p => p.Value))
                {
                    if (!keysToUnpin.Contains(entry.Key))
                        remaining[entry.Key] = remaining.Count;
                }
                updatedPins = remaining;
            }
        }
        bool markMigrated = needPinMigration && remoteBySource.Values.Any(r => r.Keys.Length > 0);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string FitSuffix(string desired, string suffix)
        {
            int maxBase = Math.Max(1, PlaylistFolder.MaxNameLength - suffix.Length);
            string head = desired.Length > maxBase ? desired[..maxBase].TrimEnd() : desired;
            return Format.SafeTitle(head + suffix, PlaylistFolder.MaxNameLength);
        }
        string UniqueFolderName(string desired)
        {
            if (usedNames.Add(desired)) return desired;
            string tagged = FitSuffix(desired, $" ({providerLabel})");
            if (tagged.Length > 0 && usedNames.Add(tagged)) return tagged;
            for (int n = 2; n <= 99; n++)
            {
                string numbered = FitSuffix(desired, $" ({n})");
                if (numbered.Length > 0 && usedNames.Add(numbered)) return numbered;
            }
            return desired;
        }

        // Reserve names of local and other-provider folders first so remote folders never collide.
        foreach (var f in currentOwner)
            if (f.Source == null || !f.Source.StartsWith(sourcePrefix, StringComparison.Ordinal))
                usedNames.Add(f.Name);

        var updatedOwner = new List<PlaylistFolder>(currentOwner.Count + remoteOrder.Count);
        var handledSources = new HashSet<string>(sourceCmp);

        // Update existing folders in place (preserving sidebar order and Collapsed state).
        foreach (var folder in currentOwner)
        {
            bool isThisProvider = folder.Source != null && folder.Source.StartsWith(sourcePrefix, StringComparison.Ordinal);
            if (!isThisProvider)
            {
                string[] kept = folder.Keys.Where(k => !claimedRemoteKeys.Contains(k)).ToArray();
                updatedOwner.Add(kept.Length == folder.Keys.Length ? folder : folder with { Keys = kept });
                continue;
            }

            if (remoteBySource.TryGetValue(folder.Source!, out var remote))
            {
                handledSources.Add(folder.Source!);
                var foreignKeys = folder.Keys.Where(k => !k.StartsWith(keyPrefix, StringComparison.Ordinal)).ToList();
                var mergedKeys = remote.Keys.Concat(foreignKeys).Distinct(StringComparer.Ordinal).ToArray();
                string finalName = UniqueFolderName(remote.Name);
                updatedOwner.Add(folder with { Name = finalName, Keys = mergedKeys });
            }
            else
            {
                // Deleted remotely: drop it unless it still holds non-this-provider playlists.
                var foreignKeys = folder.Keys.Where(k => !k.StartsWith(keyPrefix, StringComparison.Ordinal)).ToArray();
                if (foreignKeys.Length > 0)
                {
                    string finalName = UniqueFolderName(folder.Name);
                    updatedOwner.Add(folder with { Name = finalName, Keys = foreignKeys, Source = null });
                }
            }
        }

        // Append brand-new remote folders discovered for this provider.
        foreach (string src in remoteOrder)
        {
            if (handledSources.Contains(src)) continue;
            var remote = remoteBySource[src];
            string finalName = UniqueFolderName(remote.Name);
            updatedOwner.Add(new PlaylistFolder(Guid.NewGuid().ToString("N"), owner, finalName, false, remote.Keys, src));
        }

        // Reassemble preserving the exact relative ordering of other owners in Store.Prefs.PlaylistFolders.
        var reassembled = new List<PlaylistFolder>(existing.Count + remoteOrder.Count);
        int ownerInsertPos = existing.FindIndex(f => f.Owner == owner);
        bool insertedOwner = false;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Owner == owner)
            {
                if (!insertedOwner)
                {
                    reassembled.AddRange(updatedOwner);
                    insertedOwner = true;
                }
            }
            else
            {
                reassembled.Add(existing[i]);
            }
        }
        if (!insertedOwner) reassembled.AddRange(updatedOwner);

        var combined = PlaylistFolder.Sanitize(reassembled);
        bool foldersIdentical = combined.Count == existing.Count && combined.Zip(existing).All(p =>
            p.First.Id == p.Second.Id && p.First.Owner == p.Second.Owner && p.First.Name == p.Second.Name &&
            p.First.Collapsed == p.Second.Collapsed && p.First.Source == p.Second.Source &&
            p.First.Keys.SequenceEqual(p.Second.Keys, StringComparer.Ordinal));
        if (foldersIdentical && updatedPins == null)
        {
            if (markMigrated)
            {
                Store.Prefs.RemoteFolderPinMigratedOwners ??= [];
                Store.Prefs.RemoteFolderPinMigratedOwners.Add(migrationKey);
                SaveSoon();
            }
            return false;
        }

        return SaveSidebarPreferences(combined, pins: updatedPins, markPinMigratedKey: markMigrated ? migrationKey : null);
    }

    private bool HasUnknownRemoteFolderPlaylists(string provider, IReadOnlyList<RemotePlaylistFolder>? remoteFolders)
    {
        if (remoteFolders == null || remoteFolders.Count == 0) return false;
        var cmp = provider == "tidal" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = (provider == "spotify" ? _spotifyLibrary : _tidalLibrary).Select(m => m.Id).ToHashSet(cmp);
        foreach (var rf in remoteFolders)
            foreach (string pid in rf.PlaylistIds ?? [])
                if (!string.IsNullOrWhiteSpace(pid) && !known.Contains(pid))
                    return true;
        return false;
    }
}
