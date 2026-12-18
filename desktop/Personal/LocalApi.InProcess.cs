using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace RadioMixer.Personal;

internal sealed partial class LocalApi
{
    // A terminal message handler, with no socket transport or fallback to HTTP.
    // Run provider and profile operations away from the WPF dispatcher.
    internal HttpMessageHandler CreateHandler() => new InProcessHandler(this);

    private sealed class InProcessHandler(LocalApi api) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.Run(() => api.SendInProcess(request, token), token);
    }

    private async Task<HttpResponseMessage> SendInProcess(HttpRequestMessage request, CancellationToken token)
    {
        try
        {
            var uri = request.RequestUri;
            if (uri == null || uri.Scheme != Uri.UriSchemeHttp || uri.Authority != DesktopProfile.Host ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                request.Headers.Host is { } host && host != DesktopProfile.Host ||
                request.Headers.Contains("Origin") || request.Headers.Referrer != null || request.Headers.Range != null ||
                request.Headers.Any(h => h.Key.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase)))
                throw new LocalFailure(403, "native_only");
            if (uri.PathAndQuery.Length > 2048) throw new LocalFailure(414, "invalid_query");

            Stream body = Stream.Null;
            if (request.Content is { } content)
            {
                if (content.Headers.ContentLength > 65536) throw new LocalFailure(413, "invalid_body");
                try { await content.LoadIntoBufferAsync(65536, token).ConfigureAwait(false); }
                catch (HttpRequestException) { throw new LocalFailure(413, "invalid_body"); }
                body = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            }
            var query = new QueryCollection(QueryHelpers.ParseQuery(uri.Query));
            var path = PathString.FromUriComponent(uri).Value ?? "";
            var result = await Execute(request.Method.Method, path, query, uri.Query.Length != 0,
                body, request.Headers.Authorization?.ToString() ?? "", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            HttpContent payload = result is byte[] bytes
                ? new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("audio/mp4") } }
                : JsonContent.Create(result, result.GetType());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = payload, RequestMessage = request };
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            var error = MapFailure(ex);
            var response = new HttpResponseMessage((HttpStatusCode)error.Status)
            {
                RequestMessage = request,
                Content = JsonContent.Create(new { error = error.Code })
            };
            if (error.RetryAfter > 0 || error.Status is 429 or 503)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(Math.Max(1, error.RetryAfter)));
            return response;
        }
    }
}
