using System.Windows.Automation;
using System.Windows.Documents;

namespace RadioMixer.UI;

internal static class MetadataLinks
{
    internal static bool IsLink(object source) => source is Hyperlink or Run { Parent: Hyperlink };

    // TextBlock.Text can still be empty while inline content is attached to
    // a collapsed pane. Preserve the full label across that first layout.
    private static void SetHint(TextBlock label,string text)
    {
        label.ToolTip=text.Length==0?null:text;
        AutomationProperties.SetName(label,text);
    }

    private static Style? _linkStyle;
    private static Style LinkStyle=>_linkStyle??=Kit.StyleOf("MetadataLink");

    private static void Add(TextBlock label, string text, string hint, Action navigate, bool tabStop)
    {
        var link = new Hyperlink()
        {
            Style=LinkStyle, Foreground=label.Foreground, ToolTip=hint, Focusable=tabStop
        };
        AutomationProperties.SetName(link,hint);
        link.Click+=(_,e)=>{e.Handled=true; navigate();};
        label.Inlines.Add(link);
        // Attach the link first so its run inherits the actual label typography.
        link.Inlines.Add(new Run(text));
    }

    internal static void Title(TextBlock label, Track? song, string fallback, Action<Track> navigate)
    {
        label.Inlines.Clear();
        if(song is { Title.Length:>0 } && (song.Id>0 || song.IsLocal))
            Add(label,song.Title,Loc.F("ShowTrackLink",song.Title),()=>navigate(song),true);
        else label.Text=fallback;
        SetHint(label,song is { Title.Length:>0 } && (song.Id>0 || song.IsLocal)?song.Title:fallback);
    }

    internal static void Artists(TextBlock label, Track? song, string fallback, Action<ArtistCredit,Track> navigate, bool tabStop=true)
    {
        label.Inlines.Clear();
        if(song?.IsLocal==true)
        {
            label.Text=song.Artist.Length>0?song.Artist:Loc.T("LocalUnknownArtist");
            SetHint(label,label.Text);
            return;
        }
        if(song is { Id:>0, Artist.Length:>0 })
        {
            foreach(var artist in song.Artists())
            {
                if(label.Inlines.Count>0)label.Inlines.Add(new Run(", "));
                Add(label,artist.Name,Loc.F("ShowArtistLink",artist.Name),()=>navigate(artist,song),tabStop);
            }
        }
        else label.Text=fallback;
        SetHint(label,song is { Id:>0,Artist.Length:>0 }?song.Artist:fallback);
    }

    internal static void Album(TextBlock label, Track? song, string prefix, Action<Track> navigate, bool tabStop=true)
    {
        label.Inlines.Clear();
        if(prefix.Length>0)label.Inlines.Add(new Run(prefix));
        if(song is { Album.Length:>0 })
        {
            if(prefix.Length>0)label.Inlines.Add(new Run("  ·  "));
            if(song.AlbumId>0)Add(label,song.Album,Loc.T("OpenAlbum")+" · "+song.Album,()=>navigate(song),tabStop);
            else label.Inlines.Add(new Run(song.Album));
        }
        SetHint(label,song is {Album.Length:>0} ? (prefix.Length>0?prefix+"  ·  ":"")+song.Album : prefix);
    }
}
