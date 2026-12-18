using System.Net;
using RadioMixer.Personal;
using System.Security.Cryptography;
using System.Text.Json;

namespace RadioMixer.Services;

internal sealed record PersonalStatus(string State,string Name,string Message,string Code,bool WriteEnabled=false);
internal sealed class PersonalHost : IDisposable
{
    private sealed record Session(MixerApi Api, PersonalRuntime Runtime) : IDisposable
    {
        public void Dispose()
        {
            Api.Dispose();
            Runtime.Dispose();
        }
    }

    private readonly object _sync=new();
    private readonly SemaphoreSlim _gate=new(1,1);
    private readonly Func<string,CancellationToken,Task<PersonalRuntime>> _open;
    private Func<string?>? _brokerAuth;
    private Func<HttpMethod,Uri,string?,BrokerAuthHeaders?>? _brokerHeaders;
    private Session? _session;
    private bool _disposed;

    internal PersonalHost(Func<string?>? brokerAuth=null)
    {
        _brokerAuth=brokerAuth;
        _open=(secret,ct)=>PersonalRuntime.OpenAsync(secret,ResolveBrokerHeaders,ct);
    }

    internal PersonalHost(Func<HttpMethod,Uri,string?,BrokerAuthHeaders?> brokerHeaders)
    {
        _brokerHeaders=brokerHeaders;
        _open=(secret,ct)=>PersonalRuntime.OpenAsync(secret,ResolveBrokerHeaders,ct);
    }

    internal PersonalHost(Func<string,CancellationToken,Task<PersonalRuntime>> open,Func<string?>? brokerAuth=null)
    {
        _brokerAuth=brokerAuth;
        _open=open;
    }

    private BrokerAuthHeaders? ResolveBrokerHeaders(HttpMethod method,Uri url,string? dpopNonce)
    {
        if(Volatile.Read(ref _brokerHeaders) is {} provider)
            return provider(method,url,dpopNonce);
        string? bearer=Volatile.Read(ref _brokerAuth)?.Invoke();
        return string.IsNullOrWhiteSpace(bearer)?null:new BrokerAuthHeaders("Bearer",bearer.Trim(),null);
    }

    internal void SetBrokerAuth(Func<string?>? brokerAuth)=>Volatile.Write(ref _brokerAuth,brokerAuth);
    internal void SetBrokerHeaders(Func<HttpMethod,Uri,string?,BrokerAuthHeaders?>? brokerHeaders)=>Volatile.Write(ref _brokerHeaders,brokerHeaders);

    internal static bool HasSavedProfile => PersonalRuntime.HasSavedProfile;

    // Public capability only. This never starts a device login or touches an account.
    public static async Task<bool?> Published(CancellationToken ct)
    {
        var overrides=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"RadioMixer","TidalClient.json");
        if(File.Exists(overrides))return null;
        string protectedOrigin=Endpoints.Protected;
        if(string.IsNullOrEmpty(protectedOrigin))return false;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        using var server=new MixerApi(protectedOrigin);
        try {return (await server.Call("/launcher/tidal/config",limit.Token)).Str("method") is "pkce" or "device";}
        catch(HttpRequestException ex)when(ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.ServiceUnavailable)
        {return false;}
        catch(Exception ex)when(ex is HttpRequestException or JsonException or OperationCanceledException or HumanError)
        {return null;}
    }
    public async Task<MixerApi> Start(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock(_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed,this);
                if(_session!=null)return _session.Api;
            }
            // Profile I/O and DPAPI are deliberately kept off the UI thread.
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            string secret=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var runtime=await Task.Run(()=>_open(secret,timeout.Token),timeout.Token).ConfigureAwait(false);
            MixerApi? api=null;
            try
            {
                api=new MixerApi(Endpoints.Personal,secret,runtime.CreateHandler());
                lock(_sync)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(_disposed,this);
                    _session=new Session(api,runtime);
                }
                return api;
            }
            catch {api?.Dispose();runtime.Dispose();throw;}
        }
        catch(PersonalProfileBusy)
        {throw new HumanError(Loc.T("TidalLocalConnectionUnavailable"));}
        catch(IOException) when(DesktopProfile.IsPrivate)
        {throw new HumanError(Loc.T("LocalServiceBusy"));}
        finally { _gate.Release(); }
    }

    public async Task<PersonalStatus> Query(bool login,CancellationToken ct,bool upgrade=false)
    {
        var api=await Start(ct);
        var r=await api.Call(upgrade?"/personal/write-consent":login?"/personal/login":"/personal/status",ct,login||upgrade?HttpMethod.Post:HttpMethod.Get);
        var writeEnabled=r.Yes("writeEnabled");
        var rawName=Format.SafeTitle(r.Str("displayName","TIDAL"),80);
        var country=Format.SafeTitle(r.Str("countryCode"),4).ToUpperInvariant();
        var displayName=country.Length==2 && !rawName.EndsWith("("+country+")",StringComparison.OrdinalIgnoreCase)
            ? $"{rawName} ({country})" : rawName;
        var status=new PersonalStatus(r.Str("state"),displayName,Loc.Message(Format.SafeTitle(r.Str("message"),230)),Format.SafeTitle(r.Str("userCode"),20),writeEnabled);
        if(status.State=="connected")
        {
            string key=r.Str("libraryKey");
            if(key.Length!=32||!key.All(char.IsAsciiHexDigit))throw new HumanError(Loc.T("TidalConnectionFailed"));
            api.SetPersonal(status.Name,key,r.Yes("libraryOnly"),r.Yes("searchEnabled"),r.Yes("playbackRequested"),writeEnabled);
        }
        return status;
    }
    // A previous login finishing late must not tear down a newly linked account.
    public void Release(MixerApi? owner)
    {
        Session? current;
        lock(_sync)
        {
            current=_session;
            if(current==null || !ReferenceEquals(current.Api,owner))return;
            _session=null;
        }
        current.Dispose();
    }

    public void Dispose()
    {
        Session? current;
        lock(_sync)
        {
            _disposed=true;
            current=_session;
            _session=null;
        }
        current?.Dispose();
    }
}
