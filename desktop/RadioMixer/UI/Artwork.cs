using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using static RadioMixer.UI.Kit;

namespace RadioMixer.UI;

/// Only public artwork IDs leave the launcher. Each row or nearby page owns one
/// interest in a request. Recycling a row never cancels another view's cover.
internal static class Covers
{
    private const int Downloads=8;
    private const int MaxFileBytes=6*1024*1024;
    // Keep several viewports ready, including at high DPI. Disk cache is independent.
    private const long MemoryLimit=24L*1024*1024;
    private static readonly HttpClient Http=CreateHttpClient();
    private static HttpClient CreateHttpClient()
    {
        var c=new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false,UseCookies=false,MaxConnectionsPerServer=Downloads,PooledConnectionLifetime=TimeSpan.FromMinutes(8) }){Timeout=TimeSpan.FromSeconds(12)};
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ONDA-Client/1.0");
        return c;
    }
    private static HttpClient _client=Http;
    private sealed class Flight
    {
        internal readonly CancellationTokenSource Stop=new();
        internal readonly Task<BitmapSource?> Work;
        internal int Readers;
        internal Flight(string id,int dimension,string key,bool isSpotify,string diskStem)
        {
            Work=Task.Run(()=>Fetch(id,dimension,key,isSpotify,diskStem,Stop.Token));
        }
    }
    private static readonly Dictionary<string,Flight> _flights=[];
    private static readonly Dictionary<string,long> _missingUntil=[];
    private static readonly Dictionary<string,BitmapSource> _cache=[];
    private static readonly LinkedList<string> _recent=new();
    private static readonly Dictionary<string,LinkedListNode<string>> _nodes=[];
    private static long _decodedBytes;
    private static readonly SemaphoreSlim _decoders=new(4,4);
    private static readonly SemaphoreSlim _network=new(Downloads,Downloads);
    // Opaque local keys include the file's modification time. Only the current
    // catalog can supply a path. Never put that path in an image URI or disk key.
    private sealed class LocalCover(string path)
    {
        internal readonly string Path=path;
        internal volatile bool Missing;
    }
    private static volatile System.Collections.Concurrent.ConcurrentDictionary<string,LocalCover> _local=new(StringComparer.Ordinal);
    private static bool IsLocal(string? id)=>id?.StartsWith("local:",StringComparison.Ordinal)==true;
    internal static void SetLocalTracks(IEnumerable<Track> tracks)
    {
        var next=new System.Collections.Concurrent.ConcurrentDictionary<string,LocalCover>(StringComparer.Ordinal);
        AddLocalTracks(tracks,next);
        _local=next;
    }
    internal static void AddLocalTracks(IEnumerable<Track> tracks)=>AddLocalTracks(tracks,_local);
    private static void AddLocalTracks(IEnumerable<Track> tracks,System.Collections.Concurrent.ConcurrentDictionary<string,LocalCover> next)
    {
        foreach(var track in tracks)
            if(track.IsLocal && !track.Unavailable && IsLocal(track.Cover) && track.LocalPath is {Length:>0} path)
                next[track.Cover]=new(path);
    }
    private static string? _disk;
    internal static Action<string>? CacheProblem { get; set; }
    public static void Initialize(string storage,HttpClient? transport=null)
    {
        _client=transport??Http;
        _disk=Path.Combine(storage,"artwork");
        try
        {
            Directory.CreateDirectory(_disk);
            var path=_disk;
            _=Task.Run(()=>{
                try
                {
                    long size=0;
                    foreach(var f in new DirectoryInfo(path).EnumerateFiles("*.jpg").OrderByDescending(f=>f.LastWriteTimeUtc))
                    {
                        size+=f.Length;
                        if(size>96L*1024*1024 && IsManagedCacheFile(f.Name))f.Delete();
                    }
                }catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
            });
        }
        catch(Exception e) when (e is IOException or UnauthorizedAccessException){_disk=null;}
    }
    private static BitmapSource? Cached(string key)
    {
        if(!_cache.TryGetValue(key,out var image))return null;
        if(_nodes.TryGetValue(key,out var node) && node!=_recent.First)
        {
            _recent.Remove(node);
            _recent.AddFirst(node);
        }
        return image;
    }
    private static void Remember(string key,BitmapSource image)
    {
        // Count decoded pixels, not files. A 640px sleeve costs 16 thumbnails.
        static long Size(BitmapSource bmp)=>(long)bmp.PixelWidth*bmp.PixelHeight*4;
        lock(_cache)
        {
            if(_cache.ContainsKey(key))return;
            _cache.Add(key,image);
            _nodes.Add(key,_recent.AddFirst(key));
            _decodedBytes+=Size(image);
            while(_decodedBytes>MemoryLimit && _recent.Last is {} oldest)
            {
                _recent.RemoveLast();
                _nodes.Remove(oldest.Value);
                if(_cache.Remove(oldest.Value,out var evicted))_decodedBytes-=Size(evicted);
            }
        }
    }
    private static bool IsManagedCacheFile(string fileName)
    {
        if(Guid.TryParseExact(fileName.Split('.')[0],"D",out _))return true;
        if(fileName.Length==23 && (fileName.StartsWith("sp_",StringComparison.Ordinal) || fileName.StartsWith("am_",StringComparison.Ordinal)) &&
           fileName.EndsWith(".jpg",StringComparison.OrdinalIgnoreCase))
        {
            for(int i=3;i<19;i++)
                if(!Uri.IsHexDigit(fileName[i]))return false;
            return true;
        }
        return false;
    }
    public static bool IsCoverKey(string? raw) => IsLocal(raw)?_local.ContainsKey(raw!):Format.IsCoverKey(raw);
    private static bool TryResolveCover(string? raw,out string id,out bool isSpotify,out string diskStem)
    {
        if(IsLocal(raw))
        {
            id=diskStem=raw!;
            isSpotify=false;
            return _local.ContainsKey(id);
        }
        var slug=Format.AlbumSlug(raw);
        if(slug.Length>0)
        {
            id=slug;isSpotify=false;diskStem=slug;
            return true;
        }
        var spUrl=Format.SpotifyCoverUrl(raw);
        if(spUrl.Length>0)
        {
            id=spUrl;isSpotify=true;
            diskStem="sp_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(spUrl)))[..16].ToLowerInvariant();
            return true;
        }
        var amUrl=Format.AppleMusicCoverUrl(raw);
        if(amUrl.Length>0)
        {
            id=amUrl;isSpotify=true;
            diskStem="am_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(amUrl)))[..16].ToLowerInvariant();
            return true;
        }
        id="";isSpotify=false;diskStem="";
        return false;
    }
    public static BitmapSource? TryGetCached(string? cover,bool large=false,bool portrait=false)
    {
        // Local cache hits also recheck file availability on the worker.
        if(IsLocal(cover) || !TryResolveCover(cover,out _,out _,out var diskStem))return null;
        string key=diskStem+"."+(portrait?320:large?640:160);
        lock(_cache)return Cached(key);
    }
    public static async Task<BitmapSource?> Get(string? cover,bool large=false,bool portrait=false,CancellationToken cancel=default)
    {
        if(!TryResolveCover(cover,out var id,out bool isSpotify,out var diskStem) || cancel.IsCancellationRequested)return null;
        int dimension=portrait?320:large?640:160;
        string key=diskStem+"."+dimension;
        Flight flight;
        lock(_cache)
        {
            if(!IsLocal(id) && Cached(key) is {} image)return image;
            if(!_flights.TryGetValue(key,out flight!))
                _flights.Add(key,flight=new Flight(id,dimension,key,isSpotify,diskStem));
            flight.Readers++;
        }
        try{return await flight.Work.WaitAsync(cancel).ConfigureAwait(false);}
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){return null;}
        finally
        {
            bool last;
            lock(_cache)
            {
                last=--flight.Readers==0;
                if(last)_flights.Remove(key);
            }
            if(last)
            {
                // Never run HTTP cancellation callbacks while holding the cache lock.
                if(!flight.Work.IsCompleted)
                {
                    await flight.Stop.CancelAsync().ConfigureAwait(false);
                    await flight.Work.ConfigureAwait(false);
                }
                flight.Stop.Dispose();
            }
        }
    }
    private static BitmapSource Decode(Stream input,int px)
    {
        // BitmapImage keeps StreamSource even after OnLoad. A disposed MemoryStream
        // still owns its byte array. Closing the wrapper releases that reference.
        using var stream=new BufferedStream(input,1);
        var image=new BitmapImage();
        image.BeginInit();image.CreateOptions=BitmapCreateOptions.IgnoreColorProfile;
        image.DecodePixelWidth=px; image.CacheOption=BitmapCacheOption.OnLoad;
        image.StreamSource=stream;image.EndInit();
        if(image.PixelHeight>px*2 || image.PixelHeight<px/2)throw new FormatException();
        image.Freeze();return image;
    }
    private static BitmapSource? ReadCached(string file,int dimension,CancellationToken cancel)
    {
        try
        {
            var info=new FileInfo(file);
            if(!info.Exists || info.Length is <8 or >MaxFileBytes)return null;
            cancel.ThrowIfCancellationRequested();
            // Fetch already runs on a worker under _decoders. Decode straight from
            // the file so a cache hit never needs a second copy of the encoded image.
            using var source=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            return Decode(source,dimension);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException or ArgumentException)
        {return null;}
    }
    private static async Task<BitmapSource?> FetchLocal(string id,int dimension,string key,CancellationToken cancel)
    {
        if(!_local.TryGetValue(id,out var entry) || entry.Missing)return null;
        await _decoders.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            BitmapSource? hit;
            lock(_cache)hit=Cached(key);
            if(hit!=null)return LocalMusicLibrary.IsReadableLocalFile(entry.Path)?hit:null;
            var bytes=LocalAudioMetadata.ReadArtwork(entry.Path,cancel);
            cancel.ThrowIfCancellationRequested();
            if(bytes==null){entry.Missing=true;return null;}
            var bitmap=Decode(new MemoryStream(bytes,writable:false),dimension);
            if(!_local.TryGetValue(id,out var current) || current.Path!=entry.Path)return null;
            Remember(key,bitmap);
            return bitmap;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException or ArgumentException)
        {entry.Missing=true;return null;}
        finally{_decoders.Release();}
    }
    private static async Task<BitmapSource?> Fetch(string id,int dimension,string key,bool isSpotify,string diskStem,CancellationToken cancel)
    {
        try
        {
            if(IsLocal(id))return await FetchLocal(id,dimension,key,cancel).ConfigureAwait(false);
            var disk=_disk;
            var file=disk==null?null:Path.Combine(disk,isSpotify ? diskStem+".jpg" : key+".jpg");
            if(file!=null)
            {
                // A slow host must not hold up the pictures already on this PC.
                await _decoders.WaitAsync(cancel).ConfigureAwait(false);
                try
                {
                    var local=ReadCached(file,dimension,cancel);
                    if(local==null && !isSpotify && dimension==160)
                    {
                        local=ReadCached(Path.Combine(disk!,id+".320.jpg"),dimension,cancel)
                            ?? ReadCached(Path.Combine(disk!,id+".640.jpg"),dimension,cancel);
                    }
                    if(local!=null)
                    {
                        Remember(key,local);
                        return local;
                    }
                }
                finally{_decoders.Release();}
            }
            // A missing public image can be encountered again on every scroll.
            // Always check disk first, and never cache timeouts or connection failures.
            lock(_missingUntil)
            {
                if(_missingUntil.TryGetValue(key,out var until) && until>Environment.TickCount64)return null;
                _missingUntil.Remove(key);
            }
            // Briefly coalesce bindings while the scrollbar is moving. Local hits
            // above, including the first frame of an already saved list, never wait.
            if(dimension==160)await Task.Delay(20,cancel).ConfigureAwait(false);
            byte[]? bytes=null;
            await _network.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                using var expiry=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                expiry.CancelAfter(TimeSpan.FromSeconds(15));
                var token=expiry.Token;
                if(isSpotify)
                {
                    try
                    {
                        using var req=new HttpRequestMessage(HttpMethod.Get,id);
                        using var reply=await _client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
                        if((int)reply.StatusCode is 403 or 404 or 410)
                        {
                            lock(_missingUntil)
                            {
                                if(_missingUntil.Count>=256)_missingUntil.Remove(_missingUntil.MinBy(p=>p.Value).Key);
                                _missingUntil[key]=Environment.TickCount64+120_000;
                            }
                            return null;
                        }
                        if(!reply.IsSuccessStatusCode || reply.Content.Headers.ContentLength>MaxFileBytes)return null;
                        await reply.Content.LoadIntoBufferAsync(MaxFileBytes,token).ConfigureAwait(false);
                        var downloaded=await reply.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                        bool jpeg=downloaded.Length>=8 && downloaded[0]==0xFF && downloaded[1]==0xD8;
                        bool png=downloaded.Length>=8 && downloaded[0]==0x89 && downloaded[1]==0x50 && downloaded[2]==0x4E && downloaded[3]==0x47;
                        if(!jpeg && !png)return null;
                        bytes=downloaded;
                    }
                    catch(HttpRequestException){return null;}
                    catch(Exception ex) when(ex is FormatException or IOException or NotSupportedException or ArgumentException){return null;}
                }
                else
                {
                    string slug=id.Replace('-','/');
                    int[] sizes=dimension switch{320=>[320,640,160],640=>[640,320,1280],_=>[160,320,640]};
                    async Task<(byte[]? Bytes,bool RetryFallback,int Missing)> TrySourceAsync(Func<int,string> urlFor)
                    {
                        int miss=0;
                        foreach(int res in sizes)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                using var reply=await _client.GetAsync(urlFor(res),
                                    HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
                                if((int)reply.StatusCode is 403 or 404 or 410){miss++;continue;}
                                if((int)reply.StatusCode is 429 or >=500)return (null,true,miss);
                                if(!reply.IsSuccessStatusCode || reply.Content.Headers.ContentLength>MaxFileBytes)continue;
                                await reply.Content.LoadIntoBufferAsync(MaxFileBytes,token).ConfigureAwait(false);
                                var downloaded=await reply.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                                bool jpeg=downloaded.Length>=8 && downloaded[0]==0xFF && downloaded[1]==0xD8;
                                bool png=downloaded.Length>=8 && downloaded[0]==0x89 && downloaded[1]==0x50 && downloaded[2]==0x4E && downloaded[3]==0x47;
                                if(!jpeg && !png)continue;
                                return (downloaded,false,miss);
                            }
                            catch(HttpRequestException){return (null,true,miss);}
                            catch(Exception ex) when(ex is FormatException or IOException or NotSupportedException or ArgumentException){}
                        }
                        return (null,false,miss);
                    }

                    // Route all artwork strictly through the configured backend cover endpoint
                    // so clients never contact third-party upstream artwork hosts directly.
                    string coverProxy = Endpoints.Protected;
                    if (string.IsNullOrEmpty(coverProxy)) return null;
                    var primary = await TrySourceAsync(res=>$"{coverProxy}/media/cover/{id}?size={res}").ConfigureAwait(false);
                    if(primary.Bytes!=null)bytes=primary.Bytes;
                    else
                    {
                        if(!primary.RetryFallback && primary.Missing==sizes.Length)
                        {
                            lock(_missingUntil)
                            {
                                if(_missingUntil.Count>=256)_missingUntil.Remove(_missingUntil.MinBy(p=>p.Value).Key);
                                _missingUntil[key]=Environment.TickCount64+120_000;
                            }
                        }
                        return null;
                    }
                }
            }
            finally{_network.Release();}
            if(bytes==null)return null;
            cancel.ThrowIfCancellationRequested();
            BitmapSource art;
            await _decoders.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                cancel.ThrowIfCancellationRequested();
                art=Decode(new MemoryStream(bytes,writable:false),dimension);
            }
            catch(Exception ex) when(ex is FormatException or IOException or NotSupportedException or ArgumentException)
            {return null;}
            finally{_decoders.Release();}
            Remember(key,art);
            // Keep atomic replacement, but skip a synchronous disk flush
            // for reproducible artwork. Profile and settings writes stay durable.
            if(file!=null)try{Workspace.AtomicWrite(file,bytes,durable:false);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {CacheProblem?.Invoke($"{ex.GetType().Name} 0x{ex.HResult:X8}");}
            return art;
        }
        catch(OperationCanceledException){return null;}
        catch(Exception ex)
        {
            CacheProblem?.Invoke($"{ex.GetType().Name} 0x{ex.HResult:X8}");
            return null;
        }
    }

    internal static async Task<byte[]?> GetRawBytesAsync(string? cover,CancellationToken cancel=default)
    {
        if(!TryResolveCover(cover,out var id,out bool isSpotify,out var diskStem) || cancel.IsCancellationRequested)
            return null;
        if(IsLocal(id))
        {
            if(!_local.TryGetValue(id,out var entry) || entry.Missing)return null;
            try
            {
                return await Task.Run(()=>LocalAudioMetadata.ReadArtwork(entry.Path,cancel),cancel).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {return null;}
        }
        static async Task<byte[]?> ReadDiskAsync(string path,CancellationToken ct)
        {
            try
            {
                var info=new FileInfo(path);
                if(!info.Exists || info.Length is <8 or >MaxFileBytes)return null;
                return await File.ReadAllBytesAsync(path,ct).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {return null;}
        }
        async Task<byte[]?> TryCachedDiskAsync()
        {
            var disk=_disk;
            if(disk==null)return null;
            string[] candidates=isSpotify
                ? [Path.Combine(disk,diskStem+".jpg")]
                : [Path.Combine(disk,id+".640.jpg"),Path.Combine(disk,id+".320.jpg"),Path.Combine(disk,id+".160.jpg")];
            foreach(var path in candidates)
            {
                var data=await ReadDiskAsync(path,cancel).ConfigureAwait(false);
                if(data!=null)return data;
            }
            return null;
        }
        if(await TryCachedDiskAsync().ConfigureAwait(false) is {} cached)return cached;
        var bitmap=await Get(cover,large:false,portrait:false,cancel).ConfigureAwait(false);
        if(cancel.IsCancellationRequested)return null;
        if(await TryCachedDiskAsync().ConfigureAwait(false) is {} downloaded)return downloaded;
        if(bitmap==null)return null;
        try
        {
            return await Task.Run(()=>
            {
                cancel.ThrowIfCancellationRequested();
                using var ms=new MemoryStream();
                var encoder=new JpegBitmapEncoder{QualityLevel=88};
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(ms);
                return ms.ToArray();
            },cancel).ConfigureAwait(false);
        }
        catch(Exception ex) when(ex is OperationCanceledException or InvalidOperationException or NotSupportedException)
        {return null;}
    }

    public static Color Tint(BitmapSource? img)
    {
        if(img==null) return Color.FromRgb(54,48,46);
        var pixels=new FormatConvertedBitmap(img,PixelFormats.Bgra32,null,0);
        int stride=pixels.PixelWidth*4;
        byte[] raw=new byte[stride*pixels.PixelHeight]; pixels.CopyPixels(raw,stride,0);
        double total=0,r=0,g=0,b=0;
        for(int i=0;i<raw.Length-3;i+=4*43)
        {
            double red=raw[i+2],green=raw[i+1],blue=raw[i];
            var high=Math.Max(red,Math.Max(green,blue)); var low=Math.Min(red,Math.Min(green,blue));
            var weight=1+(high-low)*(high-low)/300;
            if(high<40 || low>215)weight*=.065;
            total+=weight;r+=red*weight;g+=green*weight;b+=blue*weight;
        }
        double divisor=Math.Max(1,Math.Max(r,Math.Max(g,b)))/62.0;
        return Color.FromRgb((byte)(17+r/divisor),(byte)(18+g/divisor),(byte)(22+b/divisor));
    }
}

public sealed class AlbumArt : Grid
{
    public static readonly DependencyProperty CoverProperty=DependencyProperty.Register(nameof(Cover),typeof(string),typeof(AlbumArt),new PropertyMetadata("",(s,_)=>((AlbumArt)s).Reload()));
    public string Cover{get=>(string)GetValue(CoverProperty);set=>SetValue(CoverProperty,value);}
    public double Radius {get;set;}=5;
    public bool Large {get;set;}
    public bool ArtistPortrait {get;set;}
    public Action<BitmapSource?>? OnReady {get;set;}
    private readonly Border _photo=new(){IsHitTestVisible=false};
    private readonly Border _blank=new(){IsHitTestVisible=false};
    private bool _attached;
    private CancellationTokenSource? _pending;
    public AlbumArt()
    {
        // ImageBrush follows the layout transform, even for text on album covers.
        FlowDirection=FlowDirection.LeftToRight;
        RenderOptions.SetBitmapScalingMode(_photo,BitmapScalingMode.HighQuality);
        _blank.Background=BrushFor("#292A2E"); _blank.Child=Logo(25,"#777980");
        Children.Add(_blank); Children.Add(_photo);
        Loaded+=(_,_)=>{_attached=true;Reload();};
        Unloaded+=(_,_)=>{_attached=false;Reload();};
        IsVisibleChanged+=(_,_)=>Reload();
    }
    public AlbumArt(string? id,double size=0,double corner=5,bool large=false):this()
    {
        Radius=corner;Large=large;
        if(size>0){Width=size;Height=size;}
        Cover=id??"";
    }
    private void CancelLoad()
    {
        var old=_pending;
        _pending=null;
        old?.Cancel();
    }
    private static ImageBrush FrozenBrush(BitmapSource bmp)
    {
        var brush=new ImageBrush(bmp){Stretch=Stretch.UniformToFill};
        if(brush.CanFreeze)brush.Freeze();
        return brush;
    }
    private async void Reload()
    {
        try
        {
            CancelLoad();
            // A hidden page must not pin bitmaps after the LRU evicts them.
            if(!_attached || !IsVisible){_photo.Background=null;return;}
            _blank.CornerRadius=_photo.CornerRadius=new CornerRadius(Radius);
            if(!Covers.IsCoverKey(Cover))
            {
                _photo.Background=null;
                OnReady?.Invoke(null);
                return;
            }
            var cached=Covers.TryGetCached(Cover,Large,ArtistPortrait);
            if(cached!=null)
            {
                _photo.Background=FrozenBrush(cached);
                OnReady?.Invoke(cached);
                return;
            }
            _photo.Background=Large && Covers.TryGetCached(Cover) is {} thumbnail
                ?FrozenBrush(thumbnail):null;
            using var request=new CancellationTokenSource();
            _pending=request;
            var bmp=await Covers.Get(Cover,Large,ArtistPortrait,request.Token);
            if(!ReferenceEquals(request,_pending))return;
            _pending=null;
            if(bmp!=null)_photo.Background=FrozenBrush(bmp);
            OnReady?.Invoke(bmp);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){System.Diagnostics.Debug.WriteLine("ONDA AlbumArt.Reload: "+ex.GetType().Name);}
    }
}

/// A real square sleeve over a vinyl disc. All grooves and reflections are drawn by WPF.
internal sealed class Disc : FrameworkElement
{
    private static readonly Brush[] Ink=Enumerable.Range(0,7).Select(i=>Kit.BrushFor(new[]{"#0D0E0F","#111214","#1D1D1F","#25262A","#1A1B1E","#222325","#151618"}[i])).ToArray();
    protected override void OnRender(DrawingContext dc)
    {
        var r=Math.Min(RenderSize.Width,RenderSize.Height)*.5;
        if(r<=0)return;
        var center=new Point(r,r);
        dc.DrawEllipse(Ink[0],new Pen(Kit.BrushFor("#373739"),1),center,r-.6,r-.6);
        for(double t=4;t<r*.685;t+=1.56)
        {
            int k=(int)(t*7.7)%7;
            var radius=r-t;
            dc.DrawEllipse(null,new Pen(Ink[k],.84),center,radius,radius);
        }
        foreach(double p in new[]{-67d,-31d,78d,116d})
        {
            double spread=(p==-31d||p==116d)?19:32;
            for(var i=0;i<44;i++)
            {
                var a=(p-spread+i*spread/22)*Math.PI/180.0;
                var b=a+spread*Math.PI/180.0/21.4;
                var alpha=(byte)((p==-31d?56:23)*Math.Pow(Math.Sin(Math.PI*i/44),2));
                var edge=r-3;
                var geo=new StreamGeometry();
                using(var ctx=geo.Open()){
                    ctx.BeginFigure(center,true,true);
                    ctx.LineTo(new Point(r+edge*Math.Cos(a),r+edge*Math.Sin(a)),true,false);
                    ctx.LineTo(new Point(r+edge*Math.Cos(b),r+edge*Math.Sin(b)),true,false);
                }
                geo.Freeze();
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(alpha,216,218,222)),null,geo);
            }
        }
        foreach(double f in new[]{.935,.84,.72,.56,.47,.35})
            dc.DrawEllipse(null,new Pen(Kit.BrushFor("#0C0D0D"),1.1),center,r*f,r*f);
        dc.DrawEllipse(Ink[3],new Pen(Ink[0],2),center,r*.305,r*.305);
        dc.DrawEllipse(Kit.BrushFor("Signal"),null,center,r*.28,r*.28);
        dc.DrawEllipse(Ink[2],null,center,3.8,3.8);
    }
}
