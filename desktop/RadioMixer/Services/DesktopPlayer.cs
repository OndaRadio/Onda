using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RadioMixer.Services;

/// Un'unica uscita Windows per il sito e per il profilo TIDAL attivo.
internal sealed class DesktopPlayer : IDisposable
{
    // The device is replaceable, while the decoder, transfer and volume
    // belong to the song. A retiring WASAPI thread may still be waiting
    // for a progressive read. Never let a second thread read that decoder.
    private sealed class OutputFeed(IWaveProvider source):IWaveProvider
    {
        private volatile bool _retired;
        public WaveFormat WaveFormat {get;}=source.WaveFormat;
        public void Retire()=>_retired=true;
        public int Read(byte[] buffer,int offset,int count)
        {
            if(_retired)return 0;
            if(!Monitor.TryEnter(source))
            {
                Array.Clear(buffer,offset,count);
                return count;
            }
            try{return _retired?0:source.Read(buffer,offset,count);}
            finally{Monitor.Exit(source);}
        }
    }

    private sealed record Route(IAudioSink Sink,OutputFeed Feed);
    private readonly IAudioOutputs _devices;
    private IDisposable? _listener;
    private IWaveProvider? _samples;
    private Route? _output;
    private int _requests,_changeSignal;
    private bool _paused,_atEnd,_disposed,_switching,_refreshAfterSwitch,_systemOnly;
    public string PreferredOutputId {get;private set;}="";
    private string RequestedOutputId=>_systemOnly?"":PreferredOutputId;
    public AudioEndpoint? CurrentOutput=>_output?.Sink.Endpoint;
    public event Action? OutputChanged;
    public event Action? OutputUnavailable;
    public DesktopPlayer():this(new WindowsAudioOutputs()){}
    internal DesktopPlayer(IAudioOutputs devices)=>_devices=devices;
    public void RestoreOutput(string id)=>PreferredOutputId=id;
    public Task<AudioOutputList> AudioOutputsAsync()=>Task.Run(_devices.Read);
    public void UseSystemOutput(bool force)
    {
        if(_disposed || _systemOnly==force)return;
        // The game owns its own mixer. Never overwrite the desktop choice
        // when switching temporarily to the system endpoint.
        _systemOnly=force;
        _requests++;
        _switching=_refreshAfterSwitch=false;
        if(_samples!=null)DevicesChanged();
    }
    private sealed class StoppableSampleProvider(ISampleProvider inner) : ISampleProvider
    {
        private int _stopped;
        public WaveFormat WaveFormat => inner.WaveFormat;
        public void Stop() => Volatile.Write(ref _stopped, 1);
        public int Read(float[] buffer, int offset, int count) =>
            Volatile.Read(ref _stopped) != 0 ? 0 : inner.Read(buffer, offset, count);
    }
    private WaveStream? _decoder;
    private PlaybackBuffer? _source;
    private PersonalStream? _personal;
    private StoppableSampleProvider? _personalGate;
    private VolumeSampleProvider? _volume;
    private readonly System.Windows.Threading.Dispatcher _dispatcher=System.Windows.Threading.Dispatcher.CurrentDispatcher;
    public event Action? Ended;
    public event Action<Exception>? Failed;
    public bool IsPlaying => !_paused && _output?.Sink.PlaybackState==PlaybackState.Playing;
    // An initialized replacement for a paused player has not started yet.
    public bool IsFinishing => _atEnd || !_paused && _output?.Sink.PlaybackState==PlaybackState.Stopped;
    public bool Open => _decoder!=null||_personal!=null;
    public bool CanSeek => _decoder?.CanSeek==true;
    public string Quality => _personal?.Quality ?? _source?.Quality ?? "";
    public long Position=>_decoder==null?(_personal?.Position??0):(long)Math.Clamp(_decoder.CurrentTime.TotalMilliseconds,0,Duration);
    public long Duration=>_decoder==null?(_personal?.Duration??0):Math.Clamp((long)_decoder.TotalTime.TotalMilliseconds,0,_source!.LimitMs);
    public void Start(IDisposable data,double volume,long startMs=0)
    {
        try{Close();}catch{data.Dispose();throw;}
        bool openingDevice=false;
        try
        {
            ISampleProvider input;
            if(data is PersonalStream stream)
            {
                _personal=stream;
                input=_personalGate=new StoppableSampleProvider(stream);
            }
            else if(data is PlaybackBuffer audio)
            {
                _source=audio;
                _decoder=audio.OpenDecoder();
                // Seek before WASAPI requests its very first buffer. Progressive
                // readers hold this position while the corresponding data arrives.
                if(startMs>0 && _decoder.CanSeek && Duration>0)
                    _decoder.CurrentTime=TimeSpan.FromMilliseconds(Math.Min(startMs,Duration-1));
                input=_decoder.ToSampleProvider();
            }
            else{data.Dispose();throw new HumanError(Loc.T("UnknownAudioFormat"));}
            _volume=new VolumeSampleProvider(input) { Volume=(float)VolumeScale.Sanitize(volume,0.5) };
            openingDevice=true;
            _samples=_volume.ToWaveProvider();
            try{_listener??=_devices.Watch(DevicesChanged);}
            catch(Exception)
            {
                // Some drivers reject registration. Only poll in that case,
                // and only enumerate devices while there is a loaded song.
                _listener=new System.Threading.Timer(_=>
                {
                    if(Volatile.Read(ref _samples)!=null)DevicesChanged();
                },null,1500,1500);
            }
            _output=OpenPreferred(_samples);
            _output.Sink.Play();
            OutputChanged?.Invoke();
            if(_source is {Progressive:true} source)_=ObserveTransfer(source);
        }
        catch(HumanError){Close();throw;}
        catch(Exception ex)
        {
            Close();
            throw new HumanError(openingDevice
                ? Loc.F("OutputDeviceError",ex.HResult)
                : Loc.F("AudioReadError",ex.HResult));
        }
    }
    private Route OpenOutput(string id,IWaveProvider samples)
    {
        var feed=new OutputFeed(samples);
        var route=new Route(_devices.Open(id,feed),feed);
        route.Sink.Stopped+=error=>OutputStopped(route,error);
        return route;
    }

