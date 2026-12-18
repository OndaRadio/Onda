using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace RadioMixer.Personal;

// Separate from the native API. It lives only for the pending Windows browser consent.
internal sealed class PkceCallback : IAsyncDisposable
{
    internal const int Port = 18127;
    internal const string Path = "/radio-mixer/tidal";
    // The WPF host supplies a single immutable snapshot when the user changes languages.
    // Standalone hosts without a launcher keep their existing Italian copy.
    internal sealed record PageLabels(string Language, string Title, string Invalid, string Retry,
        string Canceled, string Return, string Done, string Close);
    internal static volatile PageLabels Labels = new("it-IT", "Accesso TIDAL",
        "Richiesta non valida", "Torna a ONDA e riprova a collegare TIDAL.",
        "Accesso TIDAL non completato", "Puoi tornare a ONDA.",
        "Conferma ricevuta", "Puoi chiudere questa scheda e tornare a ONDA.");
    private const string Host = "127.0.0.1:18127";
    private readonly string _state;
    private readonly string _relay;
    private readonly WebApplication _app;
    private readonly TaskCompletionSource<(string? Code, string? Error)> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _accepted;

    private PkceCallback(PkceClient client, string state)
    {
        _state = state;
        _relay = client.Redirect.GetLeftPart(UriPartial.Authority);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [], ApplicationName = typeof(PkceCallback).Assembly.GetName().Name!,
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, Port, listen => listen.Protocols = HttpProtocols.Http1);
            options.Limits.MaxConcurrentConnections = 12;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxRequestHeadersTotalSize = 16384;
            options.Limits.MaxRequestLineSize = 8192;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(4);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(3);
        });
        builder.WebHost.UseSockets(options => options.CreateBoundListenSocket = endpoint =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.Bind(endpoint);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        });
        _app = builder.Build();
        _app.Run(Handle);
    }

    internal static async Task<PkceCallback> StartAsync(PkceClient client, string state, CancellationToken token)
    {
        var callback = new PkceCallback(client, state);
        try
        {
            await callback._app.StartAsync(token);
            return callback;
        }
        catch
        {
            await callback._app.DisposeAsync();
            token.ThrowIfCancellationRequested();
            throw new LocalFailure(503, "callback_unavailable");
        }
    }

    private bool ReadResult(HttpContext context, out string? code, out string? error)
    {
        code = null;
        error = null;
        var request = context.Request;
        var headers = request.Headers;
        string? target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) ||
            !IPAddress.Loopback.Equals(context.Connection.LocalIpAddress) ||
            context.Connection.LocalPort != Port || request.Host.Value != Host ||
            request.Method != "GET" || request.Path.Value != Path || request.ContentLength is > 0 ||
            headers.ContainsKey("Transfer-Encoding") || headers.ContainsKey("Authorization") ||
            target == null || !target.StartsWith(Path + "?", StringComparison.Ordinal)) return false;
        // Top-level GET redirects normally carry no Origin header. Never accept arbitrary web origins.
        if (headers.ContainsKey("Origin") && headers.Origin.ToString() != _relay &&
            headers.Origin.ToString() != "https://login.tidal.com") return false;
        if (headers.ContainsKey("Sec-Fetch-Mode") && headers["Sec-Fetch-Mode"].ToString() != "navigate" ||
            headers.ContainsKey("Sec-Fetch-Dest") && headers["Sec-Fetch-Dest"].ToString() != "document") return false;

        var fields = target[(Path.Length + 1)..].Split('&');
        if (fields.Length != 2 || fields.Any(part => !part.StartsWith("state=", StringComparison.Ordinal) &&
            !part.StartsWith("code=", StringComparison.Ordinal) && !part.StartsWith("error=", StringComparison.Ordinal)))
            return false;
        var query = request.Query;
        if (query.Count != 2 || query.Any(x => x.Value.Count != 1) ||
            !PersonalAccount.Matches(_state, query["state"].ToString())) return false;
        if (query.ContainsKey("error"))
        {
            string providerError = query["error"].ToString();
            if (providerError.Length is < 1 or > 128 ||
                providerError.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                return false;
            error = providerError switch
            {
                "access_denied" or "invalid_scope" => providerError,
                "invalid_client" or "invalid_request" or "unauthorized_client" or "unsupported_response_type" => "unconfigured",
                _ => "provider_unavailable"
            };
            return true;
        }
        string value = query["code"].ToString();
        if (value.Length is < 1 or > 4096 || value.Any(c => c < 33 || c > 126)) return false;
        code = value;
        return true;
    }

    internal static string RenderPage(string view, string styleNonce)
    {
        var text = Labels;
        var (heading, message) = view switch
        {
            "done" => (text.Done, text.Close),
            "canceled" => (text.Canceled, text.Return),
            _ => (text.Invalid, text.Retry)
        };
        return AccessPage.Render(text.Language, text.Title, view, heading, message, styleNonce);
    }

    private async Task Handle(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        string styleNonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
        response.Headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'nonce-{styleNonce}'; img-src data:; frame-ancestors 'none'; base-uri 'none'";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.Connection = "close";
        response.ContentType = "text/html; charset=utf-8";
        if (!ReadResult(context, out var code, out var error) || Interlocked.Exchange(ref _accepted, 1) != 0)
        {
            response.StatusCode = 400;
            await response.WriteAsync(RenderPage("error", styleNonce));
            return;
        }
        try
        {
            await response.WriteAsync(RenderPage(code == null ? "canceled" : "done", styleNonce));
            await response.CompleteAsync();
        }
        finally { _result.TrySetResult((code, error)); }
    }

    internal async Task<string> WaitAsync(CancellationToken token)
    {
        var result = await _result.Task.WaitAsync(token);
        return result.Code ?? throw new LocalFailure(403, result.Error ?? "provider_unavailable");
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(TimeSpan.FromSeconds(1)); }
        finally { await _app.DisposeAsync(); }
    }
}
