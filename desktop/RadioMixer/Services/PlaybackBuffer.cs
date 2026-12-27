using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace RadioMixer.Services;

/// Una sorgente per brano. Il decoder legge da file locale o dal buffer in RAM.
internal sealed class PlaybackBuffer : IDisposable
{
    internal const int FullSizeLimit = 64 * 1024 * 1024;
    internal const int FullFlacSizeLimit = 256 * 1024 * 1024;
    internal const long DashAacSizeLimit = 512L * 1024 * 1024;
    internal const long DashFlacSizeLimit = 1536L * 1024 * 1024;
    internal const int FullSecondsLimit = 4 * 60 * 60;
    private readonly byte[] _bytes;
    private readonly int _count;
    private readonly MemoryStream? _mp4;
    private readonly FileStream? _localFile;
    private readonly IPlaybackTransfer? _transfer;
    private readonly object _gate=new();
    private WaveStream? _reader;
    private bool _disposed,_opened;
    private int _transferLifetime; // bit 1 = buffer disposed, bit 2 = completion finished
    internal long Bytes => _transfer?.Received??_localFile?.Length??_count;
    internal long LimitMs => FullSecondsLimit * 1000L;
    internal string Quality {get;private set;}="";
    internal bool Progressive=>_transfer!=null;
    internal Task Completion {get;}=Task.CompletedTask;
    internal void CancelTransfer()=>_transfer?.Cancel();

    private PlaybackBuffer(byte[] bytes,int count,bool flac)
    {
        _bytes=bytes;
        _count=count;
        if(!flac)_mp4=new MemoryStream(bytes,0,count,writable:false,publiclyVisible:false);
    }

    private PlaybackBuffer(FileStream file,WaveStream reader,string quality)
    {
        _bytes=[];
        _localFile=file;
        _reader=reader;
        Quality=quality;
    }

