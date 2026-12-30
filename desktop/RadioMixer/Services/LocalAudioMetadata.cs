using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NVorbis;
using NVorbis.Contracts;

namespace RadioMixer.Services;

/// Synchronous, worker-only tag reads. The catalog scan never requests a thumbnail.
internal sealed record LocalAudioMetadata(string Title,string Artist,string Album,int Seconds)
{
    private static readonly Guid Summary=new("F29F85E0-4FF9-1068-AB91-08002B27B3D9");
    private static readonly Guid Music=new("56A3372E-CE9C-11D2-9F0E-006097C686F6");
    private static readonly Guid Media=new("64440490-4C8B-11D1-8B70-080036B11A03");
    private const int MaxCoverBytes=6*1024*1024;

    internal static LocalAudioMetadata? Read(string path,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        string fallback=Path.GetFileNameWithoutExtension(path);
        if(!LocalMusicLibrary.IsReadableLocalFile(path))return null;
        // An .ogg filename alone does not imply Vorbis. Skip unreadable or
        // incompatible streams instead of adding a phantom song to the wheel.
        if(IsOgg(path))return ReadVorbis<LocalAudioMetadata>(path,cancel,reader=>
        {
            if(reader.Channels is <1 or >2 || reader.SampleRate is <8000 or >192000 ||
                reader.TotalSamples<=0 || reader.TotalSamples>14400L*reader.SampleRate)return null;
            var tags=reader.Tags;
            string name=Clean(tags.Title);
            string artists=string.Join(", ",tags.GetTagMulti("ARTIST").Take(16).Select(Clean).Where(s=>s.Length>0));
            if(artists.Length==0)artists=Clean(tags.GetTagSingle("ALBUMARTIST",false));
            return new LocalAudioMetadata(name.Length>0?name:fallback,artists,Clean(tags.Album),
                ToSeconds(reader.TotalSamples/(double)reader.SampleRate));
        });
        string title="",artist="",album="";
        int seconds=0;
        WithProperties(path,store=>
        {
            title=Text(store,new(Summary,2));
            artist=Text(store,new(Music,2));
            if(artist.Length==0)artist=Text(store,new(Music,13));
            album=Text(store,new(Music,4));
            if(store.GetValue(new(Media,3),out var duration)<0)return;
            try
            {
                if(duration.DataType==VarEnum.VT_UI8)
                    seconds=ToSeconds(duration.uhVal/(double)TimeSpan.TicksPerSecond);
            }
            finally{PropVariantClear(ref duration);}
        });
        cancel.ThrowIfCancellationRequested();
        if(seconds==0)seconds=HeaderDuration(path);
        return new(title.Length>0?title:fallback,artist,album,seconds);
    }

    internal static byte[]? ReadArtwork(string path,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(!LocalMusicLibrary.IsReadableLocalFile(path))return null;
        if(IsOgg(path))return ReadVorbis(path,cancel,reader=>VorbisArtwork(reader.Tags,cancel));
        byte[]? bytes=null;
        WithProperties(path,store=>
        {
            if(store.GetValue(new(Summary,27),out var art)<0)return;
            try
            {
                var stream=art.pointerValue;
                if(art.DataType!=VarEnum.VT_STREAM || stream==0 || IStream_Size(stream,out var length)!=0 ||
                   length is <8 or >MaxCoverBytes)return;
                cancel.ThrowIfCancellationRequested();
                var data=new byte[length];
                if(IStream_Read(stream,data,data.Length)==0)bytes=data;
            }
            finally{PropVariantClear(ref art);}
        });
        return bytes;
    }

    private static bool IsOgg(string path)=>Path.GetExtension(path).ToUpperInvariant() is ".OGG" or ".OGA";

    // Use the same portable decoder even if Windows has no Ogg property handler.
    private static T? ReadVorbis<T>(string path,CancellationToken cancel,Func<VorbisReader,T?> read) where T:class
    {
        try
        {
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            using var reader=new VorbisReader(file,closeOnDispose:false);
            cancel.ThrowIfCancellationRequested();
            var value=read(reader);
            cancel.ThrowIfCancellationRequested();
            return value;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or
            NotSupportedException or ArgumentException or InvalidOperationException or ArithmeticException or IndexOutOfRangeException)
        {return null;}
    }