    private Route OpenPreferred(IWaveProvider samples)
    {
        try{return OpenOutput(RequestedOutputId,samples);}
        catch(Exception) when(RequestedOutputId.Length>0){return OpenOutput("",samples);}
    }

    private static void Release(Route? route,bool background=false)
    {
        if(route==null)return;
        route.Feed.Retire();
        void DisposeSink()
        {
            try{route.Sink.Dispose();}
            catch(Exception ex) when(ex is InvalidOperationException or COMException){}
        }
        // WASAPI Stop joins the playback thread. A switch must not block
        // the UI behind a network-backed AAC read.
        if(background)_=Task.Run(DisposeSink);
        else DisposeSink();
    }

    public async Task<bool> SelectOutputAsync(string id)
    {
        if(_disposed || _systemOnly)return false;
        int ticket=++_requests;
        _switching=true;
        try
        {
            if(_samples is {} samples && !IsFinishing)
            {
                var next=await Task.Run(()=>OpenOutput(id,samples));
                if(ticket!=_requests || !ReferenceEquals(_samples,samples) || IsFinishing)
                {
                    Release(next,true);
                    if(ticket!=_requests)return false;
                }
                else ReplaceOutput(next);
            }
            PreferredOutputId=id;
            OutputChanged?.Invoke();
            return true;
        }
        catch(Exception){return false;}
        finally
        {
            if(ticket==_requests)
            {
                _switching=false;
                if(_refreshAfterSwitch){_refreshAfterSwitch=false;DevicesChanged();}
            }
        }
    }

    private void ReplaceOutput(Route next)
    {
        var previous=_output;
        bool pausedPrevious=false;
        try
        {
            if(previous!=null && !_paused){previous.Sink.Pause();pausedPrevious=true;}
            _output=next;
            if(!_paused)next.Sink.Play();
        }
        catch
        {
            _output=previous;
            Release(next,true);
            if(pausedPrevious)previous!.Sink.Play();
            throw;
        }
        Release(previous,true);
    }

    private void DevicesChanged()
    {
        if(_dispatcher.HasShutdownStarted)return;
        int signal=Interlocked.Increment(ref _changeSignal);
        _=_dispatcher.InvokeAsync(async()=>
        {
            await Task.Delay(180);
            if(signal!=Volatile.Read(ref _changeSignal) || _disposed || _samples==null || IsFinishing)return;
            if(_switching){_refreshAfterSwitch=true;return;}
            await RefreshOutputAsync();
        });
    }

