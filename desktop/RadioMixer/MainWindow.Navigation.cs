using Page = RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Keep only browsing state here. The playback queue and the listening
    // history have separate lifetimes and must never be replayed by Back.
    private sealed record Visit(Page Page, Page Parent, Mix? Playlist, bool FromLibrary,
        string Query, string Category, string Filter, TrackPosition? Selected, double Offset, ArtistView? Artist);

    // A reloaded playlist can contain new objects for the same occurrences.
    // Keep an ordinal as well as the timestamp for undated or equal-date copies.
    private sealed record TrackPosition(Track Song, int Occurrence)
    {
        private static bool SameSong(Track a, Track b) => a.SpotifyUri is { Length: > 0 } uri
            ? b.SpotifyUri == uri : a.Id == b.Id;

        public static TrackPosition? Capture(ListBox? table, List<Track> rows)
        {
            if (table?.SelectedItem is not TrackItem item) return null;
            var song = item.Item;
            int prior = rows.Take(table.SelectedIndex).Count(t => SameSong(song, t) && t.AddedAt == song.AddedAt);
            return new(song, prior);
        }

        public int IndexIn(List<Track> rows)
        {
            int reference = -1, match = -1, ordinal = 0, count = 0, last = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (!SameSong(Song, row)) continue;
                count++;
                last = i;
                if (Song.AddedAt != row.AddedAt) continue;
                if (ordinal++ == Occurrence) match = i;
                if (ReferenceEquals(Song, row) && (reference < 0 || match == i)) reference = i;
            }
            if (reference >= 0) return reference;
            if (match >= 0) return match;
            // Metadata enrichment can supply a previously unknown date.
            return count == 1 && Occurrence == 0 && Song.AddedAt == null ? last : -1;
        }
    }

    private readonly List<Visit> _backPages = [], _forwardPages = [];
    private (int Profile, int Tidal, int Spotify) _historyOwner;
    private Visit? _restoringPage, _pendingListPosition;
    private bool _playlistFromLibrary;

    // Keep ordinary playlists opened from Radio, but skip game-only copies
    // and the station manager when traversing history in music-only mode.
    private bool CanRevisit(Visit visit) => LocalOnly ? visit.Page is Page.LocalFiles or Page.Stations or Page.Queue or Page.Settings : GameIntegrationEnabled ||
        visit.Page != Page.Stations && !(visit.Playlist is { Kind: ListKind.Mixer } mix && IsRadioCopy(mix.Id));

    private bool HistoryIsCurrent()
    {
        var owner = (_profileRevision, _tidalRevision, _spotifyRevision);
        if (_historyOwner == owner) return true;
        _historyOwner = owner;
        _backPages.Clear();
        _forwardPages.Clear();
        _recentSearches.Clear();
        _pendingListPosition = null;
        RefreshHistoryButtons();
        _return = Page.Home;
        return false;
    }

    private Mix? LibraryVersion(Mix mix) => mix.Kind switch
    {
        ListKind.Favorites when TidalLinked => CurrentTidalFavoritesMix(),
        ListKind.Personal when TidalLinked => _tidalLibrary.FirstOrDefault(m => m.Id.Equals(mix.Id, StringComparison.OrdinalIgnoreCase)),
        ListKind.SpotifyFavorites when SpotifyLinked => CurrentSpotifyFavoritesMix(),
        ListKind.SpotifyPlaylist when SpotifyLinked => _spotifyLibrary.FirstOrDefault(m => m.Id == mix.Id),
        ListKind.Mixer or ListKind.Personal or ListKind.Favorites =>
            _library.FirstOrDefault(m => m.Id == mix.Id && m.Kind == mix.Kind) ??
            (GameIntegrationEnabled && _stationData.TryGetValue(mix.Id, out var station) && station.Kind == mix.Kind ? station : null),
        _ => null
    };

    private ScrollViewer? BrowseScroller() => _page switch
    {
        Page.Library => _libraryScroll,
        Page.Search => FindScroll(_searchBody),
        Page.Playlist or Page.LocalFiles or Page.History or Page.Queue => FindScroll(_trackList),
        Page.Artist => FindScroll(OtherView.Content as DependencyObject),
        Page.Stations or Page.Settings => FindScroll(OtherView.Content as DependencyObject),
        _ => null
    };

    private void SaveVisit(List<Visit> stack)
    {
        if (!GameIntegrationEnabled && _page == Page.Stations) return;
        var list = _page == Page.Playlist ? _activeList : null;
        if (_page == Page.Playlist && (list == null || list is { Id: "DJ_MIXER", Tracks.Count: 0 })) return;
        // Resolve user-owned lists again on return, including edits and deletions.
        bool fromLibrary = list != null && _playlistFromLibrary;
        if (list != null && fromLibrary) list = list with { Tracks = [] };
        bool search = _page == Page.Search;
        var query = search || list != null && _return == Page.Search ? SearchBox.Text : "";
        if (search) RememberSearchCatalog();
        if (stack.Count == 32) stack.RemoveAt(0);
        stack.Add(new Visit(_page, _return, list, fromLibrary, query, _searchType,
            _playlistFilter?.Text ?? "", TrackPosition.Capture(_trackList, _visibleTracks), BrowseScroller()?.VerticalOffset ?? 0,
            _page==Page.Artist?_artistView:null));
    }

    private void RememberPage(Page destination, Mix? list = null, string? category = null)
    {
        _pendingListPosition = _restoringPage?.Page == Page.Playlist ? _restoringPage : null;
        if (_restoringPage != null || !_ready || _shutting) return;
        if (!HistoryIsCurrent() && (destination == Page.Home || _page is Page.Search or Page.Playlist)) return;
        if (_page == destination)
        {
            if (destination == Page.Playlist)
            {
                if (_activeList?.Id == (list?.Id ?? "DJ_MIXER") && _activeList.Kind == (list?.Kind ?? ListKind.Radio)) return;
            }
            else if (destination != Page.Artist && (destination != Page.Search || category == null || category == _searchType)) return;
        }
        SaveVisit(_backPages);
        _forwardPages.Clear();
        RefreshHistoryButtons();
    }

    private void BrowseButton(bool forward)
    {
        if (_mini || _shutting || _volumeDrag != null || _scrollTarget != null) return;
        if (Overlay.IsVisible)
        {
            if (!forward) EndDialog();
            return;
        }
        MoveInHistory(forward);
    }

    private bool MoveInHistory(bool forward)
    {
        if (_restoringPage != null || !HistoryIsCurrent()) return false;
        var stack = forward ? _forwardPages : _backPages;
        while (stack.Count != 0)
        {
            var visit = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            if (!CanRevisit(visit)) continue;
            var list = visit.FromLibrary && visit.Playlist != null ? LibraryVersion(visit.Playlist) : visit.Playlist;
            if (visit.Page == Page.Playlist && list == null) continue;
            if (list?.Kind == ListKind.Favorites && TidalFavoritesDisplayCount == 0 ||
                list?.Kind == ListKind.SpotifyFavorites && SpotifyFavoritesDisplayCount == 0) continue;
            if (visit.Page == _page && visit.Page is not (Page.Playlist or Page.Search or Page.Artist)) continue;
            SaveVisit(forward ? _backPages : _forwardPages);
            _restoringPage = visit;
            try
            {
                if (SearchBox.IsKeyboardFocused) FocusWindowHost();
                if (visit.Page is Page.Search or Page.Playlist)
                {
                    _clearing = true;
                    try { SearchBox.Text = visit.Query; }
                    finally { _clearing = false; }
                    _term = visit.Query.Trim();
                    _searchType = visit.Category;
                    _searchPage = 0;
                }
                if (visit.Artist != null)
                {
                    OpenArtistPage(visit.Artist);
                    RestorePosition(visit);
                }
                else if (list != null)
                {
                    if(list is {Kind:ListKind.Radio,Id:"DJ_MIXER"})OpenRecommendations();
                    else
                    {
                        bool hydrated = list.Kind switch
                        {
                            ListKind.Favorites => _tidalFavoritesHydrated,
                            ListKind.Personal => _tidalHydratedIds.Contains(list.Id),
                            ListKind.SpotifyFavorites => _spotifyFavoritesHydrated,
                            ListKind.SpotifyPlaylist => _spotifyHydratedIds.Contains(list.Id),
                            _ => list.Tracks.Count > 0 && list.Tracks.Count >= list.Total
                        };
                        OpenList(list, !hydrated);
                    }
                    _return = !GameIntegrationEnabled && visit.Parent == Page.Stations ? Page.Home : visit.Parent;
                }
                else
                {
                    Navigate(visit.Page);
                    RestorePosition(visit);
                }
                return true;
            }
            finally { _restoringPage = null; RefreshHistoryButtons(); }
        }
        RefreshHistoryButtons();
        return false;
    }

    private void RestorePosition(Visit visit)
    {
        if (visit.Selected != null && _trackList != null)
            _trackList.SelectedIndex = visit.Selected.IndexIn(_visibleTracks);
        if (visit.Offset <= 0 || OtherView.Content is not FrameworkElement view) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(OtherView.Content, view)) BrowseScroller()?.ScrollToVerticalOffset(visit.Offset);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
