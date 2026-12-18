using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RadioMixer.Models;

// A playlist position can have its own timestamp, even when the same song
// occurs twice. Never substitute the album's release date or the cache time.
internal static class PlaylistDate
{
    private static DateTimeOffset? Unix(long n) => n switch
    {
        >=100000000000 and <=253402300799999 => DateTimeOffset.FromUnixTimeMilliseconds(n),
        >=100000000 and <10000000000 => DateTimeOffset.FromUnixTimeSeconds(n),
        _ => null
    };

    private static DateTimeOffset? Parse(string? raw)
    {
        var text=raw.AsSpan().Trim();
        if(long.TryParse(text,NumberStyles.Integer,CultureInfo.InvariantCulture,out long n))return Unix(n);
        // A time without a full calendar date must not quietly acquire today's date.
        if(text.Length is <10 or >64 || text[4]!='-' || text[7]!='-')return null;
        return DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var stamp) && stamp.Year>=1970 ? stamp : null;
    }

    private static DateTimeOffset? Value(JsonElement field) => field.ValueKind switch
    {
        JsonValueKind.Number when field.TryGetInt64(out long n) => Unix(n),
        JsonValueKind.String => Parse(field.GetString()),
        _ => null
    };

    // Local snapshots may contain an ISO timestamp or the original Radio Mixer
    // Unix number. A single missing or invalid date must not discard the library.
    internal sealed class Converter : JsonConverter<DateTimeOffset?>
    {
        public override DateTimeOffset? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
        {
            if(reader.TokenType==JsonTokenType.Number && reader.TryGetInt64(out long n))return Unix(n);
            if(reader.TokenType==JsonTokenType.String)return Parse(reader.GetString());
            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer,DateTimeOffset? value,JsonSerializerOptions options)
        {
            if(value.HasValue)writer.WriteStringValue(value.Value);
            else writer.WriteNullValue();
        }
    }

    internal static DateTimeOffset? Read(JsonElement entry)
    {
        if(entry.ValueKind!=JsonValueKind.Object)return null;
        static DateTimeOffset? Fields(JsonElement row,bool relation)
        {
            if(row.ValueKind!=JsonValueKind.Object)return null;
            if(row.TryGetProperty("addedAt",out var a) && Value(a) is {} added)return added;
            if(row.TryGetProperty("dateAdded",out var d) && Value(d) is {} date)return date;
            if(row.TryGetProperty("added_at",out var b) && Value(b) is {} db)return db;
            if(relation && row.TryGetProperty("created",out var c) && Value(c) is {} created)return created;
            return null;
        }
        if(entry.TryGetProperty("meta",out var meta) && Fields(meta,true) is {} relationStamp)return relationStamp;
        if(entry.TryGetProperty("attributes",out var attrs) && Fields(attrs,false) is {} attribute)return attribute;
        bool wrapper=entry.TryGetProperty("item",out var inner) && inner.ValueKind==JsonValueKind.Object ||
            entry.TryGetProperty("track",out inner) && inner.ValueKind==JsonValueKind.Object;
        return Fields(entry,wrapper) ?? (wrapper ? Fields(inner,false) : null);
    }
}
