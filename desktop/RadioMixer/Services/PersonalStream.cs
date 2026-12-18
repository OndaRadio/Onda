using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;

namespace RadioMixer.Services;

/// Decodes one authorized personal station through the local helper. Only a
/// short-lived radio grant crosses the native boundary, never the TIDAL login.
internal sealed class PersonalStream : ISampleProvider, IDisposable
{
    private sealed class Decoder : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Decoder():base(true){}
        protected override bool ReleaseHandle(){RM_Destroy(handle);return true;}
    }
    private const string Dll="RadioMixer.Streaming.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll,ExactSpelling=true)] private static extern Decoder RM_Create(byte[] data,int size,[MarshalAs(UnmanagedType.LPStr)] string grant);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll,ExactSpelling=true)] private static extern int RM_Info(Decoder d,out uint rate,out uint bits,out uint frames);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll,ExactSpelling=true)] private static extern int RM_Read(Decoder d,[Out] float[] pcm,int size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll,ExactSpelling=true)] private static extern int RM_Renew(Decoder d,[MarshalAs(UnmanagedType.LPStr)] string grant);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll,ExactSpelling=true)] private static extern void RM_Destroy(IntPtr d);
    private static readonly SemaphoreSlim Single = new(1,1);
    private readonly CancellationTokenSource _stop=new();
    private readonly Decoder _decoder;
    private readonly float[] _pcm=new float[16384];
    private long _samples;
    private int _closed;
    private int _stalled;
    public WaveFormat WaveFormat {get;}=WaveFormat.CreateIeeeFloatWaveFormat(48000,2);
    public long Position=>Math.Min(Duration,Interlocked.Read(ref _samples)/96);
    public long Duration {get;}
    public string Quality {get;private set;}="";
    private PersonalStream(Decoder decoder,int duration){_decoder=decoder;Duration=duration;}

    public static async Task<PersonalStream> Open(MixerApi api,Track track,string quality,CancellationToken ct)
    {
        if(!api.Personal || !api.SignedIn || api.LibraryOnly || track.Id<1)
            throw new HumanError(Loc.T("AllowTidalPlayback"));
        await Single.WaitAsync(ct).ConfigureAwait(false);
        PersonalStream? result=null;
        try
        {
            var (d,grant)=await api.OpenPersonalTrack(track.Id,quality,ct).ConfigureAwait(false);
            if(!long.TryParse(d.Str("trackId"),out var received) || received!=track.Id || d.Str("trackPresentation")!="FULL" ||
               d.Str("manifestMimeType")!="application/dash+xml" || d.Num("durationMs") is <=0 or >14400000 ||
               d.Str("manifest").Length is <=0 or >700000)
                throw new PersonalAudioFailure(TidalAudioIssue.From("invalid_local_manifest"));
            var xml=Convert.FromBase64String(d.Str("manifest"));
            try
            {
                ct.ThrowIfCancellationRequested();
                var decoder=RM_Create(xml,xml.Length,grant.Token);
                if(decoder.IsInvalid){decoder.Dispose();throw new PersonalAudioFailure(TidalAudioIssue.From("decoder_open"));}
                result=new PersonalStream(decoder,d.Num("durationMs"));
            }
            finally{CryptographicOperations.ZeroMemory(xml);}
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(24));
            while(true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                int state=RM_Info(result._decoder,out uint hz,out uint depth,out uint frames);
                if(state<0)throw new PersonalAudioFailure(TidalAudioIssue.From("decoder_failed"));
                if(frames>=4800 || state==2 && frames>0)
                {
                    result.Quality=Format.AudioQuality(d.Str("codec"),hz>0?(int)hz:d.Num("sampleRate"),
                        depth>0?(int)depth:d.Num("bitDepth"),d.Num("bandwidth"));
                    _=result.Renew(api,grant,result._stop.Token);
                    return result;
                }
                await Task.Delay(35,timeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            if(result!=null)result.Dispose();else Single.Release();
            throw;
        }
    }

    private async Task Renew(MixerApi api,Grant grant,CancellationToken token)
    {
        try
        {
            while(!token.IsCancellationRequested)
            {
                var delay=grant.RenewAfter-DateTimeOffset.UtcNow;
                await Task.Delay(delay>TimeSpan.FromSeconds(1)?delay:TimeSpan.FromSeconds(1),token).ConfigureAwait(false);
                try{grant=await api.GetGrant(token).ConfigureAwait(false);}
                catch(HttpRequestException) when(!token.IsCancellationRequested)
                {
                    await Task.Delay(3000,token).ConfigureAwait(false);
                    grant=await api.GetGrant(token).ConfigureAwait(false);
                }
                if(token.IsCancellationRequested || grant.Origin!=Endpoints.Personal || RM_Renew(_decoder,grant.Token)!=1)return;
            }
        }
        catch(Exception ex) when(ex is OperationCanceledException or ObjectDisposedException or HttpRequestException or HumanError or System.Text.Json.JsonException){}
    }
    public int Read(float[] buffer,int offset,int count)
    {
        if(Volatile.Read(ref _closed)!=0)return 0;
        int n=0;
        while(count-n>=2)
        {
            int read=RM_Read(_decoder,_pcm,Math.Min(_pcm.Length,count-n));
            if(read==-1)throw new HumanError(Loc.T("TidalPlaybackInterrupted"));
            if(read==-2)
            {
                _stalled+=count-n;
                if(_stalled>96000*35)throw new HumanError(Loc.T("TidalAudioConnectionLost"));
                for(int i=n;i<count;i++)buffer[offset+i]=0f;
                return count;
            }
            if(read==0)break;
            // NAudio can pass a float view over a byte[] WaveBuffer. Element
            // writes work with both representations, Array.Copy does not.
            for(int i=0;i<read;i++)buffer[offset+n+i]=_pcm[i];
            Interlocked.Add(ref _samples,read);
            _stalled=0;
            n+=read;
        }
        return n;
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref _closed,1)!=0)return;
        try{_stop.Cancel();_decoder.Dispose();_stop.Dispose();Array.Clear(_pcm);}
        finally{Single.Release();}
    }
}
