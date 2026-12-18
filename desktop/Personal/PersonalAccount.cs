using System.Security.Cryptography;
using System.Text;

namespace RadioMixer.Personal;

internal sealed record PersonalStatus(string State, string? DisplayName, string? CountryCode, string Message,
    bool PlaybackConfigured, string UserCode, string LibraryKey, bool LibraryOnly, bool SearchEnabled, bool PlaybackRequested, bool WriteEnabled = false);

internal sealed class PersonalAccount : IDisposable
{
    private readonly object _guard = new();
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly ILoginStore _store;
    private const string BrokerUnavailable =
        "Il servizio di accesso TIDAL personale non è configurato sul server. Puoi riprovare quando sarà attivo.";
    private const string BrokerAuthRequiredMessage =
        "Accedi prima con Google per collegare TIDAL";
    private const string BrokerForbiddenMessage =
        "Accesso al servizio TIDAL non autorizzato per questo account.";
    private readonly Func<ClientSettings>? _reload;
    private readonly Func<HttpMethod, Uri, string?, BrokerAuthHeaders?>? _brokerHeaders;
    private readonly HttpClient _http;
    private ClientSettings _settings;
    private DeviceLogin _device;
    private PkceClient? _pkceClient;
    private readonly Action<Uri> _open;
    private readonly Func<int, CancellationToken, Task> _wait;
    private CancellationTokenSource _session = new();
    private CancellationTokenSource? _pending;
    private bool _disposed;
    private SavedLogin? _saved;
    private ActiveLogin? _active;
    private string _state = "signed_out";
    private string _message = "Accedi a TIDAL nel browser.";
    private string _userCode = "";
    private string _grant = "";
    private long _until;
    private bool _fullConfirmed;
    // One in-memory outcome per connected v2 consent. A regular token rotation keeps it.
    private PlaybackAttempts? _playbackAttempts;
    internal PlaybackAttempts? PlaybackAttempts { get { lock (_guard) return _playbackAttempts; } }
    internal bool LibraryOnly { get { lock (_guard) return _pkceClient != null; } }
    internal bool SearchEnabled { get { lock (_guard) return _saved != null && (!_saved.LibraryOnly || _saved.PkceSearch); } }
    internal bool PlaybackRequested { get { lock (_guard) return _saved is { LibraryOnly: true, PkcePlayback: true }; } }
    internal bool WriteEnabled { get { lock (_guard) return _saved != null && (!_saved.LibraryOnly || _saved.PkceWrite); } }
    internal string[] MediaHosts { get { lock (_guard) return _pkceClient != null ? [] : _device.MediaHosts; } }
    internal CancellationToken Lifetime { get { lock (_guard) return _disposed ? new CancellationToken(canceled: true) : _session.Token; } }

    private DeviceLogin NewDevice(ClientSettings settings) =>
        new(settings, _http, settings.Broker != null ? _brokerHeaders : null);

    internal PersonalAccount(ClientSettings settings, ILoginStore store, HttpClient http, Action<Uri>? open = null,
        Func<int, CancellationToken, Task>? wait = null, Func<ClientSettings>? reload = null,
        Func<string?>? brokerAuth = null, Func<HttpMethod, Uri, string?, BrokerAuthHeaders?>? brokerHeaders = null)
    {
        _settings = settings;
        _http = http;
        _reload = reload;
        _brokerHeaders = brokerHeaders ?? DeviceLogin.WrapBearer(brokerAuth);
        _store = store;
        _device = NewDevice(settings);
        _open = open ?? DeviceLogin.OpenBrowser;
        _wait = wait ?? ((seconds, ct) => Task.Delay(TimeSpan.FromSeconds(seconds), ct));
        if (!settings.IsConfigured)
        {
            MissingSettings();
            return;
        }
        try
        {
            var saved = _store.Load();
            if (saved != null && saved.UserId > 0 &&
                saved.Refresh is { Length: > 0 and <= 8192 } && DeviceLogin.Country(saved.Country))
            {
                if (saved.LibraryOnly)
                {
                    _pkceClient = PkceClient.Restore(settings, saved);
                    if (_pkceClient == null) return;
                }
                else if (settings.PublicRegistrationOnly || saved.Binding != settings.Binding) return;
                _saved = saved;
                if (saved.LibraryOnly) _playbackAttempts = new();
                Set("connected", saved.LibraryOnly ? "Libreria TIDAL collegata."
                    : "Account TIDAL collegato.");
            }
        }
        catch (Exception) { Set("expired", "Autorizzazione locale non leggibile. Accedi di nuovo."); }
    }

