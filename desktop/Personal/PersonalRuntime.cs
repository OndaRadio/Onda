using System.Security.Cryptography;
using System.Text.Json;

namespace RadioMixer.Personal;

internal sealed class PersonalProfileBusy : IOException;

/// One account lifetime inside the launcher. Only the private native radio needs
/// a loopback listener. Normal library operations use the in-memory handler.
internal sealed class PersonalRuntime : IDisposable
{
    private readonly HttpClient _http;
    private readonly PersonalAccount _account;
    private readonly Catalog _catalog;
    private readonly LocalApi _api;
    private WebApplication? _native;
    private Mutex? _profileLease;
    private int _disposed;

    private PersonalRuntime(string secret, PersonalAccount account, HttpClient http)
    {
        _http = http;
        _account = account;
        _catalog = new Catalog(account, http);
        _api = new LocalApi(secret, account, _catalog, new RadioStream(account, _catalog, http));
    }

    internal static bool HasSavedProfile => PersonalStore.ForCurrentUser().Exists;

    internal static Task<PersonalRuntime> OpenAsync(string secret, CancellationToken token) =>
        OpenAsync(secret, (Func<HttpMethod, Uri, string?, BrokerAuthHeaders?>?)null, token);

    internal static Task<PersonalRuntime> OpenAsync(string secret, Func<string?>? brokerAuth = null, CancellationToken token = default) =>
        OpenAsync(secret, DeviceLogin.WrapBearer(brokerAuth), token);

    internal static async Task<PersonalRuntime> OpenAsync(string secret, Func<HttpMethod, Uri, string?, BrokerAuthHeaders?>? brokerHeaders, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ClientSettings Settings() => DesktopProfile.IsPrivate ? ClientSettings.Embedded() : PublicClientFile.ForCurrentUser();
        var http = Web.NewClient();
        PersonalAccount? account = null;
        PersonalRuntime? runtime = null;
        Mutex? lease = null;
        try
        {
            // Separate installations still share one Windows user's TIDAL profile.
            // Lifetime is represented by the open handle, not thread ownership.
            var options = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true };
            lease = new Mutex(false, "ONDA.Tidal." + DesktopProfile.PersonalFolder, options, out bool first);
            if (!first) throw new PersonalProfileBusy();
            account = new PersonalAccount(Settings(), PersonalStore.ForCurrentUser(), http, reload: Settings, brokerHeaders: brokerHeaders);
            runtime = new PersonalRuntime(secret, account, http) { _profileLease = lease };
            if (DesktopProfile.IsPrivate)
            {
                runtime._native = runtime._api.Create();
                await runtime._native.StartAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return runtime;
        }
        catch
        {
            if (runtime != null) runtime.Dispose();
            else { account?.Dispose(); http.Dispose(); lease?.Dispose(); }
            throw;
        }
    }

    // Ownership of the synthetic account and its client transfers to this runtime.
    internal static PersonalRuntime CreateForTest(string secret, PersonalAccount account, HttpClient http) =>
        new(secret, account, http);

    internal HttpMessageHandler CreateHandler()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return _api.CreateHandler();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (_native != null)
            {
                // A new native session may reuse the same local port immediately.
                try { _native.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
                finally { _native.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
        }
        finally
        {
            try
            {
                _account.Dispose();
                _catalog.Dispose();
                _http.Dispose();
            }
            finally { _profileLease?.Dispose(); }
        }
    }

    // Safe to run from the single-file install verifier, even alongside a live app.
    // No browser, profile, listening socket, or provider requests.
    internal static async Task VerifyInstallationAsync()
    {
        var localId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var settings = ClientSettings.Embedded();
        var http = new HttpClient(new Offline());
        using var runtime = CreateForTest(localId,
            new PersonalAccount(settings, new EmptyProfile(), http, _ => throw new InvalidOperationException()), http);
        using var client = new HttpClient(runtime.CreateHandler()) { BaseAddress = new Uri(DesktopProfile.Origin) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", localId);
        using var response = await client.GetAsync("/personal/status").ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var status = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
        if (status.GetProperty("state").GetString() != (settings.IsConfigured ? "signed_out" : "unconfigured"))
            throw new InvalidOperationException("Unexpected account state in the embedded TIDAL check.");
    }

    private sealed class EmptyProfile : ILoginStore
    {
        public SavedLogin? Load() => null;
        public void Save(SavedLogin session) => throw new InvalidOperationException();
        public void Clear() => throw new InvalidOperationException();
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException("The install check cannot contact a provider.");
    }
}
