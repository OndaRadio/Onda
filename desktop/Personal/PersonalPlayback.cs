using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Personal;

// Playback is scoped to the logged-in user. Only a provider-confirmed FULL, unencrypted
// MPEG-DASH presentation is supported. A rejected request never switches identities.
internal static class PersonalPlayback
{
    internal static string[] Formats(string quality) => quality switch
    {
        "HI_RES_LOSSLESS" => ["FLAC_HIRES","FLAC","AACLC"],
        "LOSSLESS" => ["FLAC","AACLC"],
        "HIGH" => ["AACLC"],
        "LOW" => ["HEAACV1"],
        _ => throw new LocalFailure(400,"invalid_quality")
    };

    internal static async Task<(DashPlan Plan,ActiveLogin Login)> RequestAsync(
        PersonalAccount account, HttpClient http, long id, string quality, CancellationToken token)
    {
        if(id<=0)throw new LocalFailure(400,"invalid_id");
        if(!account.PlaybackRequested)throw new LocalFailure(403,"playback_consent_required");
        var formats=Formats(quality);
        string target=ClientSettings.TidalOpenApi+"trackManifests/"+id.ToString(CultureInfo.InvariantCulture)+
            "?usage=PLAYBACK&adaptive=false&manifestType=MPEG_DASH&uriScheme=DATA&formats="+string.Join("&formats=",formats);
        var login=await account.CurrentAsync(token);
        for(int attempt=0;attempt<2;attempt++)
        {
            if(!login.Saved.PkcePlayback || !login.Saved.LibraryOnly)
                throw new LocalFailure(403,"playback_consent_required");
            using var request=new HttpRequestMessage(HttpMethod.Get,target);
            request.Headers.Accept.ParseAdd("application/vnd.api+json");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",login.Access);
            request.Headers.UserAgent.ParseAdd("RadioMixer-Windows/1");
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
            if(response.StatusCode==HttpStatusCode.Unauthorized && attempt==0)
            {
                login=await account.CurrentAsync(token,login);
                continue;
            }
            if(response.StatusCode==HttpStatusCode.Forbidden)
            {
                string reason="personal_not_authorized";
                try
                {
                    using var doc=JsonDocument.Parse(await Web.ReadAsync(response,32768,token));
                    // Report only a recognized v2 code, never the provider's detail or response body.
                    foreach(var error in doc.RootElement.Get("errors").Rows())
                    {
                        var known=error.Text("code") switch
                        {
                            "CLIENT_NOT_ENTITLED"=>"personal_client_restricted",
                            "PREREQUISITE_MISSING"=>"personal_prerequisite",
                            "CONCURRENT_PLAYBACK"=>"personal_already_playing",
                            "GEO_RESTRICTED"=>"personal_country",
                            "PURCHASE_REQUIRED"=>"personal_purchase_required",
                            "UNAUTHORIZED"=>"personal_forbidden",
                            _=>null
                        };
                        if(known!=null){reason=known;break;}
                    }
                }
                catch(JsonException){}
                throw new LocalFailure(403,reason);
            }
            if(response.StatusCode==HttpStatusCode.TooManyRequests)throw new LocalFailure(429,"busy");
            if(response.StatusCode!=HttpStatusCode.OK)throw new LocalFailure(502,"personal_unavailable");
            using var result=JsonDocument.Parse(await Web.ReadAsync(response,1_048_576,token));
            var resource=result.RootElement.Get("data");
            if(resource.Text("type")!="trackManifests" || resource.Text("id")!=id.ToString(CultureInfo.InvariantCulture))
                throw new LocalFailure(502,"track_mismatch");
            return (Plan(resource.Get("attributes"),formats,account.MediaHosts),login);
        }
        throw new LocalFailure(403,"personal_not_authorized");
    }

    internal static DashPlan Plan(JsonElement attrs,string[] requested,string[]? hosts=null)
    {
        string presentation=attrs.Text("trackPresentation");
        var reason=attrs.Get("previewReason");
        if(reason.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined))
            throw new LocalFailure(403,"personal_not_authorized");
        if(presentation!="FULL" || reason.Text().Length!=0)
            throw new LocalFailure(403,reason.Text() switch
            {
                "FULL_REQUIRES_HIGHER_ACCESS_TIER"=>"personal_higher_tier",
                "FULL_REQUIRES_SUBSCRIPTION"=>"personal_subscription",
                "FULL_REQUIRES_PURCHASE"=>"personal_purchase",
                "" when presentation=="PREVIEW"=>"personal_preview_only",
                _=>"personal_not_authorized"
            });
        if(attrs.Get("drmData").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new LocalFailure(415,"personal_protected");
        var formats=attrs.Get("formats").Rows().Where(f=>f.ValueKind==JsonValueKind.String)
            .Select(f=>f.GetString()).OfType<string>().ToArray();
        var allowed=formats.Intersect(requested,StringComparer.Ordinal).ToArray();
        if(allowed.Length==0)
            throw new LocalFailure(415,"unsupported_stream");
        var uri=attrs.Text("uri");
        int comma=uri.IndexOf(',');
        if(comma is <1 or >100 || uri.Length>720_000 || !uri.StartsWith("data:",StringComparison.OrdinalIgnoreCase))
            throw new LocalFailure(415,"unsupported_stream");
        string[] fields=uri[5..comma].ToLowerInvariant().Split(';');
        bool encoded=fields[^1]=="base64";
        if(fields[0]!="application/dash+xml" || fields.Skip(1).SkipLast(encoded?1:0).Any(s=>s!="charset=utf-8"))
            throw new LocalFailure(415,"unsupported_stream");
        // RFC 2397 allows a percent-encoded payload with or without the Base64 flag.
        // Never follow an external manifest address or change the requested presentation.
        var payload=Uri.UnescapeDataString(uri[(comma+1)..]);
        if(!encoded)
        {
            if(!payload.AsSpan().TrimStart().StartsWith("<") || Encoding.UTF8.GetByteCount(payload)>524288)
                throw new LocalFailure(415,"unsupported_stream");
            payload=Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        }
        return DashPlan.Parse(JsonSerializer.SerializeToElement(new
        {
            manifestMimeType="application/dash+xml",manifest=payload
        }),hosts??[],allowed);
    }
}
