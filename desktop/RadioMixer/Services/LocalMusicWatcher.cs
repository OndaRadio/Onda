using System.ComponentModel;

namespace RadioMixer.Services;

// One background owner for subscriptions, drive probes, recovery and change notifications.
// Update and Dispose never open a volume or wait for a filesystem operation on the UI thread.
internal sealed class LocalMusicWatcher : IDisposable
{
    private const int MaxRoots = 32, QuietMs = 1300, MaxDelayMs = 15_000;
    private const int CheckMs = 30_000, RetryMs = 8_000, PollMs = 180_000;
    private const long Never = long.MaxValue;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly Action _onChange;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private string[] _requested = [];
    private bool _disposed;
    private long _notifyAt = Never, _deadline = Never, _repairAt = Never;

    public LocalMusicWatcher(Action onChange)
    {
        _onChange = onChange ?? throw new ArgumentNullException(nameof(onChange));
        _ = Task.Run(RunAsync);
    }

    public void Update(IReadOnlyList<string> folders)
    {
        lock (_gate)
        {
            if (_disposed || _requested.SequenceEqual(folders, Paths)) return;
            _requested = folders.ToArray();
            if (_requested.Length == 0) _notifyAt = _deadline = Never;
            Wake();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Wake();
        }
    }

    // All producers hold _gate. Bursts of write/rename events need just one pending wake.
    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    private void Changed(bool repair = false)
    {
        lock (_gate)
        {
            if (_disposed || _requested.Length == 0) return;
            long now = Environment.TickCount64;
            bool first = _notifyAt == Never;
            if (first) _deadline = now + MaxDelayMs;
            _notifyAt = Math.Min(now + QuietMs, _deadline);
            if (repair) _repairAt = Math.Min(_repairAt, now + RetryMs);
            if (first || repair) Wake();
        }
    }

    // Library paths are already absolute. Keep the validation here lexical until the drive
    // type has been checked. In particular, never normalize a UNC or device path through IO.
    private static IEnumerable<string> Roots(IEnumerable<string> folders)
    {
        var unique = new HashSet<string>(Paths);
        foreach (var raw in folders)
        {
            if (raw is not { Length: >= 3 } || !char.IsAsciiLetter(raw[0]) || raw[1] != ':' ||
                raw[2] is not ('\\' or '/') || raw.AsSpan(2).Contains(':')) continue;
            string path = Path.TrimEndingDirectorySeparator(raw.Replace('/', '\\'));
            if (path.Length > 3 && path[3..].Split('\\').Any(p => p.Length == 0 || p is "." or "..")) continue;
            unique.Add(path);
        }
        foreach (string path in unique)
        {
            string? parent = Path.GetDirectoryName(path);
            while (parent != null && !unique.Contains(parent)) parent = Path.GetDirectoryName(parent);
            if (parent == null) yield return path;
        }
    }

    private sealed class Source(string path) : IDisposable
    {
        public string Path { get; } = path;
        public volatile FileSystemWatcher? Files, Directories;
        public bool Probed;
        public DateTime? Created;
        public int Failed;

        public void Dispose()
        {
            var files = Files;
            var directories = Directories;
            Files = Directories = null;
            files?.Dispose();
            directories?.Dispose();
        }
    }

    private static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException or
        Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException or System.Security.SecurityException;

