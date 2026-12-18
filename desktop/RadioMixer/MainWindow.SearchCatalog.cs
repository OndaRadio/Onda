using System.Globalization;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Keep complete catalog pages across tabs and Back, but
    // recalculate visible rows with the current library and availability rules.
    private sealed class SearchCatalog(string term,MixerApi api,int profile,int tidal)
    {
        private readonly string? _user=api.User?.Id;
        public string Term=>term;
        public MixerApi Api=>api;
        public SearchPage<Track>? Tracks;
        public SearchPage<SearchArtist>? Artists;
        public SearchPage<Mix>? Albums,Playlists;
        public long CheckedAlbumId;
        public Mix? ParentAlbum;
        // Appending replaces a SearchPage and its item list. A shallow copy
        // keeps a later append from growing a saved catalog beyond its budget.
        public SearchCatalog Snapshot()=>(SearchCatalog)MemberwiseClone();
        public bool Matches(MainWindow window)=>ReferenceEquals(api,window._api) && _user==api.User?.Id &&
            profile==window._profileRevision && tidal==window._tidalRevision && term==window._term;
        public bool Loaded(string group)=>group switch {
            "Brani"=>Tracks!=null,"Album"=>Albums!=null,"Artisti"=>Artists!=null,_=>Playlists!=null};
        public bool More(string group)=>group switch {
            "Brani"=>Tracks?.HasMore==true,"Album"=>Albums?.HasMore==true,
            "Artisti"=>Artists?.HasMore==true,"Playlist"=>Playlists?.HasMore==true,_=>false};
    }

    private readonly record struct LocalMatch(Track Song,int Rank,bool Album);

    private sealed class SearchSession(SearchCatalog data,CancellationToken token)
    {
        public SearchCatalog Data=>data;
        public CancellationToken Token=>token;
        public readonly HashSet<string> Busy=[],Failed=[];
        public List<LocalMatch> Local=[];
        public bool Preparing=true,RedrawPending;
        public bool Current(MainWindow window)=>!token.IsCancellationRequested && !window._shutting &&
            window._page==Page.Search && ReferenceEquals(window._searchBody?.Tag,this) && data.Matches(window);
    }

    private SearchCatalog? _searchCatalog;
    private readonly List<SearchCatalog> _recentSearches=[];

    // Keep only completed remote pages, including their raw paging cursors.
    // Never retain the local index, a view, or one result list per history entry.
    private void RememberSearchCatalog()
    {
        if(_searchCatalog is not {} data || !data.Matches(this) || data.Term.Length==0)return;
        _recentSearches.RemoveAll(c=>c.Term==data.Term);
        int rows=(data.Tracks?.Items.Count??0)+(data.Albums?.Items.Count??0)+
            (data.Artists?.Items.Count??0)+(data.Playlists?.Items.Count??0);
        if(rows is 0 or >500)return;
        _recentSearches.Add(data.Snapshot());
        if(_recentSearches.Count>3)_recentSearches.RemoveAt(0);
    }

    private void InvalidateSearchCatalog()
    {
        _typing?.Cancel();
        _searchCatalog=null;
        _recentSearches.Clear();
        _searchTracks=[];
        _searchPage=0;
        if(_ready && !_shutting && _page==Page.Search)Lookup();
    }

    private void SearchNow()
    {
        if(_page!=Page.Search || _searchBody is not {} host)return;
        _typing?.Cancel();_typing?.Dispose();
        _typing=CancellationTokenSource.CreateLinkedTokenSource(PageToken());
        if(_searchCatalog?.Matches(this)!=true)
            _searchCatalog=(_restoringPage?.Page==Page.Search?_recentSearches.Find(c=>c.Matches(this))?.Snapshot():null)
                ??new(_term,_api,_profileRevision,_tidalRevision);
        var session=new SearchSession(_searchCatalog,_typing.Token);
        host.Tag=session;
        _trackList=null;_visibleTracks=[];_searchTracks=[];_searchPage=0;
        var term=session.Data.Term;
        if(term.Length==0)
        {
            session.Preparing=false;
            DrawSearch(session,reset:true);
            return;
        }

        // Snapshot the mutable index on the dispatcher. Filtering a large
        // collection must not stall typing, playback, or a category switch.
        DrawSearch(session,reset:true);
        var culture=Loc.Culture;
        var restored=_restoringPage;
        Run(async()=>
        {
            if(term.Length>=2 && restored==null)await Task.Delay(130,session.Token);
            if(!session.Current(this))return;
            var songs=Store.Tracks.Values.ToArray();
            var matches=await Task.Run(()=>
            {
                var wanted=term.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                bool Match(string field,string word)=>culture.CompareInfo.IndexOf(field,word,
                    CompareOptions.IgnoreCase|CompareOptions.IgnoreNonSpace)>=0;
                var list=new List<LocalMatch>();
                foreach(var song in songs)
                {
                    session.Token.ThrowIfCancellationRequested();
                    bool ok=true;
                    foreach(var word in wanted)
                        if(!Match(song.Title,word) && !Match(song.Artist,word) && !Match(song.Album,word)){ok=false;break;}
                    if(ok)list.Add(new(song,SearchRank(song.Title,term,culture.CompareInfo),
                        song.AlbumId>0 && (Match(song.Album,term) || Match(song.Artist,term))));
                    if(list.Count==50000)break;
                }
                return list;
            },session.Token);
            if(!session.Current(this))return;
            session.Local=matches;
            if(term.Length>=2 && restored==null && !session.Data.Loaded(PrimaryGroup()))
            {
                if(matches.Count!=0 || _searchType is "Top" or "Playlist")DrawSearch(session);
                await Task.Delay(120,session.Token);
            }
            if(!session.Current(this))return;
            session.Preparing=false;
            RequestSearch(session);
            DrawSearch(session);
            if(restored!=null && restored.Category==_searchType)RestorePosition(restored);
        },true);
    }

    private bool CanSearchOnline=>_api.CanSearchCatalog && !Store.InvalidConfig &&
        (!Store.RequiresProfile || _api.SignedIn);
    private string PrimaryGroup()=>_searchType=="Top" || (_searchType=="Artisti" && !_api.CanSearchArtists)
        ?"Brani":_searchType;
    private string[] SearchGroups()=>_searchType=="Album"?["Album","Brani"]:_searchType!="Top"?[PrimaryGroup()]:_api.CanSearchArtists?
        ["Brani","Album","Playlist","Artisti"]:["Brani","Album","Playlist"];

    private void RequestSearch(SearchSession session,bool retry=false,bool more=false)
    {
        if(!session.Current(this) || session.Preparing || session.Data.Term.Length<2 || !CanSearchOnline)return;
        foreach(string group in SearchGroups())
        {
            if(group!="Playlist" && MixerApi.PublicPlaylistId(session.Data.Term,out _))continue;
            if(session.Busy.Contains(group))continue;
            if(more && group!=PrimaryGroup())continue;
            if(retry && !session.Failed.Contains(group))continue;
            if(!retry && !more && (session.Data.Loaded(group) || session.Failed.Contains(group)))continue;
            if(more && !session.Data.More(group))continue;
            session.Failed.Remove(group);
            session.Busy.Add(group);
            Run(()=>SearchGroup(session,group));
        }
        CheckParentAlbum(session);
    }

    private void CheckParentAlbum(SearchSession session)
    {
        var data=session.Data;
        if(_searchType!="Album" || !session.Current(this) || data.Api.Origin!=Endpoints.Existing ||
            data.Tracks==null || data.Albums==null || data.CheckedAlbumId!=0)return;
        var song=data.Tracks.Items.Where(t=>IsTrackAvailable(t) && t.AlbumId>0 &&
                SearchRank(t.Title,data.Term)==0).OrderByDescending(t=>t.Popularity).FirstOrDefault();
        if(song==null)return;
        data.CheckedAlbumId=song.AlbumId;
        if(data.Albums.Items.Any(m=>m.Id==song.AlbumId.ToString()))return;
        // At most one extra metadata request, only on the Album tab. An
        // unconfirmed parent never replaces or delays normal search hits.
        Run(async()=>
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            Mix? album;
            try{album=await data.Api.AlbumSummary(song.AlbumId,timeout.Token);}
            catch(Exception e) when(ArtistCatalog.Unavailable(e)){return;}
            if(!session.Current(this) || album==null || !IsTrackAvailable(song))return;
            data.ParentAlbum=album;
            if(_searchType=="Album")DrawSearch(session);
        },true);
    }

    private async Task SearchGroup(SearchSession session,string group)
    {
        var data=session.Data;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token=limit.Token;
        async Task Read<T>(SearchPage<T>? old,Func<int,Task<SearchPage<T>>> fetch,Action<SearchPage<T>> set)
        {
            // NextOffset counts raw catalogue entries, including hidden releases
            // and repeated IDs. Never derive it from the visible row count.
            var page=await fetch(old?.NextOffset??0);
            if(!session.Current(this))return;
            if(page.Items is List<Track> songs)ObserveCatalogTracks(songs);
            set(old==null?page:page with {Items=[..old.Items,..page.Items]});
        }

        try
        {
            switch(group)
            {
                case "Brani":
                    await Read(data.Tracks,offset=>data.Api.SearchTracksPage(data.Term,token,offset),p=>data.Tracks=p);
                    break;
                case "Artisti":
                    await Read(data.Artists,offset=>data.Api.SearchArtistsPage(data.Term,token,offset),p=>data.Artists=p);
                    break;
                case "Album":
                    await Read(data.Albums,offset=>data.Api.SearchListsPage(data.Term,true,token,offset),p=>data.Albums=p);
                    break;
                case "Playlist":
                    if(MixerApi.PublicPlaylistId(data.Term,out var id))
                    {
                        var direct=await data.Api.PublicPlaylist(id,token,metadataOnly:true);
                        if(session.Current(this))data.Playlists=new([direct],1,false,1);
                    }
                    else await Read(data.Playlists,offset=>data.Api.SearchListsPage(data.Term,false,token,offset),p=>data.Playlists=p);
                    break;
            }
        }
        catch(Exception ex) when(ArtistCatalog.Unavailable(ex))
        {
            if(session.Current(this))session.Failed.Add(group);
        }
        finally
        {
            session.Busy.Remove(group);
            if(group is "Brani" or "Album")CheckParentAlbum(session);
            if(session.Current(this) && !session.RedrawPending && SearchGroups().Contains(group))
            {
                session.RedrawPending=true;
                _=Dispatcher.InvokeAsync(()=>
                {
                    session.RedrawPending=false;
                    if(session.Current(this))DrawSearch(session);
                },System.Windows.Threading.DispatcherPriority.Background);
            }
        }
    }

    private static int SearchRank(string value,string term,CompareInfo? compare=null)
    {
        if(term.Length==0)return 0;
        compare??=Loc.Culture.CompareInfo;
        const CompareOptions flags=CompareOptions.IgnoreCase|CompareOptions.IgnoreNonSpace;
        if(compare.Compare(value,term,flags)==0)return 0;
        if(compare.IsPrefix(value,term,flags))
        {
            // A number is part of the title. "Veleno 69" is not a strong
            // prefix hit for "Veleno 6".
            if(char.IsDigit(term[^1]) && value.Length>term.Length && char.IsDigit(value[term.Length]))return 3;
            return 1;
        }
        return compare.IndexOf(value,term,flags)>=0?2:3;
    }

    private IEnumerable<LocalMatch> AvailableMatches(SearchSession session)
    {
        // A prior library snapshot may predate the current catalog availability
        // flags. Do not let it restore the same ID as a song or as an album.
        var hidden=session.Data.Tracks?.Items.Where(t=>!IsTrackAvailable(t)).Select(t=>t.Id).ToHashSet();
        return session.Local.Where(m=>hidden?.Contains(m.Song.Id)!=true && IsTrackAvailable(m.Song));
    }

    private List<Track> SearchSongs(SearchSession session)
    {
        var data=session.Data;
        if(data.Term.Length==0)
        {
            IEnumerable<Track> initial=!_api.CanSearchCatalog?Store.Tracks.Values:
                Store.History.Count>0?Store.History:_djMixTracks;
            return initial.Where(IsTrackAvailable).DistinctBy(t=>t.Id).Take(50000).ToList();
        }
        var remote=(data.Tracks?.Items??[]).Where(IsTrackAvailable)
            .Select(t=>new LocalMatch(t,SearchRank(t.Title,data.Term),false));
        return remote.Concat(AvailableMatches(session)).DistinctBy(m=>m.Song.Id)
            .OrderBy(m=>m.Rank).ThenByDescending(m=>m.Rank==0?m.Song.Popularity:0)
            .Select(m=>m.Song).ToList();
    }

    private List<SearchResult> SearchRows(SearchSession session,List<Track> songs)
    {
        var data=session.Data;
        string term=data.Term;
        bool blank=term.Length==0;
        IEnumerable<SearchResult> Albums()
        {
            var remote=data.Albums?.Items??[];
            if(data.ParentAlbum is {} parent && remote.All(m=>m.Id!=parent.Id))remote=[parent,..remote];
            var hidden=remote.Where(m=>m.SpatialOnly || m.Unavailable).Select(m=>m.Id).ToHashSet();
            var matches=blank?Store.Tracks.Values.Where(IsTrackAvailable):
                AvailableMatches(session).Where(m=>m.Album).Select(m=>m.Song);
            var local=LocalAlbums(matches).Where(m=>!hidden.Contains(m.Id));
            var all=remote.Where(m=>!m.SpatialOnly && !m.Unavailable).Concat(local).DistinctBy(m=>m.Id);
            return all.Select(m=>new SearchResult(Collection:m));
        }
        IEnumerable<SearchResult> Playlists()
        {
            var owned=AccountPlaylists().Where(m=>SearchRank(m.Title,term)<3);
            // Keep an account-owned copy editable, and preserve distinct public
            // playlists with the same title when their catalogue UUID differs.
            return owned.Concat((data.Playlists?.Items??[]).Where(m=>!m.SpatialOnly)).DistinctBy(m=>m.Id,StringComparer.OrdinalIgnoreCase)
                .Select(m=>new SearchResult(Collection:m));
        }
        IEnumerable<SearchResult> Artists()
        {
            if(data.Artists?.Items is {Count:>0} artists)
                return artists.DistinctBy(a=>a.Credit.Id).Select(a=>new SearchResult(Artist:a));
            return songs.SelectMany(t=>t.Artists().Where(a=>SearchRank(a.Name,term)<3)
                .Select(a=>new SearchResult(Artist:new(a,""),Seed:t)))
                .DistinctBy(r=>r.Artist!.Credit.Id>0?r.Artist.Credit.Id.ToString():r.Artist.Credit.Name,StringComparer.OrdinalIgnoreCase);
        }
        int Rank(SearchResult row)
        {
            int match=SearchRank(row.Title,term);
            if(row.IsAlbum && row.Collection?.Id==data.CheckedAlbumId.ToString())return Math.Min(match,1);
            if(match==3 && row.Title.Length>=3 && Loc.Culture.CompareInfo.IsPrefix(term,row.Title+" ",
                CompareOptions.IgnoreCase|CompareOptions.IgnoreNonSpace))return 2;
            // Preserve the provider's ranking among curated playlists containing the
            // same wording.
            if(row.Collection?.Kind==ListKind.PublicPlaylist && match==2)return 1;
            return match;
        }
        List<SearchResult> Ordered(IEnumerable<SearchResult> rows)=>rows.OrderBy(Rank).ToList();
        if(_searchType=="Album")return Ordered(Albums());
        if(_searchType=="Playlist")return Ordered(Playlists());
        if(_searchType=="Artisti")return Ordered(Artists());
        if(blank)return songs.Take(50).Select(t=>new SearchResult(Track:t)).ToList();

        // Preserve catalog order within each relevance band. Give an exact song
        // first place over same-name collections and keep the mix varied.
        var ranked=new List<(SearchResult Row,int Match,int Order)>();
        void Add(IEnumerable<SearchResult> group,int cap,int start,int stride)
        {
            int rank=start;
            foreach(var row in group.Take(cap))
            {
                ranked.Add((row,Rank(row),rank));
                rank+=stride;
            }
        }
        Add(songs.Select(t=>new SearchResult(Track:t)),12,0,3);
        Add(Ordered(Artists()),5,4,9);
        Add(Ordered(Albums()),6,5,7);
        Add(Ordered(Playlists()),7,7,5);
        return ranked.OrderBy(r=>r.Match).ThenBy(r=>r.Order).Select(r=>r.Row).ToList();
    }
}
