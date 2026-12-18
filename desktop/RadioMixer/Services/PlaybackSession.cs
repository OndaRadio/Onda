using System.Text.Json;
using System.Text.Json.Serialization;

namespace RadioMixer.Services;

internal sealed record PendingPages(int Received, string Filter, bool Shuffle,
    string? SortBy = null, bool Descending = false, string? Language = null);

// The queue already contains the tracks. A small header lets us identify the
// source after a restart without storing a second copy of a large library.
internal sealed record SessionPlaylist(string Id, ListKind Kind, string Title, string Cover, int Total, string Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FavoritesAccount = null)
{
    internal static SessionPlaylist? Capture(Mix? list, string? favoritesAccount = null) => list is null ? null :
        new(list.Id, list.Kind, list.Title, list.Cover, list.Total, list.Description, favoritesAccount);

    internal Mix? Restore(List<Track> order)
    {
        if (string.IsNullOrEmpty(Id) || Title == null || Cover == null || Description == null ||
            !Enum.IsDefined(Kind) || Total < 0) return null;
        return new Mix(Id, Title, Cover, Math.Max(Total, order.Count), [.. order], Kind, Description);
    }
}

// Desktop metadata only. Opening audio always goes through the current signed-in
// profile. No media buffers, playback URLs or credentials belong in this file.
internal sealed record PlaybackSession(
    List<Track> Queue, int Index, long PositionMs, long DurationMs, bool Playing,
    bool Repeat, bool DjMix, long[]? OriginalOrder, SessionPlaylist? Source = null,
    PendingPages? More = null, bool? Shuffle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<int, DateTimeOffset?>? DuplicateDates = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SelectedSlot = null)
{
    internal const int QueueLimit = 50_000;
    private const int FileLimit = 32_000_000;

    internal static PlaybackSession? Read(string file)
    {
        var session = Workspace.TryRead<PlaybackSession>(file, FileLimit);
        if (session is not { Queue.Count: > 0 and <= QueueLimit, Index: >= 0, PositionMs: >= 0 } ||
            session.Index >= session.Queue.Count ||
            (session.DurationMs <= session.PositionMs && (session.PositionMs != 0 || session.DurationMs != 0)) ||
            session.DurationMs > PlaybackBuffer.FullSecondsLimit * 1000L ||
            session.OriginalOrder is { Length: > QueueLimit } ||
            session.DuplicateDates is { } dates && (session.OriginalOrder is not { } order ||
                dates.Count > order.Length || dates.Keys.Any(i => i < 0 || i >= order.Length)) ||
            session.Queue.Any(t => t is not { Id: > 0, Title: not null, Artist: not null, Album: not null,
                Cover: not null, Quality: not null, Seconds: >= 0 and <= 86400 }) ||
            session.SelectedSlot is int slot && (session.OriginalOrder is not { } slots ||
                slot < 0 || slot >= slots.Length || slots[slot] != session.Queue[session.Index].Id)) return null;
        return session.RepairLegacyShuffle();
    }

    // Older builds could save shuffle OFF with a single middle row pinned
    // ahead of the ordered playlist. Repair only that exact permutation.
    private PlaybackSession RepairLegacyShuffle()
    {
        if (Shuffle != false || DjMix || Source == null || Index != 0 ||
            OriginalOrder is not { Length: > 1 } order || order.Length != Queue.Count) return this;
        var current = Queue[0];
        int position = Array.IndexOf(order, current.Id);
        if (position <= 0 || Array.LastIndexOf(order, current.Id) != position) return this;
        for (int i = 1; i < Queue.Count; i++)
            if (Queue[i].Id != order[i <= position ? i - 1 : i]) return this;
        Queue.RemoveAt(0);
        Queue.Insert(position, current);
        return this with { Index = position, OriginalOrder = null, DuplicateDates = null, SelectedSlot = null };
    }

    internal void Write(string file)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Workspace.CompactJson);
        if (bytes.Length > FileLimit)
        {
            // Keep at least the playing track when a large queue has oversized metadata.
            var single = this with { Queue = [Queue[Index]], Index = 0, OriginalOrder = null, DuplicateDates = null, SelectedSlot = null, More = null };
            bytes = JsonSerializer.SerializeToUtf8Bytes(single, Workspace.CompactJson);
        }
        Workspace.AtomicWrite(file, bytes);
    }

    // Shuffle can keep only the selected occurrence of a repeated recording.
    // Store dates by source position, including an explicitly undated copy.
    internal static Dictionary<int, DateTimeOffset?>? CaptureDuplicateDates(Track[]? order)
    {
        if (order is not { Length: > 1 } || !order.Any(t => t.AddedAt.HasValue)) return null;
        var first = new Dictionary<long, int>(order.Length);
        Dictionary<int, DateTimeOffset?>? dates = null;
        for (int i = 0; i < order.Length; i++)
        {
            if (first.TryAdd(order[i].Id, i)) continue;
            int previous = first[order[i].Id];
            dates ??= [];
            dates[previous] = order[previous].AddedAt;
            dates[i] = order[i].AddedAt;
        }
        return dates;
    }

    internal List<Track> RestoreOriginalOrder()
    {
        if (OriginalOrder is not { Length: > 0 }) return [.. Queue];
        // A shuffled queue can contain fewer rows than the playlist, and
        // manual additions do not belong to the source playlist. Keep the
        // original positions of repeated IDs instead of grouping them.
        var first = new Dictionary<long, Track>();
        var repeated = new Dictionary<long, Queue<Track>>();
        foreach (var row in Queue)
        {
            if (first.TryAdd(row.Id, row)) continue;
            // Each occurrence can have its own playlist addition date.
            if (!repeated.TryGetValue(row.Id, out var copies))
                repeated[row.Id] = copies = new Queue<Track>([first[row.Id]]);
            copies.Enqueue(row);
        }
        var order = new List<Track>(OriginalOrder.Length);
        for (int i = 0; i < OriginalOrder.Length; i++)
        {
            long id = OriginalOrder[i];
            if (!first.TryGetValue(id, out var row)) continue;
            if (repeated.TryGetValue(id, out var copies) && copies.TryDequeue(out var copy)) row = copy;
            if (DuplicateDates != null && DuplicateDates.TryGetValue(i, out var date) && row.AddedAt != date)
                row = row with { AddedAt = date };
            // Only this slot may share the playing object if identical rows
            // collapsed into one during shuffle.
            if (i == SelectedSlot) row = Queue[Index];
            else if (SelectedSlot != null && ReferenceEquals(row, Queue[Index])) row = row with { };
            order.Add(row);
        }
        return order;
    }
}