    private static byte[]? VorbisArtwork(ITagData tags,CancellationToken cancel)
    {
        // METADATA_BLOCK_PICTURE is a base64-encoded FLAC picture block.
        // Never follow external image links. Prefer type 3 (front cover).
        byte[]? other=null;
        foreach(string value in tags.GetTagMulti("METADATA_BLOCK_PICTURE").Take(8))
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> block=DecodeTag(value);
            if(block.Length<32)continue;
            int kind=BinaryPrimitives.ReadInt32BigEndian(block);
            block=block[4..];
            if(!TakeField(ref block,out var mime) || mime.SequenceEqual("-->"u8) ||
               !TakeField(ref block,out _) || block.Length<20)continue;
            block=block[16..]; // width, height, color depth, indexed colors
            if(!TakeField(ref block,out var image) || image.Length is <8 or >MaxCoverBytes)continue;
            if(kind==3)return image.ToArray();
            other??=image.ToArray();
        }
        if(other!=null)return other;
        var legacy=DecodeTag(tags.GetTagSingle("COVERART",false));
        return legacy is {Length:>=8 and <=MaxCoverBytes}?legacy:null;
    }

    private static byte[]? DecodeTag(string value)
    {
        if(string.IsNullOrEmpty(value) || value.Length>(MaxCoverBytes+65536)*4/3)return null;
        // NVorbis 0.10.5 strips trailing '=' while splitting comment fields.
        if(value.Length%4!=0)value=value.PadRight((value.Length+3)&~3,'=');
        try{return Convert.FromBase64String(value);}
        catch(FormatException){return null;}
    }

    private static bool TakeField(ref ReadOnlySpan<byte> block,out ReadOnlySpan<byte> field)
    {
        field=default;
        if(block.Length<4)return false;
        int length=BinaryPrimitives.ReadInt32BigEndian(block);
        if(length<0 || length>block.Length-4)return false;
        field=block.Slice(4,length);
        block=block[(4+length)..];
        return true;
    }

    private static int ToSeconds(double value)=>value is >0 and <=int.MaxValue
        ?Math.Max(1,(int)Math.Round(value,MidpointRounding.AwayFromZero)):0;

    // Shell handlers can be missing on Windows N. Do not decode audio or scan frames.
    private static int HeaderDuration(string path)
    {
        string ext=Path.GetExtension(path).ToLowerInvariant();
        if(ext is not (".flac" or ".wav" or ".aif" or ".aiff"))return 0;
        try
        {
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(ext==".flac")
            {
                Span<byte> header=stackalloc byte[26];
                file.ReadExactly(header);
                if(!header[..4].SequenceEqual("fLaC"u8) || (header[4]&127)!=0)return 0;
                ulong info=BinaryPrimitives.ReadUInt64BigEndian(header[18..]);
                return ToSeconds((info&0xFFFFFFFFFUL)/(double)(info>>44));
            }
            using WaveStream reader=ext==".wav"?new WaveFileReader(file):new AiffFileReader(file);
            return ToSeconds(reader.TotalTime.TotalSeconds);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or
            InvalidDataException or NotSupportedException or OverflowException or DivideByZeroException){return 0;}
    }

    private static string Text(IPropertyStore store,PropertyKey key)
    {
        if(store.GetValue(key,out var value)<0)return "";
        try
        {
            if(value.DataType==VarEnum.VT_LPWSTR)return Clean(Marshal.PtrToStringUni(value.pointerValue));
            if(value.DataType!=(VarEnum.VT_VECTOR|VarEnum.VT_LPWSTR) || value.blobVal.Data==0)return "";
            var names=new List<string>();
            for(int i=0;i<Math.Min(value.blobVal.Length,16);i++)
            {
                var name=Clean(Marshal.PtrToStringUni(Marshal.ReadIntPtr(value.blobVal.Data,i*IntPtr.Size)));
                if(name.Length>0)names.Add(name);
            }
            return string.Join(", ",names);
        }
        finally{PropVariantClear(ref value);}
    }

    private static string Clean(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return "";
        return text[..Math.Min(text.Length,512)].Replace('\n',' ').Replace('\r',' ').Trim();
    }

    private static void WithProperties(string path,Action<IPropertyStore> read)
    {
        try
        {
            // GPS_HANDLERPROPERTIESONLY requests the file handler itself in read-only mode.
            var iid=typeof(IPropertyStore).GUID;
            if(SHGetPropertyStoreFromParsingName(path,0,1,iid,out var store)<0 || store==null)return;
            try{read(store);}
            finally{Marshal.ReleaseComObject(store);}
        }
        catch(Exception ex) when(ex is COMException or IOException or UnauthorizedAccessException or NotSupportedException){}
    }

    [ComImport,Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index,out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key,out PropVariant value);
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int SHGetPropertyStoreFromParsingName(string path,nint context,uint flags,in Guid iid,out IPropertyStore? store);
    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("shlwapi.dll")]
    private static extern int IStream_Size(nint stream,out long length);
    [DllImport("shlwapi.dll")]
    private static extern int IStream_Read(nint stream,[Out] byte[] bytes,int count);
}
