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
            ListKind.Mixer when !TidalLinked && !SpotifyLinked && profile.Length>0 =>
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
        ? rank : int.MaxValue;

    private bool IsPlaylistPinned(Mix mix)=>PlaylistPinOrder(mix)!=int.MaxValue;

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
        var previous=Store.Prefs.PlaylistPins;
        bool pin=!previous.ContainsKey(key);
        var updated=new Dictionary<string,int>(StringComparer.Ordinal);
        if(pin)updated.Add(key,0);
        foreach(var entry in previous.OrderBy(pair=>pair.Value))
            if(entry.Key!=key)updated.Add(entry.Key,updated.Count);

        // A queued preferences write must not replace the new order with an
        // older snapshot. Leave the prior order intact if persistence fails.
        try
        {
            lock(_prefsPersistGate)
            {
                Store.Prefs.PlaylistPins=updated;
                Store.SavePreferences();
                _prefsSaveGen++;
            }
        }
        catch(Exception ex)
        {
            Store.Prefs.PlaylistPins=previous;
            Notify(Friendly.Error(ex));
            return;
        }

        if(pin)RailScroll.ScrollToTop();
        RefreshSidebar();
        if(_page==Page.Library)LibraryPage();
    }
}