    // Only accept ordinary files on a local drive. Check the directories from
    // the root down so a link cannot silently redirect a read to a share.
    private static string LocalPath(string path)
    {
        if(string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
           !char.IsAsciiLetter(path[0]) || path[1]!=':' || path.AsSpan(2).Contains(':'))
            throw InvalidAudio();
        path=Path.GetFullPath(path);
        string root=Path.GetPathRoot(path)!;
        if(root.Length!=3 || new DriveInfo(root).DriveType is not
           (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
            throw InvalidAudio();
        for(int start=root.Length;;)
        {
            int end=path.IndexOf(Path.DirectorySeparatorChar,start);
            var attributes=File.GetAttributes(end<0?path:path[..end]);
            if((attributes & (FileAttributes.ReparsePoint|FileAttributes.Offline))!=0)throw InvalidAudio();
            if(end<0)return path;
            start=end+1;
        }
    }

    internal static PlaybackBuffer OpenLocal(string path,CancellationToken ct=default)
    {
        FileStream? file=null;
        WaveStream? reader=null;
        try
        {
            ct.ThrowIfCancellationRequested();
            path=LocalPath(path);
            string codec=Path.GetExtension(path).ToUpperInvariant() switch
            {
                ".AIF" or ".AIFF"=>"AIFF",
                ".M4A"=>"M4A",
                ".AAC"=>"AAC",
                ".MP3"=>"MP3",
                ".WMA"=>"WMA",
                ".WAV"=>"WAV",
                ".FLAC"=>"FLAC",
                ".OGG" or ".OGA"=>"OGG",
                _=>throw InvalidAudio()
            };
            // Pass an already-open stream, never a URL or a path to a resolver.
            // WASAPI reads and seeks on demand, even for large lossless files.
            // A folder may be reorganized during playback. Keep reading the
            // current file without locking its name against a move or replace.
            file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if(file.Length==0)throw InvalidAudio();
            reader=codec switch
            {
                "AIFF"=>new AiffFileReader(file),
                "OGG"=>new VorbisWaveStream(file),
                _=>new StreamMediaFoundationReader(file,new MediaFoundationReader.MediaFoundationReaderSettings
                {
                    SingleReaderObject=false, RepositionInRead=true, RequestFloatOutput=true
                })
            };
            ct.ThrowIfCancellationRequested();
            double seconds=reader.TotalTime.TotalSeconds;
            if(!double.IsFinite(seconds) || seconds<=0 || seconds>FullSecondsLimit)
                throw new HumanError(Loc.T("EmptyOrLongTrack"));
            int bits=reader is AiffFileReader?reader.WaveFormat.BitsPerSample:0;
            int bitrate=codec is "MP3" or "AAC" or "M4A" or "WMA" or "OGG"
                ?(int)Math.Min(int.MaxValue,file.Length*8d/seconds):0;
            string quality=Format.AudioQuality(codec,reader.WaveFormat.SampleRate,bits,bitrate,true);
            return new PlaybackBuffer(file,reader,quality);
        }
        catch(Exception ex)
        {
            try{reader?.Dispose();}
            finally{file?.Dispose();}
            if(ex is OperationCanceledException or HumanError or FileNotFoundException or DirectoryNotFoundException)throw;
            throw new HumanError(Loc.F("AudioReadError",ex.HResult));
        }
    }

    private PlaybackBuffer(IPlaybackTransfer source,WaveStream reader,Task completion,string quality)
    {
        _bytes=[];
        _reader=reader;
        _transfer=source;
        Quality=quality;
        Completion=source.Finish(completion);
        // A later track may dispose this buffer before its playback callback observes a failure.
        // Defer disposing _transfer's CTS until BOTH Dispose() and Completion have finished.
        _=Completion.ContinueWith(static (task,state)=>{
            if(task.IsFaulted)_=task.Exception;
            ((PlaybackBuffer)state!).SignalTransferLifetime(2);
        },this,CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }

    private void SignalTransferLifetime(int flag)
    {
        if(_transfer==null)return;
        int next=Interlocked.Or(ref _transferLifetime,flag)|flag;
        if(next==3 && Interlocked.CompareExchange(ref _transferLifetime,7,3)==3)
        {
            try{_transfer.Dispose();}catch(ObjectDisposedException){}
        }
    }

    internal static async Task<PlaybackBuffer> OpenDashAsync(DashTrackPlan plan,byte[] initBytes,
        HttpClient cdnHttp,HttpClient apiHttp,string grantToken,CancellationToken ct,Func<bool>? stillOwner=null,
        Func<string,CancellationToken,Task<string>>? refreshGrant=null)
    {
        DashTransfer? transfer=null;
        WaveStream? reader=null;
        DashFlacStream? flacStream=null;
        Task? pendingCompletion=null;
        try
        {
            ct.ThrowIfCancellationRequested();
            transfer=new DashTransfer(cdnHttp,apiHttp,grantToken,plan.IsFlac?DashFlacSizeLimit:DashAacSizeLimit,ct,stillOwner,refreshGrant);
            if(plan.IsFlac)
            {
                var header=DashManifest.ExtractDfLaAsFlacHeader(initBytes)
                    ?? throw new HumanError(Loc.T("UnrecognizedFullTrack"));
                flacStream=new DashFlacStream(transfer,plan,header);
                var flac=await ProgressiveFlacReader.OpenAsync(flacStream,plan.DurationMs,transfer.Token).ConfigureAwait(false);
                reader=flac;
                pendingCompletion=flac.Completion;
                ct.ThrowIfCancellationRequested();
                var ownedStream=flacStream;
                flacStream=null;
                async Task FinishFlac()
                {
                    try{await flac.Completion.ConfigureAwait(false);}
                    finally{ownedStream.Dispose();}
                }
                return new PlaybackBuffer(transfer,flac,FinishFlac(),
                    Format.AudioQuality("FLAC",flac.WaveFormat.SampleRate,flac.SourceBits));
            }
            var aac=await ProgressiveDashAacReader.OpenAsync(transfer,plan,initBytes,transfer.Token).ConfigureAwait(false);
            reader=aac;
            pendingCompletion=aac.Completion;
            ct.ThrowIfCancellationRequested();
            string codec=aac.IsHeAac ? "HE-AAC" : plan.CodecName;
            return new PlaybackBuffer(transfer,aac,aac.Completion,
                Format.AudioQuality(codec,aac.WaveFormat.SampleRate,0,plan.Bandwidth));
        }
        catch
        {
            try{transfer?.Cancel();}
            finally
            {
                try{reader?.Dispose();}
                finally
                {
                    if(pendingCompletion!=null && !pendingCompletion.IsCompleted)
                    {
                        _=pendingCompletion.ContinueWith(static (t,state)=>{
                            if(t.IsFaulted)_=t.Exception;
                            var (deferStream,deferTransfer)=(ValueTuple<DashFlacStream?,DashTransfer?>)state!;
                            deferStream?.Dispose();
                            deferTransfer?.Dispose();
                        },(flacStream,transfer),CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
                    }
                    else
                    {
                        flacStream?.Dispose();
                        transfer?.Dispose();
                    }
                }
            }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(initBytes);
        }
    }

    internal static async Task<PlaybackBuffer> ReadProgressive(HttpResponseMessage response,long durationMs,CancellationToken ct,
        Func<bool>? stillOwner=null)
    {
        ProgressiveSource? source=null;
        WaveStream? reader=null;
        Task? pendingCompletion=null;
        try
        {
            ct.ThrowIfCancellationRequested();
            source=new ProgressiveSource(response,ct,stillOwner);
            if(source.Flac)
            {
                var flac=await ProgressiveFlacReader.OpenAsync(source,durationMs,source.Token).ConfigureAwait(false);
                reader=flac;
                pendingCompletion=flac.Completion;
                ct.ThrowIfCancellationRequested();
                return new PlaybackBuffer(source,flac,flac.Completion,
                    Format.AudioQuality("FLAC",flac.WaveFormat.SampleRate,flac.SourceBits));
            }
            var aac=await ProgressiveAacReader.OpenAsync(source).ConfigureAwait(false);
            reader=aac;
            pendingCompletion=aac.Completion;
            ct.ThrowIfCancellationRequested();
            double seconds=aac.TotalTime.TotalSeconds;
            if(!double.IsFinite(seconds) || seconds<=0 || seconds>FullSecondsLimit)
                throw new HumanError(Loc.T("EmptyOrLongTrack"));
            return new PlaybackBuffer(source,aac,aac.Completion,Format.AudioQuality("AAC",aac.WaveFormat.SampleRate,
                0,(int)Math.Min(int.MaxValue,source.Length*8d/seconds),true));
        }
        catch
        {
            try{source?.Cancel();}
            finally
            {
                try{reader?.Dispose();}
                finally
                {
                    if(source!=null)
                    {
                        if(pendingCompletion!=null && !pendingCompletion.IsCompleted)
                        {
                            _=pendingCompletion.ContinueWith(static (t,state)=>{
                                if(t.IsFaulted)_=t.Exception;
                                ((ProgressiveSource)state!).Dispose();
                            },source,CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
                        }
                        else source.Dispose();
                    }
                    else response.Dispose();
                }
            }
            throw;
        }
    }

    internal static async Task<PlaybackBuffer> ReadFull(HttpContent content,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var type=content.Headers.ContentType?.MediaType;
        bool flac=string.Equals(type,"audio/flac",StringComparison.OrdinalIgnoreCase);
        if(!flac && !string.Equals(type,"audio/mp4",StringComparison.OrdinalIgnoreCase))throw InvalidAudio();
        var length=content.Headers.ContentLength;
        if(length is <=0 || (flac && length==null) || length>(flac?FullFlacSizeLimit:FullSizeLimit))
            throw new HumanError(Loc.T("UnsupportedTrackSize"));
        await using var stream=await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        // Un byte in più permette di rilevare un corpo eccedente anche senza Content-Length.
        int max=(int)(length??FullSizeLimit);
        var bytes=new byte[max+1];
        try
        {
            int used=0;
            while(used<bytes.Length)
            {
                int read=await stream.ReadAsync(bytes.AsMemory(used,Math.Min(65536,bytes.Length-used)),ct).ConfigureAwait(false);
                if(read==0)break;
                ct.ThrowIfCancellationRequested();
                if(used<8 && used+read>=8 && !(flac ? bytes.AsSpan(0,4).SequenceEqual("fLaC"u8)
                                                   : bytes.AsSpan(4,4).SequenceEqual("ftyp"u8)))throw InvalidAudio();
                used+=read;
            }
            ct.ThrowIfCancellationRequested();
            if(used==0 || used>max || (length.HasValue && used!=length))
                throw new HumanError(Loc.T("IncompleteOrOversizedTrack"));
            if(flac)
            {
                // Il primo blocco di metadati FLAC deve essere STREAMINFO, di 34 byte.
                if(used<=42 || (bytes[4]&127)!=0 || bytes[5]!=0 || bytes[6]!=0 || bytes[7]!=34)
                    throw InvalidAudio();
            }
            else ValidateMp4(bytes.AsSpan(0,used),ct);
            ct.ThrowIfCancellationRequested();
            return new PlaybackBuffer(bytes,used,flac);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    private static HumanError InvalidAudio()=>new(Loc.T("UnrecognizedFullTrack"));

    // Legge le lunghezze dei box, anche estese. Un marcatore nel contenuto di un altro
    // box non dimostra la presenza di metadati e campioni. Il decoder verifica poi il codec.
    internal static void ValidateMp4(ReadOnlySpan<byte> data,CancellationToken ct)
    {
        bool format=false,metadata=false,audio=false;
        while(!data.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            if(data.Length<8)throw InvalidAudio();
            var type=data.Slice(4,4);
            ulong size=BinaryPrimitives.ReadUInt32BigEndian(data);
            int header=8;
            if(size==1)
            {
                if(data.Length<16)throw InvalidAudio();
                size=BinaryPrimitives.ReadUInt64BigEndian(data[8..]);
                header=16;
            }
            else if(size==0)size=(ulong)data.Length;
            if(size<(ulong)header || size>(ulong)data.Length)throw InvalidAudio();
            int payload=(int)size-header;
            if(type.SequenceEqual("ftyp"u8))format|=payload>=8;
            if(type.SequenceEqual("moov"u8))metadata|=payload>=8;
            if(type.SequenceEqual("mdat"u8))audio|=payload>0;
            data=data[(int)size..];
        }
        if(!format || !metadata || !audio)throw InvalidAudio();
    }

    // Il tipo nativo di Media Foundation indica il codec prima della conversione in PCM.
    // La UI è STA. Il lettore per Read e seek viene ricreato sul thread MTA di WASAPI.
    internal sealed class AacReader(Stream source) : StreamMediaFoundationReader(source,
        new MediaFoundationReader.MediaFoundationReaderSettings
        {
            SingleReaderObject=false, RepositionInRead=true, RequestFloatOutput=true
        })
    {
        protected override IMFSourceReader CreateReader(MediaFoundationReader.MediaFoundationReaderSettings settings)
        {
            var reader=base.CreateReader(settings);
            try
            {
                reader.GetNativeMediaType(MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM,0,out var native);
                try
                {
                    native.GetGUID(MediaFoundationAttributes.MF_MT_SUBTYPE,out var codec);
                    if(codec!=AudioSubtypes.MFAudioFormat_AAC && codec!=AudioSubtypes.MEDIASUBTYPE_RAW_AAC1)
                        throw InvalidAudio();
                }
                finally{Marshal.ReleaseComObject(native);}
                return reader;
            }
            catch{Marshal.ReleaseComObject(reader);throw;}
        }
    }

    internal WaveStream OpenDecoder()
    {
        lock(_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            if(_opened)throw new InvalidOperationException(Loc.T("TrackAlreadyOpen"));
            _opened=true;
            if(_reader!=null)return _reader;
            WaveStream reader;
            try{reader=_mp4==null ? OwnerFlacReader.Open(_bytes,_count) : new AacReader(_mp4);}
            catch(InvalidDataException ex) when(_mp4==null){throw new HumanError(ex.Message);}
            try
            {
                double seconds=reader.TotalTime.TotalSeconds;
                if(!double.IsFinite(seconds) || seconds<=0 || seconds>FullSecondsLimit)
                    throw new HumanError(Loc.T("EmptyOrLongTrack"));
                int rate=reader.WaveFormat.SampleRate;
                Quality=reader is OwnerFlacReader flac
                    ? Format.AudioQuality("FLAC",rate,flac.SourceBits)
                    : Format.AudioQuality("AAC",rate,0,(int)Math.Min(int.MaxValue,_count*8d/seconds),true);
                return _reader=reader;
            }
            catch{reader.Dispose();throw;}
        }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            if(_disposed)return;
            _disposed=true;
            // Il reader FLAC deve rilasciare il pin prima di cancellare i dati compressi.
            try
            {
                try{_transfer?.Cancel();}
                finally{_reader?.Dispose();}
            }
            finally
            {
                _reader=null;
                SignalTransferLifetime(1);
                _mp4?.Dispose();
                _localFile?.Dispose();
                CryptographicOperations.ZeroMemory(_bytes);
            }
        }
    }
}