    private void Set(string state, string message) => (_state, _message) = (state, message);

    private void MissingSettings() => Set("unconfigured", _settings.InvalidPublicFile
        ? "TidalClient.json non valido o non leggibile. Controlla clientId, scopes e mediaHosts, poi riprova."
        : "Il distributore deve configurare l’accesso TIDAL per questa build.");

    internal PersonalStatus Status()
    {
        lock (_guard) return new(_state, _saved?.DisplayName, _saved?.Country, _message,
            LibraryOnly ? PlaybackRequested && _fullConfirmed : _state != "unconfigured" && MediaHosts.Length != 0,
            _state == "pending" ? _userCode : "",
            _saved==null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_saved.Binding}|{_saved.UserId}")))[..32],
            LibraryOnly, SearchEnabled, PlaybackRequested, WriteEnabled);
    }

    internal async Task<PersonalStatus> LoginAsync(CancellationToken token, bool searchConsent = false)
    {
        CancellationTokenSource attempt;
        DeviceLogin flow;
        PkceClient? upgrade = null;
        lock (_guard)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pending != null) return Status();
            if (searchConsent)
            {
                if (_saved == null) throw new LocalFailure(401, "signed_out");
                if (_pkceClient == null || WriteEnabled) return Status();
                upgrade = _pkceClient;
                flow = _device;
            }
            else
            {
                if (_saved != null) return Status();
                // A new attempt can use corrected public settings. Never move a pending or active login to another client.
                if (_reload != null) _settings = _reload();
                _device = flow = NewDevice(_settings);
                _pkceClient = null;
                if (!_settings.IsConfigured) { MissingSettings(); return Status(); }
            }
            _pending = attempt = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
            Set("pending", "Verifica dell’accesso TIDAL in corso.");
        }
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, attempt.Token);
            var client = upgrade ?? await flow.ConfigureAsync(request.Token);
            if (client is { DeviceGrant: false })
            {
                await StartPkceAsync(client, attempt, request.Token);
                return Status();
            }
            if (client is { DeviceGrant: true })
            {
                if (!_settings.RequestDeviceLogin || !_settings.PublicRegistrationOnly)
                    throw new LocalFailure(503, "unconfigured");
                // Only use our application's public registration. An unavailable device grant
                // is terminal for this attempt. There is no second account or automatic retry.
                flow = new DeviceLogin(new(client.Id, PkceClient.ConsentScopes, [], null), _http);
            }
            var device = await flow.BeginAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            lock (_guard)
            {
                if (_pending != attempt) throw new OperationCanceledException();
                _pkceClient = client;
                _userCode = device.UserCode;
                Set("pending", "Conferma l’accesso nel browser.");
            }
            _open(device.Link);
            attempt.CancelAfter(TimeSpan.FromSeconds(device.ExpiresIn));
            _ = PollAsync(flow, device, attempt, client);
        }
        catch (LocalFailure e) when (e.Code is "broker_auth_required" or "broker_forbidden")
        {
            FailPendingBrokerAuth(attempt, e.Code);
        }
        catch (LocalFailure e) when (e.Code == "unconfigured")
        {
            Finish(attempt, null, "unconfigured", BrokerUnavailable);
        }
        catch (LocalFailure e) when (e.Code == "device_login_unavailable")
        {
            Finish(attempt, null, "error", "TIDAL non ha abilitato il collegamento dispositivo per ONDA. Il controllo si è fermato prima dell’accesso al tuo account.");
        }
        catch (LocalFailure e) when (e.Code == "invalid_scope")
        {
            Finish(attempt, null, "error", "TIDAL non ha accettato i permessi richiesti da ONDA per il collegamento dispositivo.");
        }
        catch (LocalFailure e) when (e.Code == "callback_unavailable")
        {
            Finish(attempt, null, "error", "La porta locale 18127 non è disponibile. Chiudi eventuali altri accessi TIDAL e riprova.");
        }
        catch (Exception)
        {
            Finish(attempt, null, "error", "Non riesco ad avviare il collegamento TIDAL. Controlla la rete e riprova.");
        }
        return Status();
    }

    private async Task StartPkceAsync(PkceClient client, CancellationTokenSource attempt, CancellationToken token)
    {
        var flow = new PkceLogin(client, _http);
        var callback = await PkceCallback.StartAsync(client, flow.State, token);
        try
        {
            lock (_guard)
            {
                token.ThrowIfCancellationRequested();
                if (_pending != attempt) throw new OperationCanceledException();
                _pkceClient = client;
                Set("pending", _saved == null ? "Conferma nel browser l’accesso alla libreria, ai preferiti e alle playlist TIDAL."
                    : "Conferma nel browser la sincronizzazione di preferiti e playlist con lo stesso account TIDAL.");
                attempt.CancelAfter(TimeSpan.FromMinutes(10));
                _open(flow.Link);
            }
        }
        catch { await callback.DisposeAsync(); throw; }
        _ = CompletePkceAsync(flow, callback, attempt);
    }

    private async Task CompletePkceAsync(PkceLogin flow, PkceCallback callback, CancellationTokenSource attempt)
    {
        try
        {
            string code;
            await using (callback) code = await callback.WaitAsync(attempt.Token);
            attempt.Token.ThrowIfCancellationRequested();
            var login = await flow.ExchangeAsync(code, attempt.Token);
            // A refresh of the current profile must not overwrite an upgrade that just completed.
            await _refresh.WaitAsync(attempt.Token);
            try { Finish(attempt, login, "connected", "Libreria TIDAL collegata."); }
            finally { _refresh.Release(); }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        { Finish(attempt, null, "expired", "Richiesta scaduta. Riprova dal launcher."); }
        catch (LocalFailure e) when (e.Code == "access_denied")
        { Finish(attempt, null, "signed_out", "Accesso TIDAL non autorizzato."); }
        catch (LocalFailure e) when (e.Code == "invalid_scope")
        { Finish(attempt, null, "error", "Verifica i permessi TIDAL per profilo, preferiti e playlist (collection.write, playlists.write)."); }
        catch (LocalFailure e) when (e.Code == "unconfigured")
        { Finish(attempt, null, "unconfigured", "TIDAL non riconosce la configurazione di accesso del launcher."); }
        catch (Exception)
        { Finish(attempt, null, "error", "Collegamento alla libreria TIDAL non riuscito. Riprova."); }
    }

    private async Task PollAsync(DeviceLogin flow, DeviceRequest device, CancellationTokenSource attempt,
        PkceClient? publicDevice)
    {
        try
        {
            int interval = device.Interval;
            int transientErrors = 0;
            var app = publicDevice == null ? null : new PkceLogin(publicDevice, _http);
            while (true)
            {
                await _wait(interval, attempt.Token);
                try
                {
                    var login = app == null ? await flow.PollAsync(device, attempt.Token) :
                        await app.PollDeviceAsync(device, attempt.Token);
                    attempt.Token.ThrowIfCancellationRequested();
                    await _refresh.WaitAsync(attempt.Token);
                    try { Finish(attempt, login, "connected", "Account TIDAL collegato."); }
                    finally { _refresh.Release(); }
                    return;
                }
                catch (LocalFailure ex) when (ex.Code is "authorization_pending" or "slow_down")
                {
                    transientErrors = 0;
                    if (ex.Code == "slow_down") interval = Math.Min(60, interval + 5);
                }
                catch (LocalFailure ex) when (ex.Code is "rate_limited" or "provider_unavailable" && ++transientErrors <= 4)
                {
                    interval = Math.Clamp(ex.RetryAfter > 0 ? Math.Max(interval, ex.RetryAfter) : interval + 2, 5, 30);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or LocalFailure { Code: "expired_token" })
        { Finish(attempt, null, "expired", "Richiesta scaduta. Riprova dal launcher."); }
        catch (LocalFailure ex) when (ex.Code == "access_denied")
        { Finish(attempt, null, "signed_out", "Accesso TIDAL annullato."); }
        catch (LocalFailure ex) when (ex.Code == "invalid_scope")
        { Finish(attempt, null, "error", "TIDAL non ha autorizzato i permessi del collegamento dispositivo."); }
        catch (LocalFailure ex) when (ex.Code is "broker_auth_required" or "broker_forbidden")
        { FailPendingBrokerAuth(attempt, ex.Code); }
        catch (LocalFailure ex) when (ex.Code == "unconfigured")
        { Finish(attempt, null, "unconfigured", BrokerUnavailable); }
        catch (Exception) { Finish(attempt, null, "error", "Collegamento TIDAL non riuscito. Riprova."); }
    }

    private void FailPendingBrokerAuth(CancellationTokenSource attempt, string code)
    {
        lock (_guard)
        {
            if (attempt == _pending && !_disposed)
            {
                Reset(clearStored: false);
                Set(code == "broker_auth_required" ? "auth_required" : "error",
                    code == "broker_auth_required" ? BrokerAuthRequiredMessage : BrokerForbiddenMessage);
            }
        }
        attempt.Dispose();
    }

    private void Finish(CancellationTokenSource attempt, ActiveLogin? login, string state, string message)
    {
        lock (_guard)
        {
            if (attempt != _pending) { attempt.Dispose(); return; }
            if (attempt.IsCancellationRequested)
            { login = null; state = "expired"; message = "Richiesta scaduta. Riprova dal launcher."; }
            if (_saved != null)
            {
                if (login != null && (login.Saved.UserId != _saved.UserId || login.Saved.Binding != _saved.Binding))
                {
                    login = null;
                    message = "Per attivare le nuove funzioni devi confermare lo stesso account TIDAL.";
                }
                if (login == null || !login.Saved.PkceWrite)
                {
                    _pending = null;
                    Set("connected", (login != null ? "TIDAL non ha concesso i permessi di scrittura." : message)
                        + " La libreria resta collegata in sola lettura.");
                    attempt.Dispose();
                    return;
                }
                message = "Sincronizzazione Like e Playlist TIDAL attivata.";
            }
            if (login != null) _store.Save(login.Saved);
            _fullConfirmed = false;
            _active = login;
            _saved = login?.Saved;
            _playbackAttempts = _saved is { LibraryOnly: true } ? new() : null;
            if (_saved == null) _pkceClient = null;
            _pending = null;
            _userCode = "";
            Set(state, message);
            attempt.Dispose();
        }
    }

    internal async Task<ActiveLogin> CurrentAsync(CancellationToken token, ActiveLogin? rejected = null)
    {
        await _refresh.WaitAsync(token);
        try
        {
            SavedLogin stored;
            CancellationToken session;
            DeviceLogin flow;
            PkceClient? pkce;
            lock (_guard)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                stored = _saved ?? throw new LocalFailure(401, "signed_out");
                if (_active != null && !ReferenceEquals(_active, rejected) &&
                    _active.Expires > DateTimeOffset.UtcNow.AddSeconds(25)) return _active;
                session = _session.Token;
                flow = _device;
                pkce = _pkceClient;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, token);
            try
            {
                var login = pkce != null
                    ? await new PkceLogin(pkce, _http).RefreshAsync(stored, linked.Token)
                    : await flow.RefreshAsync(stored, linked.Token);
                lock (_guard)
                {
                    session.ThrowIfCancellationRequested();
                    if (login.Saved != stored) _store.Save(login.Saved);
                    if (login.Saved.LibraryOnly && (login.Saved.PkceSearch != stored.PkceSearch ||
                        login.Saved.PkcePlayback != stored.PkcePlayback))
                        _playbackAttempts = new();
                    if (login.Saved.LibraryOnly && !login.Saved.PkcePlayback)
                    {
                        _fullConfirmed = false;
                        _grant = "";
                        _until = 0;
                    }
                    _saved = login.Saved;
                    _active = login;
                    return login;
                }
            }
            catch (LocalFailure ex) when (ex.Code is "broker_auth_required" or "broker_forbidden")
            {
                lock (_guard)
                {
                    if (!_disposed && !session.IsCancellationRequested)
                    {
                        Reset(clearStored: false);
                        Set(ex.Code == "broker_auth_required" ? "auth_required" : "error",
                            ex.Code == "broker_auth_required" ? BrokerAuthRequiredMessage : BrokerForbiddenMessage);
                    }
                }
                throw;
            }
            catch (LocalFailure ex) when (ex.Code == "unconfigured")
            {
                lock (_guard)
                {
                    if (!_disposed && !session.IsCancellationRequested)
                    {
                        Reset(clearStored: false);
                        Set("unconfigured", BrokerUnavailable);
                    }
                }
                throw;
            }
            catch (LocalFailure ex) when (ex.Code is "invalid_grant" or "expired_token" or "access_denied" or "invalid_scope")
            {
                lock (_guard)
                {
                    if (!_disposed && !session.IsCancellationRequested)
                    {
                        Reset();
                        Set("expired", "La sessione TIDAL è scaduta. Accedi di nuovo.");
                    }
                }
                throw new LocalFailure(401, "expired");
            }
        }
        finally { _refresh.Release(); }
    }

    internal void ConfirmFull(ActiveLogin login)
    {
        lock (_guard)
        {
            if (!ReferenceEquals(login, _active) || !PlaybackRequested)
                throw new LocalFailure(403, "playback_not_authorized");
            _fullConfirmed = true;
        }
    }

    internal string Grant(ActiveLogin login)
    {
        lock (_guard)
        {
            if (_active != login) throw new LocalFailure(401, "signed_out");
            if (login.Saved.LibraryOnly && !PlaybackRequested) throw new LocalFailure(403, "library_only");
            if (!login.Saved.LibraryOnly && MediaHosts.Length == 0) throw new LocalFailure(503, "playback_unconfigured");
            // Both the launcher and radio can have segments in flight during a normal renewal.
            if (_grant.Length == 0 || Environment.TickCount64 >= _until) _grant = "rmp2_" + RandomId();
            _until = Environment.TickCount64 + 300000;
            return _grant;
        }
    }

    internal bool AcceptGrant(string bearer)
    {
        lock (_guard)
            return _active != null && _grant.Length == 48 && Environment.TickCount64 < _until && Matches(_grant, bearer);
    }

    internal static string RandomId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    internal static bool Matches(string known, string value) =>
        known.Length == value.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(known), Encoding.UTF8.GetBytes(value));

    private void Reset(bool clearStored = true)
    {
        _fullConfirmed = false;
        _playbackAttempts = null;
        _pending = null;
        _userCode = "";
        if (!_disposed)
        {
            var old = _session;
            _session = new();
            old.Cancel();
            old.Dispose();
        }
        _saved = null;
        _active = null;
        _pkceClient = null;
        _grant = "";
        _until = 0;
        if (clearStored) _store.Clear();
    }

    internal PersonalStatus Logout()
    {
        lock (_guard)
        {
            Set("signed_out", "Account TIDAL scollegato.");
            Reset();
            return Status();
        }
    }

    internal PersonalStatus CancelConsent()
    {
        lock (_guard)
        {
            if (_pending == null) return Status();
            var attempt = _pending;
            _pending = null;
            _userCode = "";
            attempt.Cancel();
            if (_saved != null)
                Set("connected", "Autorizzazione annullata. La libreria resta collegata.");
            else
            {
                _pkceClient = null;
                Set("signed_out", "Accesso TIDAL annullato.");
            }
            return Status();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? sessionToDispose = null;
        CancellationTokenSource? pendingToCancel = null;
        lock (_guard)
        {
            if (_disposed) return;
            _disposed = true;
            _playbackAttempts = null;
            pendingToCancel = _pending;
            _pending = null;
            sessionToDispose = _session;
            _active = null;
            _saved = null;
            _pkceClient = null;
            _grant = "";
            _until = 0;
        }
        try { pendingToCancel?.Cancel(); } catch (ObjectDisposedException) { }
        try { sessionToDispose?.Cancel(); }
        finally { sessionToDispose?.Dispose(); }
    }
}
