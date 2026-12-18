using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace RadioMixer.Services;

internal sealed record AudioEndpoint(string Id,string Name);
internal sealed record AudioOutputList(IReadOnlyList<AudioEndpoint> Items,string DefaultId)
{
    public AudioEndpoint? Find(string id)=>Items.FirstOrDefault(e=>string.Equals(
        e.Id,string.IsNullOrEmpty(id)?DefaultId:id,StringComparison.OrdinalIgnoreCase));
}

internal interface IAudioOutputs
{
    AudioOutputList Read();
    IAudioSink Open(string id,IWaveProvider samples);
    IDisposable Watch(Action changed);
}

internal interface IAudioSink:IDisposable
{
    AudioEndpoint Endpoint {get;}
    PlaybackState PlaybackState {get;}
    event Action<Exception?>? Stopped;
    void Play();
    void Pause();
}

// Keep only stable endpoint IDs in the desktop profile. No system defaults,
// endpoint volume or device settings are changed by the player.
internal sealed class WindowsAudioOutputs:IAudioOutputs
{
    private static bool IsUnavailable(Exception ex)=>ex is COMException or InvalidOperationException
        or ArgumentException or NotSupportedException or UnauthorizedAccessException;
    private static AudioEndpoint Describe(MMDevice device)
    {
        string id=device.ID;
        string name;
        try{name=device.FriendlyName;}
        catch(Exception ex) when(IsUnavailable(ex)){name=device.DeviceFriendlyName;}
        return new AudioEndpoint(id,string.IsNullOrWhiteSpace(name)?id:name.ReplaceLineEndings(" ").Trim());
    }

    public AudioOutputList Read()
    {
        using var devices=new MMDeviceEnumerator();
        string preferred="";
        try
        {
            using var current=devices.GetDefaultAudioEndpoint(DataFlow.Render,Role.Console);
            preferred=current.ID;
        }
        catch(Exception ex) when(IsUnavailable(ex)){}
        var result=new List<AudioEndpoint>();
        var available=devices.EnumerateAudioEndPoints(DataFlow.Render,DeviceState.Active);
        for(int i=0;i<available.Count;i++)
        {
            try
            {
                using var endpoint=available[i];
                result.Add(Describe(endpoint));
            }
            // A USB or Bluetooth endpoint can disappear during enumeration.
            catch(Exception ex) when(IsUnavailable(ex)){}
        }
        return new AudioOutputList(result,preferred);
    }

    public IAudioSink Open(string id,IWaveProvider samples)
    {
        using var devices=new MMDeviceEnumerator();
        var endpoint=string.IsNullOrEmpty(id)?devices.GetDefaultAudioEndpoint(DataFlow.Render,Role.Console):devices.GetDevice(id);
        WasapiOut? output=null;
        try
        {
            if(endpoint.DataFlow!=DataFlow.Render || endpoint.State!=DeviceState.Active)
                throw new InvalidOperationException();
            var info=Describe(endpoint);
            output=new WasapiOut(endpoint,AudioClientShareMode.Shared,useEventSync:true,latency:120);
            output.Init(samples);
            return new Sink(info,endpoint,output);
        }
        catch
        {
            try{output?.Dispose();}finally{endpoint.Dispose();}
            throw;
        }
    }

    private sealed class Sink:IAudioSink
    {
        private readonly MMDevice _device;
        private readonly WasapiOut _output;
        public AudioEndpoint Endpoint {get;}
        public Sink(AudioEndpoint endpoint,MMDevice device,WasapiOut output)
        {
            Endpoint=endpoint;
            _device=device;
            _output=output;
            _output.PlaybackStopped+=OnStopped;
        }
        private void OnStopped(object? sender,StoppedEventArgs args)=>Stopped?.Invoke(args.Exception);
        public event Action<Exception?>? Stopped;
        public PlaybackState PlaybackState=>_output.PlaybackState;
        public void Play()=>_output.Play();
        public void Pause()=>_output.Pause();
        public void Dispose()
        {
            _output.PlaybackStopped-=OnStopped;
            try{_output.Dispose();}finally{_device.Dispose();}
        }
    }

    public IDisposable Watch(Action changed)=>new Listener(changed);

    // Callback threads only schedule work. In particular, do not access or
    // dispose any MMDevice or enumerate Windows endpoints inside a callback.
    private sealed class Listener:IMMNotificationClient,IDisposable
    {
        private readonly MMDeviceEnumerator _devices=new();
        private Action? _changed;
        public Listener(Action changed)
        {
            _changed=changed;
            try{Marshal.ThrowExceptionForHR(_devices.RegisterEndpointNotificationCallback(this));}
            catch{_devices.Dispose();throw;}
        }
        public void OnDefaultDeviceChanged(DataFlow flow,Role role,string id)
        {if(flow==DataFlow.Render && role is Role.Console or Role.Multimedia)Volatile.Read(ref _changed)?.Invoke();}
        public void OnDeviceStateChanged(string id,DeviceState state)=>Volatile.Read(ref _changed)?.Invoke();
        public void OnDeviceAdded(string id)=>Volatile.Read(ref _changed)?.Invoke();
        public void OnDeviceRemoved(string id)=>Volatile.Read(ref _changed)?.Invoke();
        public void OnPropertyValueChanged(string id,PropertyKey key){}
        public void Dispose()
        {
            if(Interlocked.Exchange(ref _changed,null)==null)return;
            try{_devices.UnregisterEndpointNotificationCallback(this);}
            finally{_devices.Dispose();}
        }
    }
}
