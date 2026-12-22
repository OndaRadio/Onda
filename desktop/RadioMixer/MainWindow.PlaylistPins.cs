using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Use the owning profile and the linked account, never the displayed title.
    private string? PlaylistPinKey(Mix mix)
    {
        if(string.IsNullOrWhiteSpace(mix.Id) || mix.Id is "DJ_MIXER" or "favorites" or SpotifyFavoritesId)
            return null;
        string profile=AccountKey(_api);
        if(_api.SignedIn && profile.Length==0)return null;
        return mix.Kind switch
        {
            ListKind.SpotifyPlaylist when GoogleReady && SpotifyAccountKey() is {Length:>0} spotify =>
                $"spotify:{profile}:{spotify}:{mix.Id}",
            ListKind.Personal when TidalLinked && AccountKey(_tidal) is {Length:>0} tidal =>
                $"tidal:{profile}:{tidal}:{mix.Id.ToLowerInvariant()}",
            ListKind.Personal when !TidalLinked && !SpotifyLinked && _api.Personal && profile.Length>0 =>
                $"personal:{profile}:{mix.Id.ToLowerInvariant()}",
            ListKind.Mixer when (!TidalLinked && !SpotifyLinked || AppleMusicSourceOf(mix.Id)!=null) && profile.Length>0 =>
                $"onda:{profile}:{mix.Id}",
            _=>null
        };
    }

    // Membership is checked on menu open and again on commit. Sorting a long
    // library only needs a dictionary lookup for each row.
    private string? PinnablePlaylistKey(Mix mix)
    {
        if(_shutting || PlaylistPinKey(mix) is not {} key)return null;
        bool member=TidalLinked || SpotifyLinked
            ? LibraryVersion(mix)?.Kind==mix.Kind
            : MixerSidebarLibrary().Any(item=>SamePlaylist(item,mix));
        return member?key:null;
    }

    private bool CanPinPlaylist(Mix mix)=>PinnablePlaylistKey(mix)!=null;

    private int PlaylistPinOrder(Mix mix)=>Store.Prefs.PlaylistPins.Count>0 &&
        PlaylistPinKey(mix) is {} key && Store.Prefs.PlaylistPins.TryGetValue(key,out int rank)
        ? Math.Clamp(rank,0,int.MaxValue-1) : int.MaxValue;

    private bool IsPlaylistPinned(Mix mix)=>Store.Prefs.PlaylistPins.Count>0 &&
        PlaylistPinKey(mix) is {} key && Store.Prefs.PlaylistPins.ContainsKey(key);

    private (int Group,int Rank) SidebarPlaylistPosition(Mix mix)
    {
        if(mix.Kind is ListKind.Favorites or ListKind.SpotifyFavorites)return (0,0);
        var prefs=Store.Prefs;
        if((prefs.PlaylistPins.Count>0 || prefs.SidebarPlaylistOrder.Count>0) && PlaylistPinKey(mix) is {} key)
        {
            if(prefs.PlaylistPins.TryGetValue(key,out int pin))return (1,Math.Clamp(pin,0,int.MaxValue-1));
            if(prefs.SidebarPlaylistOrder.TryGetValue(key,out int rank))return (2,Math.Clamp(rank,0,int.MaxValue-1));
        }
        // LINQ's stable sort preserves provider order until the first move.
        return (2,int.MaxValue);
    }

    // Both views already enumerate library members. Revalidate on click so
    // drawing many rows never scans the entire library for each button.
    private Button? PlaylistPinButton(Func<Mix> playlist,string automationId,double size,double box)
    {
        if(PlaylistPinKey(playlist()) is not {} key)return null;
        var owner=(_profileRevision,_tidalRevision,_spotifyRevision);
        var button=IconButton("pin","",null,size,box);
        AutomationProperties.SetAutomationId(button,automationId);
        button.Click+=(_,e)=>
        {
            e.Handled=true;
            if(!button.IsLoaded || owner!=(_profileRevision,_tidalRevision,_spotifyRevision))return;
            var current=playlist();
            if(key==PlaylistPinKey(current))TogglePlaylistPin(current);
        };
        return button;
    }

    private static void UpdatePlaylistPinButton(Button button,string title,bool pinned)
    {
        ((TextBlock)button.Content).Foreground=BrushFor(pinned?"Signal":"#868686");
        button.Tip(Loc.T(pinned?"UnpinPlaylist":"PinPlaylist"));
        AutomationProperties.SetHelpText(button,title);
        AutomationProperties.SetItemStatus(button,Loc.T(pinned?"On":"Off"));
    }

    private void TogglePlaylistPin(Mix mix)
    {
        if(PinnablePlaylistKey(mix) is not {} key)return;
        var rawPrevious=Store.Prefs.PlaylistPins;
        bool pin=!rawPrevious.ContainsKey(key);
        var previous=Workspace.SanitizePlaylistOrder(rawPrevious);
        var updated=new Dictionary<string,int>(StringComparer.Ordinal);
        if(pin)updated.Add(key,0);
        foreach(var entry in previous.OrderBy(pair=>pair.Value))
            if(entry.Key!=key)updated.Add(entry.Key,updated.Count);
        var preserve=pin?new HashSet<string>(StringComparer.Ordinal){key}:null;
        SavePlaylistOrder(updated,pins:true,revealTop:pin,preserveKeys:preserve);
    }

    private void ReorderSidebarPlaylists(Mix source,Mix destination,bool after,string? fromFolder,string? toFolder)
    {
        if(PinnablePlaylistKey(source) is not {} from || PinnablePlaylistKey(destination) is not {} to ||
            from==to || IsPlaylistPinned(source)!=IsPlaylistPinned(destination))return;

        bool pinned=IsPlaylistPinned(source);
        List<PlaylistFolder>? folders=null;
        string? folderOwner=null;
        PlaylistFolder? oldFolderObj=null;
        PlaylistFolder? newFolderObj=null;
        if(fromFolder!=toFolder)
        {
            if(pinned || PlaylistFolderOwner() is not {} owner ||
               toFolder!=null && CurrentPlaylistFolder(toFolder)==null)return;
            folderOwner=owner;
            oldFolderObj=fromFolder!=null ? CurrentPlaylistFolder(fromFolder) : null;
            newFolderObj=toFolder!=null ? CurrentPlaylistFolder(toFolder) : null;
            folders=PlaylistFolder.Move(Store.Prefs.PlaylistFolders,owner,new HashSet<string>{from},toFolder);
        }
        var previous=pinned?Store.Prefs.PlaylistPins:Store.Prefs.SidebarPlaylistOrder;
        var updated=Workspace.SanitizePlaylistOrder(previous);
        var activeKeys=new HashSet<string>(StringComparer.Ordinal);
        // Record the original slots even for rows hidden by a filter or pin.
        // Unpinning can then return a playlist to its regular position.
        if(!pinned)
        {
            foreach(var mix in SidebarPlaylists())
            {
                if(PlaylistPinKey(mix) is {} key && Workspace.IsValidPlaylistOrderKey(key))
                {
                    activeKeys.Add(key);
                    updated.TryAdd(key,updated.Count);
                }
            }
        }
        else
        {
            foreach(var key in _railItems.Select(PlaylistPinKey).OfType<string>())
            {
                if(Store.Prefs.PlaylistPins.ContainsKey(key) && Workspace.IsValidPlaylistOrderKey(key))
                {
                    activeKeys.Add(key);
                    updated.TryAdd(key,updated.Count);
                }
            }
        }

        // Permute just the destination group's visible slots plus the source.
        // Other folders, filtered-out playlists and other accounts stay put.
        var keys=_railRows.Where(row=>row.Folder?.Id==toFolder)
            .Select(row=>row.Playlist).OfType<Mix>().Select(PlaylistPinKey).OfType<string>()
            .Where(key=>key!=from && Store.Prefs.PlaylistPins.ContainsKey(key)==pinned).ToList();
        int target=keys.IndexOf(to);
        if(target<0 || !updated.ContainsKey(from) || keys.Any(key=>!updated.ContainsKey(key)))return;
        keys.Insert(target+(after?1:0),from);
        var slots=keys.Select(key=>updated[key]).Order().ToArray();
        for(int i=0;i<keys.Count;i++)updated[keys[i]]=slots[i];
        if(SavePlaylistOrder(updated,pinned,preserveKeys:activeKeys,folders:folders) && fromFolder!=toFolder && folderOwner!=null)
            PushFolderMembershipChange(folderOwner,fromFolder,oldFolderObj?.Source,toFolder,newFolderObj?.Source,[from]);
    }

    private bool SavePlaylistOrder(Dictionary<string,int> updated,bool pins,bool revealTop=false,
        IReadOnlySet<string>? preserveKeys=null,List<PlaylistFolder>? folders=null)
    {
        var clean=Workspace.SanitizePlaylistOrder(updated,preserveKeys);
        if(!SaveSidebarPreferences(folders,pins?clean:null,pins?null:clean))return false;
        if(revealTop)RailScroll.ScrollToTop();
        if(_page==Page.Library)LibraryPage();
        return true;
    }
}
