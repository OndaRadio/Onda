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
        public int[] TrackBatchEnds=[],AlbumBatchEnds=[],ArtistBatchEnds=[],PlaylistBatchEnds=[];
        public bool TracksFull,AlbumsFull,ArtistsFull,PlaylistsFull;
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
        public bool FullInitial(string group)=>group switch {
            "Brani"=>TracksFull,"Album"=>AlbumsFull,"Artisti"=>ArtistsFull,_=>PlaylistsFull};
        public void MarkFullInitial(string group)
        {
            switch(group)
            {
                case "Brani": TracksFull=true; break;
                case "Album": AlbumsFull=true; break;
                case "Artisti": ArtistsFull=true; break;
                default: PlaylistsFull=true; break;
            }
        }
        public static int[] AppendEnd(int[] ends,int totalCount)=>
            totalCount>0 && (ends.Length==0 || ends[^1]<totalCount) ? [..ends,totalCount] : ends;
    }

    private readonly record struct LocalMatch(Track Song,int Rank,bool Album);

    private sealed class SearchSession(SearchCatalog data,CancellationToken token)
    {
        public SearchCatalog Data=>data;
        public CancellationToken Token=>token;
        public readonly HashSet<string> Busy=[],Failed=[];
        public List<LocalMatch> Local=[];
        public bool Preparing=true,RedrawPending;
        public string? RenderedType;
        public ListBox? RenderedList;
        public Grid? FooterHost;
        public readonly HashSet<string> RenderedRowIds=new(StringComparer.Ordinal);
        public readonly HashSet<long> RenderedTrackIds=[];
        public readonly Dictionary<string,int> AutoFillCount=new(StringComparer.Ordinal);
        public readonly Dictionary<string,int> EmptyBatches=new(StringComparer.Ordinal);
        public int RenderGeneration;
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
        if(rows is 0 or >1000)return;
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

    private int VisibleCountForGroup(SearchSession session,string group) => group switch
    {
        "Brani" => session.Data.Tracks?.Items.Count(IsTrackAvailable) ?? 0,
        "Album" => session.Data.Albums?.Items.Count(m=>!m.SpatialOnly && !m.Unavailable) ?? 0,
        "Playlist" => session.Data.Playlists?.Items.Count(m=>!m.SpatialOnly) ?? 0,
        "Artisti" => session.Data.Artists?.Items.Count ?? 0,
        _ => 0
    };

    private void RequestSearch(SearchSession session,bool retry=false,bool more=false)
    {
        if(!session.Current(this) || session.Preparing || session.Data.Term.Length<2 || !CanSearchOnline)return;
        string primary=PrimaryGroup();
        foreach(string group in SearchGroups())
        {
            if(group!="Playlist" && MixerApi.PublicPlaylistId(session.Data.Term,out _))continue;
            if(session.Busy.Contains(group))continue;
            if(more && group!=primary)continue;
            if(retry && !session.Failed.Contains(group))continue;
            bool loaded=session.Data.Loaded(group);
            bool topUp=!retry && !more && group==primary && loaded && !session.Data.FullInitial(group) &&
                session.Data.More(group) && !session.Failed.Contains(group);
            if(!retry && !more && !topUp && (loaded || session.Failed.Contains(group)))continue;
            if(more && !session.Data.More(group))continue;

            bool append=more || topUp || (retry && loaded && session.Data.More(group));
            int target;
            int maxPages;
            if(group==primary)
            {
                if(topUp)
                {
                    int visible=VisibleCountForGroup(session,group);
                    target=Math.Max(MixerApi.SearchPageSize,MixerApi.SearchBatchTarget-visible);
                    maxPages=4;
                }
                else
                {
                    target=MixerApi.SearchBatchTarget;
                    maxPages=4;
                }
            }
            else
            {
                // Keep secondary groups fast on Top/Album (1 HTTP page), then top up
                // smoothly to a full 48-item batch when that tab becomes active.
                target=MixerApi.SearchPageSize;
                maxPages=1;
            }
            session.Failed.Remove(group);
            session.Busy.Add(group);
            if(append)UpdateSearchFooter(session);
            Run(()=>SearchGroup(session,group,append,target,maxPages));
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

    private async Task SearchGroup(SearchSession session,string group,bool append,int targetCount,int maxPages)
    {
        var data=session.Data;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(maxPages>1?16:10));
        var token=limit.Token;
        var hardCancel=session.Token;
        async Task Read<T>(SearchPage<T>? old,Func<int,Task<SearchPage<T>>> fetch,Action<SearchPage<T>> set,Action<int> recordBatch)
        {
            // NextOffset counts raw catalogue entries, including hidden releases
            // and repeated IDs. Never derive it from the visible row count.
            var page=await fetch(old?.NextOffset??0);
            if(!session.Current(this))return;
            if(page.Items is List<Track> songs)ObserveCatalogTracks(songs);
            var merged=old==null?page:page with {Items=[..old.Items,..page.Items]};
            set(merged);
            recordBatch(merged.Items.Count);
            if(targetCount>=MixerApi.SearchBatchTarget || !merged.HasMore || maxPages>1)
                data.MarkFullInitial(group);
        }

        try
        {
            switch(group)
            {
                case "Brani":
                {
                    var seen=data.Tracks?.Items.Select(t=>t.Id).ToHashSet();
                    await Read(data.Tracks,
                        offset=>data.Api.SearchTracksBatch(data.Term,token,offset,targetCount,
                            static t=>!t.SpatialOnly && !t.Unavailable,seen,hardCancel,maxPages),
                        p=>data.Tracks=p,
                        n=>data.TrackBatchEnds=SearchCatalog.AppendEnd(data.TrackBatchEnds,n));
                    break;
                }
                case "Artisti":
                {
                    var seen=data.Artists?.Items.Select(a=>a.Credit.Id).ToHashSet();
                    await Read(data.Artists,
                        offset=>data.Api.SearchArtistsBatch(data.Term,token,offset,targetCount,
                            null,seen,hardCancel,maxPages),
                        p=>data.Artists=p,
                        n=>data.ArtistBatchEnds=SearchCatalog.AppendEnd(data.ArtistBatchEnds,n));
                    break;
                }
                case "Album":
                {
                    var seen=data.Albums?.Items.Select(m=>m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    await Read(data.Albums,
                        offset=>data.Api.SearchListsBatch(data.Term,true,token,offset,targetCount,
                            static m=>!m.SpatialOnly && !m.Unavailable,seen,hardCancel,maxPages),
                        p=>data.Albums=p,
                        n=>data.AlbumBatchEnds=SearchCatalog.AppendEnd(data.AlbumBatchEnds,n));
                    break;
                }
                case "Playlist":
                    if(MixerApi.PublicPlaylistId(data.Term,out var id))
                    {
                        var direct=await data.Api.PublicPlaylist(id,token,metadataOnly:true);
                        if(session.Current(this))
                        {
                            data.Playlists=new([direct],1,false,1);
                            data.PlaylistBatchEnds=SearchCatalog.AppendEnd(data.PlaylistBatchEnds,1);
                            data.MarkFullInitial(group);
                        }
                    }
                    else
                    {
                        var seen=data.Playlists?.Items.Select(m=>m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        await Read(data.Playlists,
                            offset=>data.Api.SearchListsBatch(data.Term,false,token,offset,targetCount,
                                static m=>!m.SpatialOnly,seen,hardCancel,maxPages),
                            p=>data.Playlists=p,
                            n=>data.PlaylistBatchEnds=SearchCatalog.AppendEnd(data.PlaylistBatchEnds,n));
                    }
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
            if(session.Current(this) && SearchGroups().Contains(group))
            {
                bool inPlace=append && group==PrimaryGroup() &&
                    session.RenderedType==_searchType && session.RenderedList!=null &&
                    ReferenceEquals(session.RenderedList,SearchList());
                if(inPlace)
                {
                    _=Dispatcher.InvokeAsync(()=>
                    {
                        if(session.Current(this))AppendSearchResults(session,group);
                    },System.Windows.Threading.DispatcherPriority.Background);
                }
                else if(!session.RedrawPending)
                {
                    int redrawVersion=session.RenderGeneration;
                    session.RedrawPending=true;
                    _=Dispatcher.InvokeAsync(()=>
                    {
                        session.RedrawPending=false;
                        if(session.Current(this) && redrawVersion==session.RenderGeneration)DrawSearch(session);
                    },System.Windows.Threading.DispatcherPriority.Background);
                }
            }
        }
    }

    private static int BatchOf(int index,int[] ends)
    {
        for(int i=0;i<ends.Length;i++)
            if(index<ends[i])return i;
        return ends.Length;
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
        var raw=data.Tracks?.Items??[];
        var ends=data.TrackBatchEnds;
        var seen=new HashSet<long>();
        var list=new List<(Track Song,int Batch,int Rank)>(raw.Count+session.Local.Count);
        for(int i=0;i<raw.Count;i++)
        {
            var t=raw[i];
            if(!IsTrackAvailable(t) || !seen.Add(t.Id))continue;
            list.Add((t,BatchOf(i,ends),SearchRank(t.Title,data.Term)));
        }
        foreach(var local in AvailableMatches(session))
        {
            if(!seen.Add(local.Song.Id))continue;
            list.Add((local.Song,0,local.Rank));
        }
        return list
            .OrderBy(m=>m.Batch)
            .ThenBy(m=>m.Rank)
            .ThenByDescending(m=>m.Rank==0?m.Song.Popularity:0)
            .Select(m=>m.Song)
            .ToList();
    }

    private List<SearchResult> SearchRows(SearchSession session,List<Track> songs)
    {
        var data=session.Data;
        string term=data.Term;
        bool blank=term.Length==0;
        List<(SearchResult Row,int Batch)> Albums()
        {
            var remote=data.Albums?.Items??[];
            var ends=data.AlbumBatchEnds;
            var hidden=remote.Where(m=>m.SpatialOnly || m.Unavailable).Select(m=>m.Id).ToHashSet(StringComparer.Ordinal);
            var seen=new HashSet<string>(StringComparer.Ordinal);
            var list=new List<(SearchResult,int)>(remote.Count+4);
            if(data.ParentAlbum is {} parent && !parent.SpatialOnly && !parent.Unavailable && seen.Add(parent.Id))
                list.Add((new SearchResult(Collection:parent),0));
            for(int i=0;i<remote.Count;i++)
            {
                var m=remote[i];
                if(m.SpatialOnly || m.Unavailable || !seen.Add(m.Id))continue;
                list.Add((new SearchResult(Collection:m),BatchOf(i,ends)));
            }
            var matches=blank?Store.Tracks.Values.Where(IsTrackAvailable):
                AvailableMatches(session).Where(m=>m.Album).Select(m=>m.Song);
            foreach(var m in LocalAlbums(matches))
            {
                if(hidden.Contains(m.Id) || !seen.Add(m.Id))continue;
                list.Add((new SearchResult(Collection:m),0));
            }
            return list;
        }
        List<(SearchResult Row,int Batch)> Playlists()
        {
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list=new List<(SearchResult,int)>();
            foreach(var m in AccountPlaylists().Where(m=>SearchRank(m.Title,term)<3))
                if(seen.Add(m.Id))list.Add((new SearchResult(Collection:m),0));
            var remote=data.Playlists?.Items??[];
            var ends=data.PlaylistBatchEnds;
            for(int i=0;i<remote.Count;i++)
            {
                var m=remote[i];
                if(m.SpatialOnly || !seen.Add(m.Id))continue;
                list.Add((new SearchResult(Collection:m),BatchOf(i,ends)));
            }
            return list;
        }
        List<(SearchResult Row,int Batch)> Artists()
        {
            if(data.Artists?.Items is {Count:>0} artists)
            {
                var ends=data.ArtistBatchEnds;
                var seen=new HashSet<long>();
                var list=new List<(SearchResult,int)>(artists.Count);
                for(int i=0;i<artists.Count;i++)
                {
                    var a=artists[i];
                    if(!seen.Add(a.Credit.Id))continue;
                    list.Add((new SearchResult(Artist:a),BatchOf(i,ends)));
                }
                return list;
            }
            var seenKeys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var derived=new List<(SearchResult,int)>();
            foreach(var t in songs)
            {
                foreach(var a in t.Artists().Where(a=>SearchRank(a.Name,term)<3))
                {
                    string key=a.Id>0?a.Id.ToString():a.Name;
                    if(seenKeys.Add(key))derived.Add((new SearchResult(Artist:new(a,""),Seed:t),0));
                }
            }
            return derived;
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
        List<SearchResult> Ordered(IEnumerable<(SearchResult Row,int Batch)> rows)=>
            rows.OrderBy(r=>r.Batch).ThenBy(r=>Rank(r.Row)).Select(r=>r.Row).ToList();
        if(_searchType=="Album")return Ordered(Albums());
        if(_searchType=="Playlist")return Ordered(Playlists());
        if(_searchType=="Artisti")return Ordered(Artists());
        if(blank)return songs.Take(100).Select(t=>new SearchResult(Track:t)).ToList();

        // Preserve catalog order within each relevance band. Give an exact song
        // first place over same-name collections and keep the mix varied.
        var ranked=new List<(SearchResult Row,int Match,int Order)>();
        var included=new HashSet<string>(StringComparer.Ordinal);
        void Add(IEnumerable<SearchResult> group,int cap,int start,int stride)
        {
            int rank=start;
            foreach(var row in group.Take(cap))
            {
                if(!included.Add(row.Id))continue;
                ranked.Add((row,Rank(row),rank));
                rank+=stride;
            }
        }
        var songRows=songs.Select(t=>new SearchResult(Track:t)).ToList();
        Add(songRows,24,0,3);
        Add(Ordered(Artists()),8,4,9);
        Add(Ordered(Albums()),10,5,7);
        Add(Ordered(Playlists()),10,7,5);
        var result=ranked.OrderBy(r=>r.Match).ThenBy(r=>r.Order).Select(r=>r.Row).ToList();
        foreach(var row in songRows)
            if(included.Add(row.Id))result.Add(row);
        return result;
    }
}
