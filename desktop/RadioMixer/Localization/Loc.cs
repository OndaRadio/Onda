using System.Globalization;
using System.Text.Json;

namespace RadioMixer;

internal static class Loc
{
    internal sealed record Language(string Code,string Name);
    internal static readonly Language[] Languages =
    [
        new("it-IT","Italiano"), new("en-US","English"), new("fr-FR","Français"),
        new("de-DE","Deutsch"), new("es-ES","Español (España)"),
        new("es-AR","Español (Argentina)"), new("pt-BR","Português (Brasil)"),
        new("ru-RU","Русский"), new("zh-CN","简体中文"), new("ko-KR","한국어"),
        new("ja-JP","日本語"), new("tr-TR","Türkçe"), new("he-IL","עברית")
    ];

    // Follow the Windows display language, independently of the regional format.
    // Read it before switching any UI resources; never change process-wide culture.
    internal static readonly string SystemLanguage = CultureInfo.CurrentUICulture.Name;
    internal static string Resolve(string? preference,string? system)
    {
        if(Languages.FirstOrDefault(l=>string.Equals(l.Code,preference,StringComparison.OrdinalIgnoreCase)) is {} choice)
            return choice.Code;
        var tag=(system??"").Trim().Replace('_','-').ToLowerInvariant().Split('-');
        return tag[0] switch {
            "it"=>"it-IT", "fr"=>"fr-FR", "de"=>"de-DE", "pt"=>"pt-BR",
            "es" when tag.Skip(1).Contains("ar")=>"es-AR",
            "es"=>"es-ES", "ru"=>"ru-RU", "zh"=>"zh-CN", "ko"=>"ko-KR",
            "ja"=>"ja-JP", "tr"=>"tr-TR", "he" or "iw"=>"he-IL",
            _=>"en-US"
        };
    }

    private static readonly Dictionary<string,Dictionary<string,string>> Catalog=Load();
    private static Dictionary<string,Dictionary<string,string>> Load()
    {
        using var stream=typeof(Loc).Assembly.GetManifestResourceStream("RadioMixer.Translations.json")
            ?? throw new InvalidOperationException("Missing launcher language resources.");
        return JsonSerializer.Deserialize<Dictionary<string,Dictionary<string,string>>>(stream)!;
    }
    private static volatile string _code=Resolve(null,SystemLanguage);
    private static ResourceDictionary? _activeResources;
    internal static string Code=>_code;
    internal static CultureInfo Culture=>CultureInfo.GetCultureInfo(_code);
    internal static FlowDirection Direction=>Culture.TextInfo.IsRightToLeft
        ?FlowDirection.RightToLeft:FlowDirection.LeftToRight;
    internal static IReadOnlyDictionary<string,string> Strings(string code)=>Catalog[code];
    internal static string T(string key)=>Catalog[_code].GetValueOrDefault(key) ?? Catalog["en-US"][key];
    internal static string F(string key,params object?[] values)=>string.Format(Culture,T(key),values);

    internal static string LibraryCount(int count,bool playlists)
    {
        if(count==1)return T(playlists?"OnePlaylist":"OneTrack");
        var number=count.ToString("N0",Culture);
        // Russian integer plurals depend on both final digits (21, 22, but 11–14).
        if(Code=="ru-RU" && count%100 is not (>=11 and <=14))
        {
            if(count%10==1)return number+(playlists?" плейлист":" трек");
            if(count%10 is >=2 and <=4)return number+(playlists?" плейлиста":" трека");
        }
        return F(playlists?"PlaylistCount":"TrackCount",number);
    }

    // Keep dates short in the table and let the tooltip show the local time.
    internal static string AddedDate(DateTimeOffset? addedAt)
    {
        var culture=Culture;
        var pattern=culture.Name switch
        {
            "en-US"=>"MMM d, yyyy",
            "de-DE"=>"d. MMM yyyy",
            "zh-CN" or "ja-JP"=>"yyyy年M月d日",
            "ko-KR"=>"yyyy. M. d.",
            "he-IL"=>"d.M.yyyy",
            _=>"d MMM yyyy"
        };
        return addedAt?.ToLocalTime().ToString(pattern,culture)??"—";
    }

    internal static string AddedDateTip(DateTimeOffset? addedAt)=>
        addedAt?.ToLocalTime().ToString("f",Culture)??T("DateAddedMissing");

    // A long playlist may span several days. Keep its total hours intact.
    internal static string Duration(long seconds)=>seconds switch
    {
        <=0=>"",
        <60=>F("DurationSeconds",seconds),
        <3600=>F("DurationMinutesSeconds",seconds/60,seconds%60),
        _=>F("DurationHoursMinutes",seconds/3600,seconds/60%60)
    };

    // Used only for messages from existing components, never for titles, account
    // names, search terms or IDs. Only known messages are mapped.
    private static readonly Dictionary<string,string> Incoming=Catalog["it-IT"].GroupBy(k=>k.Value)
        .ToDictionary(g=>g.Key,g=>g.First().Key,StringComparer.Ordinal);
    internal static string Message(string message)
    {
        if(Incoming.TryGetValue(message,out var key))return T(key);
        // The helper may join a sign-in result and the read-only status.
        var suffix=Catalog["it-IT"]["LibraryReadOnlySuffix"];
        if(message.EndsWith(suffix,StringComparison.Ordinal) && Incoming.TryGetValue(message[..^suffix.Length],out key))
            return T(key)+T("LibraryReadOnlySuffix");
        return message;
    }

    internal static void Apply(string? preference)
    {
        _code=Resolve(preference,SystemLanguage);
        Personal.PkceCallback.Labels=new(_code,T("TidalConnection"),T("UnknownSignInConfirmation"),
            T("BrowserTimeout"),T("TidalAuthorizationIncomplete"),T("ReturnToRadioMixer"),
            T("ConfirmationReceived"),T("CloseBrowserTab"));
        if(Application.Current is not {} app)return;
        var resources=new ResourceDictionary();
        foreach(var pair in Catalog[_code])resources["UI."+pair.Key]=pair.Value;
        var dictionaries=app.Resources.MergedDictionaries;
        int previous=_activeResources==null?-1:dictionaries.IndexOf(_activeResources);
        if(previous<0)dictionaries.Add(resources);
        else dictionaries[previous]=resources;
        _activeResources=resources;
    }
}
