using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioMixer.Services;

/// Only used to finish an explicit sign-in. No password prompt or embedded web surface.
internal static class BrowserLogin
{
    internal sealed record Exchange(string Code,string Redirect,string Verifier)
    {
        public override string ToString() => nameof(Exchange);
    }
    private sealed record Incoming(string Method,string Target,Dictionary<string,string> Headers,string Body);
    private static readonly HashSet<string> AllowedOpenHosts = new(StringComparer.OrdinalIgnoreCase)
    {
#if !RADIO_MIXER_PUBLIC_BUILD
        new Uri(Endpoints.Existing).Host,
#endif
        "tidal.com",
        "www.tidal.com",
        "link.tidal.com",
        "login.tidal.com",
        "listen.tidal.com",
        "spotify.com",
        "www.spotify.com",
        "open.spotify.com",
        "accounts.spotify.com",
        "music.apple.com"
    };
    internal static string Url64(byte[] input)=>Convert.ToBase64String(input).TrimEnd('=').Replace('+','-').Replace('/','_');
    private static string NewNonce()=>Url64(RandomNumberGenerator.GetBytes(32));
    private static bool FixedEquals(string? a,string? b)
    {
        if(a==null || b==null)return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a),Encoding.UTF8.GetBytes(b));
    }
    private static bool HasUnsafeUriChars(Uri uri)
    {
        static bool Bad(string s) => s.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\' || c == '"');
        return Bad(uri.OriginalString) || Bad(uri.AbsoluteUri);
    }
    private static bool IsAllowedHttpsTarget(Uri uri)
    {
        if (uri.IsDefaultPort && AllowedOpenHosts.Contains(uri.Host))
            return true;
#if RADIO_MIXER_PUBLIC_BUILD
        string configured = Endpoints.Existing;
        if (!string.IsNullOrEmpty(configured) &&
            Uri.TryCreate(configured, UriKind.Absolute, out var apiUri) &&
            apiUri.Scheme == Uri.UriSchemeHttps &&
            string.Equals(apiUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase) &&
            uri.Port == apiUri.Port)
            return true;
#endif
        return false;
    }
    public static void Open(Uri uri)
    {
        if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            uri.HostNameType != UriHostNameType.Dns || !string.IsNullOrEmpty(uri.UserInfo) ||
            !IsAllowedHttpsTarget(uri) || HasUnsafeUriChars(uri))
            throw new HumanError(Loc.T("InvalidSignInAddress"));
        LaunchBrowser(uri);
    }
    private static void OpenInternalSignIn(Uri uri)
    {
        if (uri == null || !uri.IsAbsoluteUri || !string.IsNullOrEmpty(uri.UserInfo) || HasUnsafeUriChars(uri))
            throw new HumanError(Loc.T("InvalidSignInAddress"));
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            Open(uri);
            return;
        }
        if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && uri.Port >= 1024)
        {
            LaunchBrowser(uri);
            return;
        }
        throw new HumanError(Loc.T("InvalidSignInAddress"));
    }
    private static void LaunchBrowser(Uri uri)
    {
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri){ UseShellExecute=true })?.Dispose(); }
        catch(System.ComponentModel.Win32Exception) {throw new HumanError(Loc.T("DefaultBrowserNotFound"));}
    }
    private static TcpListener Listen(IPAddress address,int port)
    {
        var listener = new TcpListener(address,port){ExclusiveAddressUse=true};
        try { listener.Start(6); return listener; }
        catch (SocketException)
        {
            listener.Stop();
            throw new HumanError(port==5173?Loc.T("LocalSignInPortBusy"):Loc.T("TemporaryPortUnavailable"));
        }
    }

    public static async Task<Exchange> Gateway(string origin,CancellationToken cancel,Action<Uri>? open=null)
    {
        if (!Endpoints.CommunityAllowed(origin)) throw new HumanError(Loc.T("UnexpectedServer"));
        using var listener=Listen(IPAddress.Loopback,0);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var authority=$"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var redirect="http://"+authority+"/callback";
        var verifier=NewNonce(); var state=NewNonce();
        var challenge=Url64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var url=origin+"/launcher/auth?redirect_uri="+Uri.EscapeDataString(redirect)+"&state="+state+"&code_challenge="+challenge+"&code_challenge_method=S256";
        (open??OpenInternalSignIn)(new Uri(url));
        while(true)
        {
            using var client=await listener.AcceptTcpClientAsync(timeout.Token).ConfigureAwait(false);
            if(client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))continue;
            using var stream=client.GetStream();
            var inc=await Read(stream,authority,timeout.Token).ConfigureAwait(false);
            if(inc==null || inc.Method!="GET" || !inc.Target.StartsWith("/callback?",StringComparison.Ordinal))
            { await Reply(stream,404,"",timeout.Token);continue; }
            var query=System.Web.HttpUtility.ParseQueryString(inc.Target[10..]);
            var code=query["code"]??"";
            if(!FixedEquals(query["state"],state))
            {
                string expNonce=NewNonce();
                await Reply(stream,400,ExpiredPageHtml(expNonce),timeout.Token,expNonce);
                continue;
            }
            if(query["error"]!=null)
            {
                string cancelNonce=NewNonce();
                await Reply(stream,200,ResultHtml(Loc.T("SignInCanceledTitle"),Loc.T("ReturnToRadioMixer"),cancelNonce),timeout.Token,cancelNonce);
                throw new HumanError(Loc.T("SignInCanceled"));
            }
            if (!Regex.IsMatch(code,@"\A[a-zA-Z0-9._~-]{12,512}\z"))
            {
                string expNonce=NewNonce();
                await Reply(stream,400,ExpiredPageHtml(expNonce),timeout.Token,expNonce);
                continue;
            }
            string okNonce=NewNonce();
            await Reply(stream,200,ResultHtml(Loc.T("ConfirmationReceived"),Loc.T("CloseBrowserTab"),okNonce),timeout.Token,okNonce);
            return new Exchange(code,redirect,verifier);
        }
    }

    // Compatibility with the existing site's Google Identity Services client.
    // The local origin must be registered by the owner on the same Google client as the website.
    public static async Task<T> Site<T>(string clientId,Func<string,CancellationToken,Task<T>> exchange,CancellationToken cancel,Action<Uri>? open=null)
    {
        if(!Regex.IsMatch(clientId,@"\A[0-9a-zA-Z_-]{8,180}\.apps\.googleusercontent\.com\z")) throw new HumanError(Loc.T("InvalidGoogleConfiguration"));
        using var listenerV4=Listen(IPAddress.Loopback,5173);
        TcpListener? listenerV6=null;
        if(Socket.OSSupportsIPv6)
        {
            try { listenerV6=Listen(IPAddress.IPv6Loopback,5173); }
            catch { listenerV4.Stop(); throw; }
        }
        using var disposeV6=listenerV6;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel); timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var acceptStop=CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        string route="/radio-mixer/"+NewNonce();
        string oidcNonce=NewNonce();
        string csrfToken=NewNonce();
        const string host="localhost:5173";
        string address="http://"+host+route;
        (open??OpenInternalSignIn)(new Uri(address));
        Task<TcpClient>? acceptV4=null;
        Task<TcpClient>? acceptV6=null;
        try
        {
            while(true)
            {
                acceptV4??=listenerV4.AcceptTcpClientAsync(acceptStop.Token).AsTask();
                if(listenerV6!=null)
                    acceptV6??=listenerV6.AcceptTcpClientAsync(acceptStop.Token).AsTask();

                Task<TcpClient> ready;
                if(acceptV6==null)
                {
                    ready=acceptV4;
                    await ready.ConfigureAwait(false);
                    acceptV4=null;
                }
                else
                {
                    var completed=await Task.WhenAny(acceptV4,acceptV6).ConfigureAwait(false);
                    ready=(Task<TcpClient>)completed;
                    if(ReferenceEquals(ready,acceptV4))acceptV4=null;
                    else acceptV6=null;
                }

                using var client=await ready.ConfigureAwait(false);
                if(client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))continue;
                using var stream=client.GetStream();
                var inc=await Read(stream,host,timeout.Token).ConfigureAwait(false);
                if(inc==null || !FixedEquals(inc.Target,route))
                {
                    var previousPage = inc is {Method:"GET"} && inc.Target.StartsWith("/radio-mixer/",StringComparison.Ordinal);
                    if(previousPage)
                    {
                        string expNonce=NewNonce();
                        await Reply(stream,404,ExpiredPageHtml(expNonce),timeout.Token,expNonce);
                    }
                    else await Reply(stream,404,"",timeout.Token);
                    continue;
                }
                if(inc.Method=="GET")
                {
                    string cspNonce=NewNonce();
                    var html=SitePageHtml(clientId,oidcNonce,csrfToken,cspNonce);
                    await Reply(stream,200,html,timeout.Token,cspNonce,isSitePage:true); continue;
                }
                var fetchSite=inc.Headers.GetValueOrDefault("sec-fetch-site");
                if(inc.Method!="POST" || !string.Equals(inc.Headers.GetValueOrDefault("origin"),"http://"+host,StringComparison.OrdinalIgnoreCase) ||
                   (fetchSite!=null && !fetchSite.Equals("same-origin",StringComparison.OrdinalIgnoreCase)) ||
                   !FixedEquals(inc.Headers.GetValueOrDefault("x-radio-mixer"),csrfToken) || !ValidAssertion(inc.Body,oidcNonce,clientId))
                {await Reply(stream,400,"",timeout.Token); continue;}
                T session;
                try {session=await exchange(inc.Body,timeout.Token).ConfigureAwait(false);}
                catch(Exception ex)
                {
                    if(!timeout.IsCancellationRequested)
                    {
                        string detail=ex is HumanError he && !string.IsNullOrWhiteSpace(he.Message)
                            ? JsonSerializer.Serialize(new{message=he.Message})
                            : "";
                        await Reply(stream,502,detail,timeout.Token,contentType:detail.Length>0?"application/json; charset=utf-8":null);
                    }
                    throw;
                }
                await Reply(stream,200,"ok",timeout.Token);
                return session;
            }
        }
        finally
        {
            acceptStop.Cancel();
            listenerV4.Stop();
            listenerV6?.Stop();
            static void Observe(Task<TcpClient>? pending)
            {
                if(pending==null)return;
                _ = pending.ContinueWith(static t =>
                {
                    if(t.IsCompletedSuccessfully) t.Result.Dispose();
                    else _ = t.Exception;
                }, TaskContinuationOptions.ExecuteSynchronously);
            }
            Observe(acceptV4);
            Observe(acceptV6);
        }
    }
    private static bool ValidAssertion(string jwt,string nonce,string clientId)
    {
        // Only request binding is checked here. The ONDA API validates the Google signature and claims.
        try
        {
            var pieces=jwt.Split('.');
            if(pieces.Length!=3 || jwt.Length>16000) return false;
            var raw=pieces[1].Replace('-','+').Replace('_','/');
            var parsed=JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(raw.PadRight((raw.Length+3)/4*4,'=')));
            return FixedEquals(parsed.Str("nonce"),nonce) && FixedEquals(parsed.Str("aud"),clientId);
        }
        catch(Exception e) when (e is FormatException or JsonException){return false;}
    }
    private static async Task<Incoming?> Read(NetworkStream stream,string authority,CancellationToken cancel)
    {
        const int maxHeaderBytes = 16384;
        const int maxBodyBytes = 16000;
        byte[] buf = new byte[maxHeaderBytes + maxBodyBytes + 4096];
        try
        {
            using var guard=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            guard.CancelAfter(TimeSpan.FromSeconds(4));
            int end=-1, used=0;
            while(end<0)
            {
                if(used>=maxHeaderBytes) return null;
                var bytes=await stream.ReadAsync(buf.AsMemory(used,maxHeaderBytes-used),guard.Token).ConfigureAwait(false);
                if(bytes<=0) return null;
                used+=bytes;end=buf.AsSpan(0,used).IndexOf("\r\n\r\n"u8);
            }
            var lines=Encoding.ASCII.GetString(buf,0,end).Split("\r\n");
            var first=lines[0].Split(' ');
            if(first.Length!=3 || first[2]!="HTTP/1.1")return null;
            var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(string header in lines.Skip(1))
            {
                var kv=header.Split(':',2);
                if(kv.Length!=2 || !headers.TryAdd(kv[0].Trim(),kv[1].Trim()))return null;
            }
            if(!string.Equals(headers.GetValueOrDefault("host"),authority,StringComparison.OrdinalIgnoreCase) || headers.ContainsKey("transfer-encoding"))return null;
            if(!int.TryParse(headers.GetValueOrDefault("content-length","0"),out int bodySize) || bodySize is <0 or >maxBodyBytes)return null;
            int missing=end+4+bodySize-used;
            if(missing>0) await stream.ReadExactlyAsync(buf.AsMemory(used,missing),guard.Token).ConfigureAwait(false);
            return new Incoming(first[0],first[1],headers,Encoding.UTF8.GetString(buf,end+4,bodySize));
        }
        catch (Exception e) when(e is IOException or SocketException or OperationCanceledException){return null;}
        finally { CryptographicOperations.ZeroMemory(buf); }
    }
    private static async Task Reply(NetworkStream stream,int code,string text,CancellationToken ct,string? cspNonce=null,bool isSitePage=false,string? contentType=null)
    {
        string csp = isSitePage && cspNonce != null
            ? $"default-src 'none'; script-src 'nonce-{cspNonce}' https://accounts.google.com/gsi/client; style-src 'nonce-{cspNonce}' https://accounts.google.com/gsi/style; frame-src https://accounts.google.com; connect-src 'self' https://accounts.google.com; img-src https://*.googleusercontent.com https://accounts.google.com data:; frame-ancestors 'none'; base-uri 'none'"
            : cspNonce != null
                ? $"default-src 'none'; style-src 'nonce-{cspNonce}'; img-src data:; frame-ancestors 'none'; base-uri 'none'"
                : "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
        string mime = contentType ?? "text/html; charset=utf-8";
        string response=$"HTTP/1.1 {code} {(code==200?"OK":"Failed")}\r\nContent-Type: {mime}\r\nContent-Length: {Encoding.UTF8.GetByteCount(text)}\r\nCache-Control: no-store\r\nPragma: no-cache\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: {csp}\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n{text}";
        try { await stream.WriteAsync(Encoding.UTF8.GetBytes(response),ct).ConfigureAwait(false); }
        catch(IOException) { }
    }
    private static string ExpiredPageHtml(string cspNonce) => AccessPage.Render(Loc.Code,Loc.T("SignInTitle"),
        "expired",Loc.T("BrowserExpiredTitle"),Loc.T("BrowserExpired"),cspNonce);
    private static string Result(string heading,string message) => ResultHtml(heading,message,"");
    private static string ResultHtml(string heading,string message,string cspNonce) =>
        AccessPage.Render(Loc.Code,Loc.T("SignInTitle"),
            heading==Loc.T("ConfirmationReceived") ? "done" : "canceled",heading,message,cspNonce);

    private static string SitePage(string id,string nonce) => SitePageHtml(id,nonce,nonce,nonce);
    private static string SitePageHtml(string id,string oidcNonce,string csrfToken,string cspNonce)
    {
        static string Html(string key) => WebUtility.HtmlEncode(Loc.T(key));
        static string Js(string key) => JsonSerializer.Serialize(Loc.T(key));
        var actions=$$"""
            <div id="actions">
              <div id="button">
                <div id="google"></div>
                <span id="status" role="status"></span>
                <noscript>{{Html("BrowserScriptDisabled")}}</noscript>
              </div>
              <p class="hint">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"
                     stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                  <rect x="3" y="4" width="18" height="13" rx="2"/><path d="M8 21h8m-4-4v4"/>
                </svg>
                {{Html("BrowserSafety")}}
              </p>
            </div>
            """;
        var script=$$"""
            <script nonce="{{WebUtility.HtmlEncode(cspNonce)}}">
            const panel = document.querySelector(".copy");
            const slot = document.getElementById("google");
            const statusLine = document.getElementById("status");
            statusLine.textContent = {{Js("BrowserLoading")}};
            let resize, repaint;
            function show(state, title, message) {
              clearTimeout(expired);
              clearTimeout(loading);
              clearTimeout(repaint);
              resize?.disconnect();
              slot.replaceChildren();
              panel.dataset.view = state;
              document.getElementById("h").textContent = title;
              document.getElementById("msg").textContent = message;
              document.title = "ONDA · " + title;
            }
            const expired = setTimeout(() => {
              show("expired", {{Js("BrowserExpiredTitle")}}, {{Js("BrowserTimeout")}});
            }, 180000);
            function unavailable() {
              show("error", {{Js("BrowserUnavailableTitle")}}, {{Js("BrowserUnavailable")}});
            }
            const loading = setTimeout(unavailable, 30000);
            async function approve({credential}) {
              if (panel.dataset.view !== "signin") return;
              show("waiting", {{Js("BrowserWaitingTitle")}}, {{Js("BrowserChecking")}});
              try {
                const r = await fetch(location.pathname, {
                  method: "POST", headers: {"X-Radio-Mixer": {{JsonSerializer.Serialize(csrfToken)}}, "Content-Type": "text/plain"},
                  body: credential, cache: "no-store"
                });
                if (r.ok) show("done", {{Js("BrowserConnected")}}, {{Js("BrowserReturn")}});
                else {
                  let detail = "";
                  try {
                    const data = await r.json();
                    if (data && typeof data.message === "string" && data.message.trim()) detail = data.message.trim();
                  } catch {}
                  show("error", {{Js("BrowserUnavailableTitle")}}, detail || {{Js("BrowserUnconfirmed")}});
                }
              } catch {
                show("expired", {{Js("BrowserExpiredTitle")}}, {{Js("BrowserExpired")}});
              }
            }
            document.addEventListener("DOMContentLoaded", () => {
              if (panel.dataset.view !== "signin") return;
              if (!window.google?.accounts?.id) { unavailable(); return; }
              try {
                google.accounts.id.initialize({ client_id: {{JsonSerializer.Serialize(id)}}, nonce: {{JsonSerializer.Serialize(oidcNonce)}},
                  auto_select: false, callback: approve });
                let lastWidth = 0;
                function draw() {
                  const width = Math.min(400, slot.parentElement.clientWidth);
                  if (width === lastWidth || panel.dataset.view !== "signin") return;
                  lastWidth = width;
                  slot.replaceChildren();
                  google.accounts.id.renderButton(slot, {
                    type: "standard", theme: "filled_black", size: "large", shape: "pill", width,
                    text: "continue_with", logo_alignment: "center", locale: {{JsonSerializer.Serialize(Loc.Code.Replace('-','_'))}}
                  });
                  if (slot.childElementCount) {
                    statusLine.textContent = "";
                    clearTimeout(loading);
                  }
                }
                draw();
                if (window.ResizeObserver) {
                  resize = new ResizeObserver(() => {
                    clearTimeout(repaint);
                    repaint = setTimeout(draw, 120);
                  });
                  resize.observe(slot.parentElement);
                }
              } catch { unavailable(); }
            });
            </script>
            <script nonce="{{WebUtility.HtmlEncode(cspNonce)}}" src="https://accounts.google.com/gsi/client" defer></script>
            """;
        return AccessPage.Render(Loc.Code,Loc.T("SignInTitle"),"signin",Loc.T("BrowserSignIn"),
            Loc.T("BrowserChooseGoogle"),cspNonce,actions,script);
    }
}
