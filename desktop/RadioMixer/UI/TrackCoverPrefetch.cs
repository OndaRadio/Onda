using System.Windows.Threading;

namespace RadioMixer.UI;

/// Prefetch images near a fixed-height track viewport without creating more TrackRows.
internal sealed class TrackCoverPrefetch
{
    private readonly ListBox _list;
    private readonly DispatcherTimer _settled=new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(125)};
    private CancellationTokenSource? _work;
    private ScrollViewer? _view;
    private bool _up;
    private int _first=-1, _end;

    internal TrackCoverPrefetch(ListBox list)
    {
        _list=list;
        _settled.Tick+=Warm;
        list.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler(Scrolled));
        list.Unloaded+=(_,_)=>{Stop();_view=null;};
        list.IsVisibleChanged+=(_,_)=>Schedule();
        list.Loaded+=(_,_)=>
        {
            _view=list.Template?.FindName("PART_ScrollViewer",list) as ScrollViewer;
            Schedule();
        };
    }

    private void Scrolled(object sender,ScrollChangedEventArgs e)
    {
        if(e.OriginalSource!=_view)return;
        if(e.VerticalChange!=0)_up=e.VerticalChange<0;
        Schedule();
    }

    private void Stop()
    {
        _settled.Stop();
        _first=-1;
        var old=_work;
        _work=null;
        old?.Cancel();
    }

    private void Schedule()
    {
        int count=_list.Items.Count;
        if(!_list.IsVisible || _view is not {ViewportHeight:>0,ScrollableHeight:>0} view || count<2)
        {Stop();return;}
        double row=view.ExtentHeight/count;
        if(!double.IsFinite(row) || row<=0){Stop();return;}
        int first=Math.Clamp((int)(view.VerticalOffset/row),0,count-1);
        int end=Math.Clamp((int)Math.Ceiling((view.VerticalOffset+view.ViewportHeight)/row),first+1,count);
        if(first==_first && end==_end)return;
        Stop();
        _first=first;
        _end=end;
        _settled.Start();
    }

    private async void Warm(object? sender,EventArgs e)
    {
        CancellationTokenSource? request=null;
        try
        {
            _settled.Stop();
            if(_first<0 || !_list.IsVisible || _view==null)return;
            // A page ahead and half a page behind, independent of playlist length.
            int span=Math.Clamp(_end-_first,4,24);
            var ids=new List<string>();
            void Queue(int index)
            {
                if(index>=0 && index<_list.Items.Count && _list.Items[index] is TrackItem {Item.Cover.Length:>0} row &&
                    Covers.TryGetCached(row.Item.Cover)==null)ids.Add(row.Item.Cover);
            }
            for(int i=0;i<span;i++)Queue(_up?_first-i-1:_end+i);
            for(int i=0;i<span/2;i++)Queue(_up?_end+i:_first-i-1);
            if(ids.Count==0)return;
            request=new CancellationTokenSource();
            _work=request;
            var options=new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=request.Token};
            await Parallel.ForEachAsync(ids.Distinct(StringComparer.OrdinalIgnoreCase),options,
                async (id,ct)=>{await Covers.Get(id,cancel:ct).ConfigureAwait(false);});
        }
        catch(OperationCanceledException){}
        catch(Exception ex){System.Diagnostics.Debug.WriteLine("ONDA TrackCoverPrefetch.Warm: "+ex.GetType().Name);}
        finally
        {
            if(request!=null)
            {
                if(_work==request)_work=null;
                request.Dispose();
            }
        }
    }
}
