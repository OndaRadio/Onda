using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace RadioMixer.Services;

// Fast-start AAC only. Media Foundation treats a short Read as EOF and probes
// 256 KiB at startup. Expose a complete, immutable prefix until that much is
// buffered. Thereafter use one seekable view over the growing HTTP body,
// except when seeking inside a partially buffered stream.
internal sealed class ProgressiveAacReader : WaveStream
{
    private const int Probe=256*1024, StartBytes=16384;
    private readonly object _dataGate=new(),_readGate=new();
    private readonly ProgressiveSource _source;
    private readonly byte[] _data;
    private readonly TaskCompletionSource _ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenRegistration _interrupt;
    private int _available,_viewSize;
    private ExceptionDispatchInfo? _failure;
    private volatile bool _disposed;
    private PlaybackBuffer.AacReader? _decoder;
    private View? _view;
    private long _position,_seek=-1,_seekBase,_length;
    private bool Seeking=>Interlocked.Read(ref _seek)>=0;
    private WaveFormat _format=null!;
    internal Task Completion {get;}
    public override WaveFormat WaveFormat=>_format;
    public override long Length=>_length;
    public override bool CanSeek=>!_disposed;
    public override long Position
    {
        get=>Interlocked.Read(ref _seek) is >=0 and var target?target:Interlocked.Read(ref _position);
        set
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            int align=WaveFormat.BlockAlign;
            Interlocked.Exchange(ref _seek,Math.Clamp(value,0,Length)/align*align);
            lock(_dataGate)Monitor.PulseAll(_dataGate);
        }
    }

    private ProgressiveAacReader(ProgressiveSource source)
    {
        _source=source;
        _data=new byte[checked((int)source.Length)];
        _interrupt=source.Token.Register(()=>{lock(_dataGate)Monitor.PulseAll(_dataGate);});
        Completion=Task.Run(Receive);
    }

    internal static async Task<ProgressiveAacReader> OpenAsync(ProgressiveSource source)
    {
        var reader=new ProgressiveAacReader(source);
        try
        {
            await reader._ready.Task.ConfigureAwait(false);
            await Task.Run(()=>reader.OpenView(),source.Token).ConfigureAwait(false);
            source.Token.ThrowIfCancellationRequested();
            return reader;
        }
        catch
        {
            reader.Dispose();
            try{await reader.Completion.ConfigureAwait(false);}catch{ }
            throw;
        }
    }

    private static InvalidDataException Invalid()=>new(Loc.T("AacProgressiveStartUnavailable"));
    private int StartupThreshold(int available)
    {
        int offset=0;
        bool metadata=false;
        while(available-offset>=8)
        {
            var box=_data.AsSpan(offset,available-offset);
            var kind=box.Slice(4,4);
            if(offset==0 && !kind.SequenceEqual("ftyp"u8))throw Invalid();
            ulong size=BinaryPrimitives.ReadUInt32BigEndian(box);
            int header=8;
            if(size==1)
            {
                if(box.Length<16)return 0;
                size=BinaryPrimitives.ReadUInt64BigEndian(box[8..]);
                header=16;
            }
            else if(size==0)size=(ulong)(_data.Length-offset);
            if(size<(ulong)header || size>(ulong)(_data.Length-offset))throw Invalid();
            if(kind.SequenceEqual("moov"u8))metadata=true;
            if(kind.SequenceEqual("mdat"u8))
            {
                if(!metadata || size==(ulong)header)throw Invalid();
                return Math.Min(_data.Length,offset+header+StartBytes);
            }
            offset+=(int)size;
        }
        return 0;
    }

    private async Task Receive()
    {
        var scratch=new byte[32768];
        int threshold=0;
        try
        {
            while(true)
            {
                int n=await _source.ReadAsync(scratch.AsMemory(),_source.Token).ConfigureAwait(false);
                lock(_dataGate)
                {
                    _source.Token.ThrowIfCancellationRequested();
                    if(n==0)
                    {
                        if(threshold==0 || _available!=_data.Length)throw Invalid();
                        PlaybackBuffer.ValidateMp4(_data,_source.Token);
                        _ready.TrySetResult();
                        Monitor.PulseAll(_dataGate);
                        return;
                    }
                    Buffer.BlockCopy(scratch,0,_data,_available,n);
                    _available+=n;
                    if(threshold==0)threshold=StartupThreshold(_available);
                    if(threshold>0 && _available>=threshold)_ready.TrySetResult();
                    Monitor.PulseAll(_dataGate);
                }
            }
        }
        catch(Exception ex)
        {
            lock(_dataGate)
            {
                _failure=ExceptionDispatchInfo.Capture(ex);
                _ready.TrySetException(ex);
                Monitor.PulseAll(_dataGate);
            }
            throw;
        }
        finally{Array.Clear(scratch);}
    }

    private sealed class View(ProgressiveAacReader source,int length) : Stream
    {
        private volatile bool _closed;
        internal bool Closed=>_closed;
        public override long Position {get;set;}
        public override long Length=>length;
        public override bool CanRead=>true;
        public override bool CanWrite=>false;
        public override bool CanSeek=>true;
        public override void Flush(){ }
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)
        {
            long next=checked(offset+(origin switch
            {
                SeekOrigin.Begin=>0, SeekOrigin.Current=>Position, SeekOrigin.End=>Length,
                _=>throw new ArgumentOutOfRangeException(nameof(origin))
            }));
            if(next<0)throw Invalid();
            return Position=next;
        }
        public override int Read(byte[] buffer,int offset,int count)
        {
            ValidateBufferArguments(buffer,offset,count);
            if(Position>=Length || count==0)return 0;
            int size=(int)Math.Min(count,Length-Position);
            lock(source._dataGate)
            {
                while(true)
                {
                    if(_closed)return 0;
                    source._source.Token.ThrowIfCancellationRequested();
                    source._failure?.Throw();
                    if(source._available>=Position+size)break;
                    // Interrupt only this pending MF read, leaving HTTP alive.
                    if(source.Seeking){_closed=true;return 0;}
                    Monitor.Wait(source._dataGate);
                }
                Buffer.BlockCopy(source._data,(int)Position,buffer,offset,size);
                Position+=size;
                return size;
            }
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing)
            {
                lock(source._dataGate){_closed=true;Monitor.PulseAll(source._dataGate);}
            }
            base.Dispose(disposing);
        }
    }

    // A seek uses a snapshot of the buffered bytes. Release the old view before
    // closing its decoder so an asynchronous MF prefetch cannot wait for HTTP.
    // When resuming the growing view, repeat the same seek and discard exactly
    // the PCM already emitted since it. MF rounds seeks to AAC frame boundaries.
    private void OpenView(bool resume=true)
    {
        int count;
        lock(_dataGate)
        {
            _failure?.Throw();
            count=resume && _available>=Probe?_data.Length:_available;
        }
        _view?.Dispose();
        _decoder?.Dispose();
        _view=new View(this,count);
        _decoder=new PlaybackBuffer.AacReader(_view);
        _viewSize=count;
        if(_format==null)
        {
            _format=_decoder.WaveFormat;
            _length=_decoder.Length;
        }
        else if(!_format.Equals(_decoder.WaveFormat) || _length!=_decoder.Length)throw Invalid();
        if(!resume || _position==0)return;
        if(_seekBase!=0)_decoder.Position=_seekBase;
        var discard=new byte[32768];
        try
        {
            for(long remaining=_position-_seekBase;remaining>0;)
            {
                _source.Token.ThrowIfCancellationRequested();
                int n=ReadDecoded(discard,0,(int)Math.Min(remaining,discard.Length));
                if(Seeking)return;
                if(n==0)throw Invalid();
                remaining-=n;
            }
        }
        finally{Array.Clear(discard);}
    }

    private int ReadDecoded(byte[] buffer,int offset,int count)
    {
        try{return _decoder!.Read(buffer,offset,count);}
        // MF can report E_UNEXPECTED after we interrupted a waiting read for
        // a new seek. The replaced view alone may discard that stale result.
        catch(COMException) when(_view!.Closed && Seeking){return 0;}
    }

    public override int Read(byte[] buffer,int offset,int count)
    {
        ValidateBufferArguments(buffer,offset,count);
        lock(_readGate)
        {
            if(_disposed || count==0)return 0;
            int written=0;
            while(written<count)
            {
                _source.Token.ThrowIfCancellationRequested();
                int available;
                lock(_dataGate){_failure?.Throw();available=_available;}
                long target=Interlocked.Read(ref _seek);
                if(target>=0)
                {
                    // A long view exposes the final stream length even while some
                    // bytes are pending. Keep the seek replaceable in that state
                    // instead of blocking the output in a Media Foundation read.
                    if(available<_data.Length && target*(double)_data.Length>available*(double)Length)break;
                    if(Interlocked.CompareExchange(ref _seek,-1,target)!=target)continue;
                    if(available<_data.Length || _viewSize<_data.Length || _view!.Closed)OpenView(resume:false);
                    _decoder!.Position=target;
                    _position=_seekBase=target;
                }
                // Resume the growing view promptly once a held response moves,
                // keeping replay bounded even after a seek late in a long song.
                else if(_viewSize>=Probe && available>_viewSize)OpenView();
                int n=ReadDecoded(buffer,offset+written,count-written);
                if(Seeking)continue;
                if(n==0)
                {
                    if(_viewSize==_data.Length)return written;
                    if(available<_data.Length && available-_viewSize<StartBytes)break;
                    OpenView();
                    continue;
                }
                _position+=n;
                written+=n;
            }
            if(written<count)Array.Clear(buffer,offset+written,count-written);
            return count;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if(disposing)
        {
            _source.Cancel();
            lock(_readGate)
            {
                if(_disposed)return;
                _disposed=true;
                _interrupt.Dispose();
                try{_view?.Dispose();}
                finally
                {
                    try{_decoder?.Dispose();}
                    finally
                    {
                        lock(_dataGate)Array.Clear(_data);
                    }
                }
            }
        }
        base.Dispose(disposing);
    }
}