    private async Task RefreshOutputAsync()
    {
        if(_samples is not {} samples)return;
        var ticket=++_requests;
        bool Current()=>ticket==_requests && ReferenceEquals(samples,_samples) && !IsFinishing;
        try
        {
            var available=await AudioOutputsAsync();
            if(!Current())return;
            var system=available.Find("");
            var desired=available.Find(RequestedOutputId)??system;
            if(CurrentOutput is {} live && live.Id==desired?.Id)return;
            if(desired!=null)
            {
                // A just-invalidated endpoint can still appear in the list.
                // Retry the default only if there is no working route left.
                bool fallback=system!=null && desired.Id!=system.Id &&
                    (CurrentOutput is not {} active || available.Find(active.Id)==null);
                var next=await Task.Run(()=>
                {
                    try{return OpenOutput(desired.Id,samples);}
                    catch(Exception) when(fallback){return OpenOutput("",samples);}
                });
                if(!Current()){Release(next,true);return;}
                ReplaceOutput(next);
                OutputChanged?.Invoke();
                return;
            }
        }
        catch(Exception)
        {
            // An enumeration failure alone is not evidence that a functioning
            // device is gone. Keep it until WASAPI reports the loss.
            if(!Current() || _output!=null)return;
        }
        if(!Current())return;
        var unavailable=_output;
        _output=null;
        _paused=true;
        Release(unavailable,true);
        OutputUnavailable?.Invoke();
    }

    private void OutputStopped(Route route,Exception? failure)
    {
        if(_dispatcher.HasShutdownStarted)return;
        _=_dispatcher.InvokeAsync(()=>
        {
            if(!ReferenceEquals(route,_output))return;
            // AUDCLNT_E_DEVICE_INVALIDATED / SERVICE_NOT_RUNNING /
            // RESOURCES_INVALIDATED. A device loss is not the end of a song.
            if(failure!=null && (uint)failure.HResult is 0x88890004 or 0x88890010 or 0x88890026)
            {
                _output=null;
                Release(route,true);
                DevicesChanged();
                return;
            }
            if(failure!=null){Finish(failure);return;}
            _atEnd=true;
            if(_source is not {Progressive:true} source || source.Completion.IsCompletedSuccessfully)Finish(null);
        });
    }

    // Observe the transfer once per song, also while paused or after switching
    // devices. EOF may arrive before the last HTTP request is confirmed.
    private async Task ObserveTransfer(PlaybackBuffer source)
    {
        Exception? error=null;
        try{await source.Completion.ConfigureAwait(false);}
        catch(Exception ex){error=ex;}
        if(_dispatcher.HasShutdownStarted)return;
        _=_dispatcher.InvokeAsync(()=>
        {
            if(ReferenceEquals(source,_source) && (error!=null || _atEnd))Finish(error);
        });
    }

    private void Finish(Exception? error)
    {
        Close();
        if(error==null)Ended?.Invoke();else Failed?.Invoke(error);
    }
    public void Volume(double value){if(_volume!=null)_volume.Volume=(float)VolumeScale.Sanitize(value,0.5);}
    public void Toggle()
    {
        if(_samples==null || IsFinishing)return;
        if(IsPlaying){_output!.Sink.Pause();_paused=true;return;}
        if(_output==null)
        {
            try{_output=OpenPreferred(_samples);}
            catch(Exception){OutputUnavailable?.Invoke();return;}
            OutputChanged?.Invoke();
        }
        try
        {
            _output.Sink.Play();
            _paused=false;
        }
        catch(Exception)
        {
            // A device selected during pause has never rendered a sample.
            // Release a failed endpoint so the next Play can open it afresh.
            var broken=_output;
            _output=null;
            _paused=true;
            Release(broken,true);
            OutputUnavailable?.Invoke();
        }
    }
    public void Seek(double fraction)
    {
        if(_decoder==null||!_decoder.CanSeek)return;
        _decoder.CurrentTime=TimeSpan.FromMilliseconds(Math.Clamp(fraction,0,.9999)*Duration);
    }
    public void Close()
    {
        _requests++;
        _paused=_atEnd=_switching=_refreshAfterSwitch=false;
        var samples=_samples;_samples=null;
        var old=_output;_output=null;_volume=null;
        _decoder=null;
        var source=_source;_source=null;
        var personal=_personal;_personal=null;
        var personalGate=_personalGate;_personalGate=null;
        try
        {
            source?.CancelTransfer();
            personalGate?.Stop();
            Release(old);
            // A retired route can still be leaving the shared reader.
            if(samples!=null)lock(samples){}
        }
        finally
        {
            // PlaybackBuffer possiede anche il reader e lo chiude dopo lo stop di WASAPI.
            try{source?.Dispose();}
            finally{personal?.Dispose();}
        }
    }
    public void Dispose()
    {
        _disposed=true;
        try{_listener?.Dispose();}catch(COMException){}
        _listener=null;
        Close();
    }
}