    private static DateTime? Probe(string path)
    {
        try
        {
            if (new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
                return null;
            // Visit parents first: a junction must not redirect a probe to a network share.
            for (int start = 3; ; )
            {
                int separator = path.IndexOf('\\', start);
                var attributes = File.GetAttributes(separator < 0 ? path : path[..separator]);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline |
                    FileAttributes.Device)) != FileAttributes.Directory) return null;
                if (separator < 0) return Directory.GetCreationTimeUtc(path);
                start = separator + 1;
            }
        }
        catch (Exception ex) when (FileError(ex)) { return null; }
    }

    private void Start(Source source)
    {
        void OnEvent(object sender, FileSystemEventArgs e)
        {
            if (ReferenceEquals(sender, source.Directories) ||
                ReferenceEquals(sender, source.Files) && (LocalMusicLibrary.IsSupported(e.Name) ||
                    e is RenamedEventArgs rename && LocalMusicLibrary.IsSupported(rename.OldName))) Changed();
        }

        void OnError(object sender, ErrorEventArgs e)
        {
            if (!ReferenceEquals(sender, source.Files) && !ReferenceEquals(sender, source.Directories)) return;
            // A buffer overflow loses events but leaves ReadDirectoryChangesW active.
            bool repair = e.GetException() is not InternalBufferOverflowException;
            if (repair && Interlocked.Exchange(ref source.Failed, 1) != 0) return;
            Changed(repair);
        }

        // Separate directory names from files so that a moved album (including a dotted name)
        // is visible even on deletion, without treating index/cache/temp writes as music.
        source.Files = new FileSystemWatcher(source.Path)
        {
            IncludeSubdirectories = true, InternalBufferSize = 32 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
        };
        source.Directories = new FileSystemWatcher(source.Path)
        {
            IncludeSubdirectories = true, NotifyFilter = NotifyFilters.DirectoryName
        };
        foreach (var watcher in new[] { source.Files, source.Directories })
        {
            watcher.Created += OnEvent;
            watcher.Deleted += OnEvent;
            watcher.Renamed += OnEvent;
            watcher.Error += OnError;
        }
        source.Files.Changed += OnEvent;
        source.Directories.EnableRaisingEvents = true;
        source.Files.EnableRaisingEvents = true;
    }

    private void Check(Source source)
    {
        DateTime? created = Probe(source.Path);
        bool replaced = source.Probed && created != source.Created;
        bool failed = Interlocked.Exchange(ref source.Failed, 0) != 0;
        bool arming = source.Files == null || failed;
        source.Created = created;
        source.Probed = true;
        if (failed || replaced || created == null) source.Dispose();
        if (created != null && source.Files == null)
        {
            try { Start(source); }
            catch (Exception ex) when (FileError(ex)) { source.Dispose(); }
        }
        // Cover the gap between directory enumeration and the watcher being
        // armed, also on the first import of a large folder.
        if (replaced || (arming && source.Files != null)) Changed();
    }

    private async Task RunAsync()
    {
        var sources = new Dictionary<string, Source>(Paths);
        string[]? previous = null;
        bool excess = false;
        long checkAt = Never, pollAt = Never;
        try
        {
            while (true)
            {
                string[] requested;
                lock (_gate)
                {
                    if (_disposed) break;
                    requested = _requested;
                    checkAt = Math.Min(checkAt, _repairAt);
                    _repairAt = Never;
                }

                if (!ReferenceEquals(previous, requested))
                {
                    var roots = Roots(requested).Take(MaxRoots + 1).ToArray();
                    excess = roots.Length > MaxRoots;
                    var wanted = roots.Take(MaxRoots).ToHashSet(Paths);
                    foreach (var path in sources.Keys.Where(p => !wanted.Contains(p)).ToArray())
                    {
                        sources[path].Dispose();
                        sources.Remove(path);
                    }
                    foreach (var path in wanted)
                        if (!sources.ContainsKey(path)) sources.Add(path, new Source(path));
                    previous = requested;
                    checkAt = 0;
                }

                if (Environment.TickCount64 >= checkAt)
                {
                    bool retry = false, poll = excess;
                    foreach (var source in sources.Values)
                    {
                        lock (_gate) if (_disposed || !ReferenceEquals(requested, _requested)) break;
                        Check(source);
                        if (source.Files != null) continue;
                        retry = true;
                        poll |= source.Created != null;
                    }
                    long now = Environment.TickCount64;
                    checkAt = sources.Count == 0 ? Never : now + (retry ? RetryMs : CheckMs);
                    pollAt = poll ? Math.Min(pollAt, now + PollMs) : Never;
                }

                if (Environment.TickCount64 >= pollAt)
                {
                    // One shared low-frequency fallback, not a timer or watcher per extra root.
                    pollAt = Environment.TickCount64 + PollMs;
                    Changed();
                }

                int delay;
                lock (_gate)
                {
                    if (_disposed) break;
                    if (!ReferenceEquals(requested, _requested)) continue;
                    if (sources.Count == 0) _notifyAt = _deadline = Never;
                    long now = Environment.TickCount64;
                    if (_notifyAt <= now)
                    {
                        _notifyAt = _deadline = Never;
                        delay = 0;
                    }
                    else
                    {
                        long due = Math.Min(_notifyAt, Math.Min(pollAt, checkAt));
                        delay = due == Never ? Timeout.Infinite : (int)Math.Clamp(due - now, 1, int.MaxValue);
                    }
                }
                if (delay != 0) await _wake.WaitAsync(delay).ConfigureAwait(false);
                else
                {
                    try { _onChange(); }
                    catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { }
                }
            }
        }
        finally
        {
            foreach (var source in sources.Values) source.Dispose();
            lock (_gate)
            {
                _disposed = true;
                _wake.Dispose();
            }
        }
    }
}
