namespace RadioMixer.Services;

// Sole owner of an authorized HTTP response. Exactly one producer reads the body.
// Each read has a fresh idle deadline, independent of how long the song lasts.
internal sealed class ProgressiveSource : Stream, IPlaybackTransfer
{
    private HttpResponseMessage? _response;
    private Stream? _body;
    private readonly CancellationTokenSource _stop;
    private readonly long? _expected;
    private readonly int _maximum;
    private readonly Func<bool>? _stillOwner;
    private long _received;
    private int _disposed;
    private bool _end;
    public CancellationToken Token {get;}
    public long Received=>Interlocked.Read(ref _received);
    internal bool Flac {get;}

    internal ProgressiveSource(HttpResponseMessage response,CancellationToken ct,Func<bool>? stillOwner)
    {
        var type=response.Content.Headers.ContentType?.MediaType;
        Flac=string.Equals(type,"audio/flac",StringComparison.OrdinalIgnoreCase);
        if(!Flac && !string.Equals(type,"audio/mp4",StringComparison.OrdinalIgnoreCase))
            throw new HumanError(Loc.T("UnsupportedAudioStreamFormat"));
        _maximum=Flac?PlaybackBuffer.FullFlacSizeLimit:PlaybackBuffer.FullSizeLimit;
        _expected=response.Content.Headers.ContentLength;
        if(_expected is <=0 || _expected>_maximum || (!Flac && _expected==null))
            throw new HumanError(Loc.T("UnsupportedTrackSize"));
        _response=response;
        _stillOwner=stillOwner;
        _stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        Token=_stop.Token;
    }

    private void CloseResponse()
    {
        Interlocked.Exchange(ref _response,null)?.Dispose();
        _body=null;
    }
    private void CheckAccount()
    {
        if(_stillOwner?.Invoke()==false)throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
    }
    public void Cancel()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0)return;
        try{_stop.Cancel();}
        finally{CloseResponse();}
    }

    public async Task Finish(Task completion)
    {
        try
        {
            await completion.ConfigureAwait(false);
            Token.ThrowIfCancellationRequested();
            if(!_end)throw new InvalidDataException(Loc.T("AudioTransferIncomplete"));
        }
        finally{CloseResponse();}
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
    {
        Token.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        CheckAccount();
        if(_end || buffer.Length==0)return 0;
        using var step=CancellationTokenSource.CreateLinkedTokenSource(Token,cancellationToken);
        step.CancelAfter(TimeSpan.FromSeconds(20));
        using var close=step.Token.UnsafeRegister(static value=>((ProgressiveSource)value!).CloseResponse(),this);
        try
        {
            var body=_body??=await (_response??throw new OperationCanceledException(Token))
                .Content.ReadAsStreamAsync(step.Token).ConfigureAwait(false);
            long remaining=(_expected??_maximum)-_received;
            int n=await body.ReadAsync(buffer[..(int)Math.Min(buffer.Length,remaining+1)],step.Token).ConfigureAwait(false);
            step.Token.ThrowIfCancellationRequested();
            CheckAccount();
            if(n>remaining || (n==0 && (_received==0 || (_expected!=null && remaining!=0))))
                throw new InvalidDataException(Loc.T("IncompleteOrOversizedStream"));
            if(n==0)_end=true;
            else Interlocked.Add(ref _received,n);
            return n;
        }
        catch(Exception) when(step.IsCancellationRequested)
        {
            Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException(Loc.T("TransferInterrupted"));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if(disposing){Cancel();_stop.Dispose();}
        base.Dispose(disposing);
    }
    public override bool CanRead=>!Token.IsCancellationRequested;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>_expected??throw new NotSupportedException();
    public override long Position {get=>Received;set=>throw new NotSupportedException();}
    public override void Flush(){ }
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
