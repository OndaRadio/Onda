using System.Globalization;
using System.Windows.Automation;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    // Per-list presentation only. Never sort the saved Mix or the live queue.
    private enum TrackField { Original, Title, Artist, Album, DateAdded, Quality, Duration }

    private readonly record struct TrackOrder(TrackField By,bool Descending)
    {
        public TrackOrder Next(TrackField field)
        {
            if(field==TrackField.Original)return default;
            bool reversed=field is TrackField.DateAdded or TrackField.Quality;
            if(field!=By)return new(field,reversed);
            return Descending==reversed ? new(field,!reversed) : default;
        }

        // A queue can keep the culture in effect when Play was pressed, even
        // if the user switches the display language as more pages arrive.
        private IComparer<Track> GetComparer(CultureInfo? culture,bool localFiles=false)
        {
            var text=StringComparer.Create(culture??Loc.Culture,true);
            var descending=Descending;
            // Reverse only the known values. Unavailable metadata stays last
            // and ties (including repeated tracks) retain playlist order.
            IComparer<Track> ByKey<T>(Func<Track,T> key,IComparer<T>? comparer=null)
            {
                comparer??=Comparer<T>.Default;
                return Comparer<Track>.Create((a,b)=>
                {
                    var left=key(a);
                    var right=key(b);
                    if(left is null)return right is null?0:1;
                    if(right is null)return -1;
                    return descending?comparer.Compare(right,left):comparer.Compare(left,right);
                });
            }
            static string? Name(string? value)=>string.IsNullOrWhiteSpace(value)?null:value.Trim();
            static int? QualityLevel(Track song)=>song.Quality switch
            {
                "HI_RES_LOSSLESS" or "HIRES_LOSSLESS" or "HI_RES"=>4,
                "LOSSLESS"=>3,"HIGH"=>2,"LOW"=>1,_=>null
            };
            return By switch
            {
                TrackField.Artist=>ByKey(t=>Name(t.Artist),text),
                TrackField.Album=>ByKey(t=>Name(t.Album),text),
                TrackField.DateAdded=>ByKey(t=>t.AddedAt),
                TrackField.Duration=>ByKey<int?>(t=>t.Seconds>0?t.Seconds:null),
                TrackField.Quality when localFiles=>ByKey(t=>Name(t.Quality),text),
                TrackField.Quality=>ByKey(QualityLevel),
                _=>ByKey(t=>Name(t.Title),text)
            };
        }

        public IReadOnlyList<Track> Apply(IReadOnlyList<Track> source,CultureInfo? culture=null)
        {
            if(By==TrackField.Original || source.Count<2)return source;
            return source.Order(GetComparer(culture,source[0].IsLocal)).ToList();
        }

        // Only sort the new page. Earlier occurrences win ties just as they
        // would in one stable sort of the complete, unfiltered playlist.
        public List<Track> Merge(IReadOnlyList<Track> sorted,IReadOnlyList<Track> incoming,CultureInfo? culture=null)
        {
            if(By==TrackField.Original || incoming.Count==0)return [..sorted,..incoming];
            var comparer=GetComparer(culture);
            var page=incoming.Order(comparer).ToArray();
            if(sorted.Count==0 || comparer.Compare(sorted[^1],page[0])<=0)return [..sorted,..page];
            var result=new List<Track>(sorted.Count+page.Length);
            int i=0;
            foreach(var next in page)
            {
                // In a 50k-track list a binary search costs at most 16
                // comparisons. Avoid comparing every title on each small page.
                if(sorted.Count>16L*page.Length)
                {
                    int low=i,high=sorted.Count;
                    while(low<high)
                    {
                        int mid=low+(high-low)/2;
                        if(comparer.Compare(sorted[mid],next)<=0)low=mid+1;
                        else high=mid;
                    }
                    while(i<low)result.Add(sorted[i++]);
                }
                else while(i<sorted.Count && comparer.Compare(sorted[i],next)<=0)result.Add(sorted[i++]);
                result.Add(next);
            }
            while(i<sorted.Count)result.Add(sorted[i++]);
            return result;
        }
    }

    private readonly Dictionary<(ListKind Kind,string Id),TrackOrder> _trackOrders=[];
    private readonly HashSet<(ListKind Kind,string Id)> _dateReads=[];
    private (int Profile,int Tidal) _trackOrderOwner;
    private TrackField? _keyboardSortTarget;

    private void CheckListOwner()
    {
        var owner=(_profileRevision,_tidalRevision);
        if(owner==_trackOrderOwner)return;
        _trackOrders.Clear();
        _dateReads.Clear();
        _trackOrderOwner=owner;
    }

    private TrackColumns TrackHeader(bool showDate,TrackOrder order,Action<TrackOrder>? sort)
    {
        const string headerInk="#999999";
        var header=new TrackColumns { ShowDate=showDate };
        TextBlock? dateLabel=null,durationLabel=null;
        var clock=Icon("clock",15,headerInk);
        FrameworkElement Cell(TrackField field)
        {
            bool index=field==TrackField.Original;
            bool active=!index && field==order.By;
            var label=index?Loc.T("OriginalOrder"):Loc.T(field.ToString());
            var caption=Text(index?"#":label.ToUpper(Loc.Culture),12,headerInk,650);
            FrameworkElement content=caption;
            if(field==TrackField.DateAdded)dateLabel=caption;
            if(field==TrackField.Duration)
            {
                durationLabel=caption;
                content=H(caption,clock);
            }
            if(sort==null)
            {
                content.HorizontalAlignment=index?HorizontalAlignment.Center:HorizontalAlignment.Left;
                if(field is TrackField.DateAdded or TrackField.Duration)content.Tip(label);
                return content;
            }
            var next=order.Next(field);
            var tip=index?label:label+" · "+Loc.T(next.By==TrackField.Original?"OriginalOrder":
                next.Descending?"Descending":"Ascending");
            if(active)content=H(content,Icon(order.Descending?"chevron-down":"chevron-up",12,"Signal").Spaced(3));
            var button=ButtonOf(content,null,tip,"Plain");
            // Sorting rebuilds the table. Let a keyboard user press Enter
            // again on the same heading to reverse or clear the sort.
            button.Click+=(_,_)=>
            {
                _keyboardSortTarget=button.IsKeyboardFocused && GetKeyboardCues(button)?field:null;
                try{sort(next);}
                finally{_keyboardSortTarget=null;}
            };
            if(_keyboardSortTarget==field)
            {
                void RestoreFocus(object sender,RoutedEventArgs e)
                {
                    button.Loaded-=RestoreFocus;
                    if(IsActive && button.IsVisible && button.IsEnabled && GetKeyboardCues(button))button.Focus();
                }
                button.Loaded+=RestoreFocus;
            }
            button.HorizontalAlignment=index?HorizontalAlignment.Center:HorizontalAlignment.Left;
            button.Padding=new Thickness(0);
            button.Height=32;
            if(index)button.Width=34;
            else button.MinWidth=32;
            button.HorizontalContentAlignment=index?HorizontalAlignment.Center:HorizontalAlignment.Left;
            AutomationProperties.SetAutomationId(button,"Sort"+field);
            AutomationProperties.SetName(button,label);
            AutomationProperties.SetHelpText(button,tip);
            if(active)AutomationProperties.SetItemStatus(button,Loc.T(order.Descending?"Descending":"Ascending"));
            return button;
        }

        Cell(TrackField.Original).Put(header);
        var title=Cell(TrackField.Title).Put(header,1,0,2);
        var separator=Card(null,1.5,headerInk).SizeTo(3,3).Put(header,1,0,2);
        separator.HorizontalAlignment=HorizontalAlignment.Left;
        separator.VerticalAlignment=VerticalAlignment.Center;
        separator.IsHitTestVisible=false;
        var artist=Cell(TrackField.Artist).Put(header,3);
        var album=Cell(TrackField.Album).Put(header,4);
        if(showDate)Cell(TrackField.DateAdded).Put(header,5);
        var quality=Cell(TrackField.Quality).Put(header,6);
        Cell(TrackField.Duration).Put(header,7);
        // Keep both buttons usable when the credits stack, allowing the
        // translated title and its sort indicator to determine the gap.
        void PlaceArtist()
        {
            separator.Spaced(title.ActualWidth+7);
            artist.Spaced(header.Stacked?title.ActualWidth+17:0);
        }
        void Fit()
        {
            separator.Visibility=header.Stacked?Visibility.Visible:Visibility.Collapsed;
            Grid.SetColumn(artist,header.Stacked?1:3);
            Grid.SetColumnSpan(artist,header.Stacked?2:1);
            PlaceArtist();
            album.Visibility=header.AlbumVisible?Visibility.Visible:Visibility.Collapsed;
            quality.Visibility=header.QualityVisible?Visibility.Visible:Visibility.Collapsed;
            if(dateLabel!=null)dateLabel.Text=Loc.T(header.Narrow?"DateAddedShort":"DateAdded").ToUpper(Loc.Culture);
            durationLabel!.Visibility=header.Narrow?Visibility.Collapsed:Visibility.Visible;
            clock.Visibility=header.Narrow?Visibility.Visible:Visibility.Collapsed;
        }
        title.SizeChanged+=(_,_)=>PlaceArtist();
        header.DensityChanged+=Fit;
        Fit();
        return header;
    }

    private static string PlaylistTime(IEnumerable<Track> songs)
    {
        long seconds=0;
        bool partial=false;
        foreach(var song in songs)
        {
            if(song.Seconds>0)seconds+=song.Seconds;
            else partial=true;
        }
        return PlaylistTimeTotal(seconds,partial);
    }

    private static string PlaylistTimeTotal(long seconds,bool partial=false)
        =>seconds<=0?"":(partial?"≥ ":"")+Loc.Duration(seconds);

    private static Button PlaylistPill(string caption,Action action,string symbol,bool primary=false)
    {
        var ink=primary?"#111214":"Text";
        var icon=symbol=="play"?PlayIcon(false,13,ink):Icon(symbol,16,ink);
        var content=H(icon.Spaced(0,0,9),Text(caption,13,ink,650));
        var button=ButtonOf(content,action,null,"Round");
        button.Background=BrushFor(primary?"Text":"Input");
        button.Height=38;
        button.Padding=new Thickness(18,0,18,0);
        button.VerticalAlignment=VerticalAlignment.Center;
        AutomationProperties.SetName(button,caption);
        return button;
    }
}
