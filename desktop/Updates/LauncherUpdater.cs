using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace RadioMixer.Updates;

public enum UpdateState { Unconfigured, Current, Available, Ready, Error }
public sealed record UpdateStatus(UpdateState State, string? Version, string Message);

public enum UpdatePhase
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Verifying,
    ReadyToRestart,
    WaitingForGame,
    Applying,
    Failed
}

public enum UpdateFailureKind
{
    None,
    Unconfigured,
    Network,
    Verification,
    IncompatibleSchema,
    FileSystem,
    GameRunning,
    InstallAborted,
    Unknown
}

public readonly record struct UpdateDownloadProgress(
    long BytesReceived,
    long TotalBytes,
    int Percent);

public sealed record UpdateSnapshot(
    UpdatePhase Phase,
    string CurrentVersion,
    string? AvailableVersion,
    long DownloadBytesReceived,
    long DownloadTotalBytes,
    int DownloadPercent,
    UpdateFailureKind FailureKind,
    string LastError,
    string? JustUpdatedVersion);

public static class LauncherUpdater
{
    private const string ApplyFlag = "--onda-apply-update";
    private const string LegacyApplyFlag = "--radiomixer-apply-update";
    private const string RecoverFlag = "--onda-recover-update";
    private const string LegacyRecoverFlag = "--radiomixer-recover-update";
    private const string GameRunningMessage = "Chiudi il gioco prima di installare l’aggiornamento.";
    private const string InstallAbortedMessage = "Installazione annullata. È rimasta la versione precedente.";
    private const string VerificationFailedMessage = "Verifica dell’aggiornamento non riuscita. Nessun file installato.";
    private const string NetworkFailedMessage = "Canale di aggiornamento non raggiungibile. Riprova più tardi.";
    private const string FileSystemFailedMessage = "Impossibile preparare l’aggiornamento nella cartella del launcher.";
    private const string UnconfiguredMessage = "Aggiornamenti non configurati per questa build.";
    private const long ProgressThrottleMs = 100;

    private static readonly UpdateChannel? EmbeddedChannelValue = UpdateChannel.Embedded();
    private static volatile UpdateChannel? _channel = EmbeddedChannelValue;
    private static volatile Func<DateTimeOffset>? _clock;
    private static volatile Func<bool>? _gameRunning;
    private static readonly HttpClient Http = UpdateFeed.CreateClient();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object StateLock = new();
    private static Task _cleanup = Task.CompletedTask;
    private static string? _justUpdatedVersion;
    private static int _justUpdatedNotificationPending;
    private static int _postUpdateMaintenancePending;
    private static int _postUpdateRecorded;
    private static volatile UpdateSnapshot _snapshot = CreateInitialSnapshot(Current);

    private static UpdateChannel? Channel => _channel;
    private static DateTimeOffset UtcNow => _clock?.Invoke() ?? DateTimeOffset.UtcNow;
    internal static UpdateChannel? EmbeddedChannel => EmbeddedChannelValue;
    private static Version Current => NormalizeVersion(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0, 0));
    internal static Version CurrentVersionValue => Current;
    private static string? ProcessName => Path.GetFileName(Environment.ProcessPath);
    private static UpdateStage Stage => new(AppContext.BaseDirectory, Release.IsLegacyApp(ProcessName));
    internal static UpdateStage CurrentStage => Stage;

    internal static Version NormalizeVersion(Version version) =>
        new(Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static UpdateSnapshot CreateInitialSnapshot(Version version) => new(
        UpdatePhase.Idle,
        NormalizeVersion(version).ToString(4),
        null,
        0,
        0,
        0,
        UpdateFailureKind.None,
        "",
        null);

    // Internal test-only overrides for isolated loopback HTTP & simulated clock integration tests.
    // Shipped ONDA.exe cannot access internal APIs; passing null restores production defaults.
    internal static void ConfigureTestChannel(UpdateChannel? channel) =>
        _channel = channel ?? EmbeddedChannelValue;

    internal static void ConfigureTestClock(Func<DateTimeOffset>? clock) =>
        _clock = clock;

    internal static void ConfigureTestGameRunning(Func<bool>? gameRunning) =>
        _gameRunning = gameRunning;

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "A bundled entry assembly is required by design.")]
    private static bool IsBundle => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        Assembly.GetEntryAssembly()?.Location == string.Empty;

    public static bool IsConfigured => Channel != null && IsBundle && Release.IsLauncher(ProcessName);

    public static bool IsGameRunning => _gameRunning?.Invoke() ?? GameActivity.IsRunning();

    public const string StageDirectoryName = UpdateStage.DirectoryName;

    public static string LastInstallError { get; private set; } = "";

    public static UpdateSnapshot Snapshot => _snapshot;

    public static event Action<UpdateSnapshot>? StateChanged;

    public static UpdatePhase Phase => _snapshot.Phase;
    public static string CurrentVersion => _snapshot.CurrentVersion;
    public static string? AvailableVersion => _snapshot.AvailableVersion;
    public static long DownloadBytesReceived => _snapshot.DownloadBytesReceived;
    public static long DownloadTotalBytes => _snapshot.DownloadTotalBytes;
    public static int DownloadPercent => _snapshot.DownloadPercent;
    public static UpdateFailureKind FailureKind => _snapshot.FailureKind;
    public static string LastError => _snapshot.LastError;
    public static string? JustUpdatedVersion => Volatile.Read(ref _justUpdatedVersion);

    /// True when the launcher was just restarted after applying an update so startup
    /// maintenance can perform an immediate post-update storage cleanup sweep.
    public static bool PostUpdateMaintenancePending => Volatile.Read(ref _postUpdateMaintenancePending) != 0;

    public static bool ConsumePostUpdateMaintenance() =>
        Interlocked.Exchange(ref _postUpdateMaintenancePending, 0) != 0;

    /// Returns the newly installed version string (e.g. "1.0.0.67") ONCE after an update
    /// so the UI can show a one-shot post-update toast without clearing JustUpdatedVersion.
    public static string? ConsumeJustUpdatedNotification()
    {
        if (Interlocked.Exchange(ref _justUpdatedNotificationPending, 0) == 0)
            return null;
        return Volatile.Read(ref _justUpdatedVersion);
    }

    /// Clears the Settings post-update confirmation badge (e.g. when the user manually re-checks).
    public static void ClearJustUpdatedVersion()
    {
        Interlocked.Exchange(ref _justUpdatedNotificationPending, 0);
        string? previous = Interlocked.Exchange(ref _justUpdatedVersion, null);
        if (previous == null) return;
        UpdateSnapshot updated;
        lock (StateLock)
        {
            updated = _snapshot with { JustUpdatedVersion = null };
            if (updated == _snapshot) return;
            _snapshot = updated;
        }
        RaiseStateChanged(updated);
    }

    /// Refreshes ReadyToRestart <-> WaitingForGame cleanly when the game launches or closes.
    public static void RefreshGameState()
    {
        UpdateSnapshot? updated = null;
        lock (StateLock)
        {
            var current = _snapshot;
            if (current.Phase is not (UpdatePhase.ReadyToRestart or UpdatePhase.WaitingForGame))
                return;
            bool running = IsGameRunning;
            if (running && current.Phase == UpdatePhase.ReadyToRestart)
            {
                updated = current with
                {
                    Phase = UpdatePhase.WaitingForGame,
                    FailureKind = UpdateFailureKind.GameRunning,
                    LastError = GameRunningMessage
                };
                _snapshot = updated;
            }
            else if (!running && current.Phase == UpdatePhase.WaitingForGame)
            {
                updated = current with
                {
                    Phase = UpdatePhase.ReadyToRestart,
                    FailureKind = UpdateFailureKind.None,
                    LastError = ""
                };
                _snapshot = updated;
            }
        }
        if (updated != null)
            RaiseStateChanged(updated);
    }

    private static void PublishSnapshot(UpdateSnapshot next)
    {
        lock (StateLock)
        {
            if (_snapshot == next) return;
            _snapshot = next;
        }
        RaiseStateChanged(next);
    }

    private static void RaiseStateChanged(UpdateSnapshot snapshot)
    {
        var handlers = StateChanged;
        if (handlers == null) return;
        foreach (Action<UpdateSnapshot> handler in handlers.GetInvocationList())
        {
            try { handler(snapshot); }
            catch (Exception) { /* Isolate UI listeners from updater engine. */ }
        }
    }

    private static void RecordPostUpdate(string installedVersion, string? currentVersionOverride = null)
    {
        if (Interlocked.CompareExchange(ref _postUpdateRecorded, 1, 0) != 0)
            return;
        Interlocked.Exchange(ref _postUpdateMaintenancePending, 1);
        Volatile.Write(ref _justUpdatedVersion, installedVersion);
        Interlocked.Exchange(ref _justUpdatedNotificationPending, 1);
        UpdateSnapshot updated;
        lock (StateLock)
        {
            var baseSnap = currentVersionOverride == null
                ? _snapshot
                : _snapshot with { CurrentVersion = currentVersionOverride };
            updated = baseSnap with { JustUpdatedVersion = installedVersion };
            if (updated == _snapshot) return;
            _snapshot = updated;
        }
        RaiseStateChanged(updated);
    }

    private static void ApplyPostUpdateDetection(UpdateStage stage, Version current, bool hadBackup, bool hasWorker, bool failed, bool committedDuringApply = false)
    {
        bool committedRecovery = hadBackup && !stage.HasBackup;
        bool hadMarker = stage.ConsumePostUpdateMarker(out string? markerVersion);
        bool succeeded = !failed && (committedDuringApply || (!stage.HasBackup && (hasWorker || committedRecovery || hadMarker)));
        if (succeeded)
        {
            string currentText = NormalizeVersion(current).ToString(4);
            string updatedVersion = markerVersion != null && string.Equals(markerVersion, currentText, StringComparison.Ordinal)
                ? markerVersion
                : currentText;
            RecordPostUpdate(updatedVersion, currentText);
        }
    }

    internal static void ApplyPostUpdateFromStageForTests(UpdateStage stage, Version current) =>
        ApplyPostUpdateDetection(stage, current, hadBackup: false, hasWorker: File.Exists(stage.Worker), failed: File.Exists(stage.Failed));

    internal static void ResetPostUpdateStateForTests()
    {
        Interlocked.Exchange(ref _postUpdateMaintenancePending, 0);
        Interlocked.Exchange(ref _justUpdatedNotificationPending, 0);
        Interlocked.Exchange(ref _postUpdateRecorded, 0);
        Volatile.Write(ref _justUpdatedVersion, null);
    }

    internal static void ResetStateForTests(Version? current = null)
    {
        ResetPostUpdateStateForTests();
        _gameRunning = null;
        LastInstallError = "";
        lock (StateLock)
        {
            _snapshot = CreateInitialSnapshot(current ?? Current);
        }
    }

    public static Task<UpdateStatus> CheckAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => QueryAsync(false, null, null, cancellationToken), cancellationToken);

    public static Task<UpdateStatus> DownloadAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => QueryAsync(true, progress, null, cancellationToken), cancellationToken);

    public static Task<UpdateStatus> DownloadAsync(IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken = default) =>
        Task.Run(() => QueryAsync(true, null, progress, cancellationToken), cancellationToken);

    internal static Task<UpdateStatus> CheckWithAsync(UpdateChannel channel, HttpClient http, UpdateStage stage,
        Version current, CancellationToken cancellationToken = default, Func<DateTimeOffset>? clock = null) =>
        Task.Run(() => QueryCoreAsync(channel, http, stage, current, false, null, null, cancellationToken, clock), cancellationToken);

    internal static Task<UpdateStatus> DownloadWithAsync(UpdateChannel channel, HttpClient http, UpdateStage stage,
        Version current, IProgress<double>? progress = null, CancellationToken cancellationToken = default, Func<DateTimeOffset>? clock = null) =>
        Task.Run(() => QueryCoreAsync(channel, http, stage, current, true, progress, null, cancellationToken, clock), cancellationToken);

    internal static Task<UpdateStatus> DownloadWithAsync(UpdateChannel channel, HttpClient http, UpdateStage stage,
        Version current, IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken = default, Func<DateTimeOffset>? clock = null) =>
        Task.Run(() => QueryCoreAsync(channel, http, stage, current, true, null, progress, cancellationToken, clock), cancellationToken);

    private static bool InvalidPackage(Exception ex) =>
        ex is InvalidDataException or CryptographicException or JsonException or FormatException or FileNotFoundException;

    private static async Task<UpdateStatus> QueryAsync(bool download, IProgress<double>? progress,
        IProgress<UpdateDownloadProgress>? richProgress, CancellationToken token)
    {
        if (!IsConfigured)
        {
            PublishSnapshot(new UpdateSnapshot(
                UpdatePhase.Idle,
                Current.ToString(4),
                null,
                0,
                0,
                0,
                UpdateFailureKind.Unconfigured,
                UnconfiguredMessage,
                JustUpdatedVersion));
            return new(UpdateState.Unconfigured, null, UnconfiguredMessage);
        }
        await _cleanup.WaitAsync(token).ConfigureAwait(false);
        return await QueryCoreAsync(Channel!, Http, Stage, Current, download, progress, richProgress, token, _clock).ConfigureAwait(false);
    }

    private static async Task<UpdateStatus> QueryCoreAsync(UpdateChannel channel, HttpClient http, UpdateStage stage,
        Version current, bool download, IProgress<double>? progress, IProgress<UpdateDownloadProgress>? richProgress,
        CancellationToken token, Func<DateTimeOffset>? clock = null)
    {
        var currentVersion = NormalizeVersion(current);
        string currentVersionText = currentVersion.ToString(4);
        DateTimeOffset Now() => clock?.Invoke() ?? DateTimeOffset.UtcNow;

        UpdateSnapshot MakeSnapshot(
            UpdatePhase phase,
            string? availableVersion = null,
            long received = 0,
            long total = 0,
            int percent = 0,
            UpdateFailureKind failure = UpdateFailureKind.None,
            string error = "") => new(
                phase,
                currentVersionText,
                availableVersion,
                received,
                total,
                percent,
                failure,
                error,
                JustUpdatedVersion);

        await Gate.WaitAsync(token).ConfigureAwait(false);
        var previousSnapshot = _snapshot;
        string? knownAvailableVersion = previousSnapshot.AvailableVersion;
        try
        {
            PublishSnapshot(MakeSnapshot(UpdatePhase.Checking, knownAvailableVersion));

            if (stage.HasBackup || File.Exists(stage.Failed) || stage.HasPending)
            {
                using var lease = stage.Acquire();
                if (stage.HasBackup)
                {
                    if (!stage.HasAppBackup || stage.IsCommittedFor(channel, currentVersion, Now()))
                        stage.RecoverInterrupted(channel, currentVersion, () => IsGameRunning, Now());
                    else
                        stage.EnsureClean();
                }
                if (File.Exists(stage.Failed))
                {
                    UpdateStage.Delete(stage.Failed);
                    if (!stage.HasBackup) stage.DiscardPending();
                    PublishSnapshot(MakeSnapshot(
                        UpdatePhase.Failed,
                        knownAvailableVersion,
                        failure: UpdateFailureKind.InstallAborted,
                        error: InstallAbortedMessage));
                    return new(UpdateState.Error, null, InstallAbortedMessage);
                }
                if (File.Exists(stage.Manifest))
                {
                    try
                    {
                        var ready = stage.Verify(channel, currentVersion, Now());
                        long readyBytes = UpdateFeed.ComputeExpectedDownloadBytes(stage, ready);
                        progress?.Report(1d);
                        richProgress?.Report(new UpdateDownloadProgress(readyBytes, readyBytes, 100));
                        bool gameRunning = IsGameRunning;
                        PublishSnapshot(MakeSnapshot(
                            gameRunning ? UpdatePhase.WaitingForGame : UpdatePhase.ReadyToRestart,
                            ready.Version,
                            readyBytes,
                            readyBytes,
                            100,
                            gameRunning ? UpdateFailureKind.GameRunning : UpdateFailureKind.None,
                            gameRunning ? GameRunningMessage : ""));
                        return new(UpdateState.Ready, ready.Version, "Aggiornamento pronto. Riavvia per installarlo.");
                    }
                    catch (Exception ex) when (InvalidPackage(ex)) { stage.DiscardPending(); }
                }
                else if (stage.HasPending)
                {
                    stage.DiscardPending();
                }
            }

            var feed = new UpdateFeed(channel, http, clock);
            var (release, bytes) = await feed.ReadAsync(token).ConfigureAwait(false);
            if (new Version(release.Version) <= currentVersion)
            {
                PublishSnapshot(MakeSnapshot(UpdatePhase.UpToDate));
                return new(UpdateState.Current, currentVersionText, "Hai già la versione più recente.");
            }

            knownAvailableVersion = release.Version;
            long expectedBytes = UpdateFeed.ComputeExpectedDownloadBytes(stage, release);
            if (!download)
            {
                PublishSnapshot(MakeSnapshot(UpdatePhase.Available, release.Version, 0, expectedBytes, 0));
                return new(UpdateState.Available, release.Version, "Nuova versione disponibile.");
            }

            int lastPublishedPercent = -1;
            long lastPublishedBytes = -1;
            long lastPublishedTick = 0;
            long finalTotalBytes = expectedBytes;

            void OnByteProgress(long received, long total)
            {
                if (received < lastPublishedBytes || (total > 0 && total != finalTotalBytes))
                {
                    lastPublishedPercent = -1;
                    lastPublishedBytes = -1;
                    lastPublishedTick = 0;
                }
                finalTotalBytes = total;
                int percent = total > 0 ? (int)Math.Clamp(received * 100L / total, 0, received >= total ? 100 : 99) : 0;
                long nowTick = Environment.TickCount64;
                bool isFirst = lastPublishedPercent < 0;
                bool percentAdvanced = percent > lastPublishedPercent;
                bool timeElapsed = received > lastPublishedBytes && (nowTick - lastPublishedTick) >= ProgressThrottleMs;
                bool isFinal = total > 0 && received >= total && lastPublishedBytes < total;
                if (!isFirst && !percentAdvanced && !timeElapsed && !isFinal)
                    return;

                lastPublishedPercent = percent;
                lastPublishedBytes = received;
                lastPublishedTick = nowTick;

                richProgress?.Report(new UpdateDownloadProgress(received, total, percent));
                if (!isFinal)
                {
                    PublishSnapshot(MakeSnapshot(
                        UpdatePhase.Downloading,
                        release.Version,
                        received,
                        total,
                        percent));
                }
            }

            void OnVerifying()
            {
                PublishSnapshot(MakeSnapshot(
                    UpdatePhase.Verifying,
                    release.Version,
                    finalTotalBytes,
                    finalTotalBytes,
                    100));
            }

            PublishSnapshot(MakeSnapshot(UpdatePhase.Downloading, release.Version, 0, expectedBytes, 0));
            await feed.DownloadAsync(stage, release, bytes, progress, OnByteProgress, OnVerifying, token).ConfigureAwait(false);

            bool waitingForGame = IsGameRunning;
            PublishSnapshot(MakeSnapshot(
                waitingForGame ? UpdatePhase.WaitingForGame : UpdatePhase.ReadyToRestart,
                release.Version,
                finalTotalBytes,
                finalTotalBytes,
                100,
                waitingForGame ? UpdateFailureKind.GameRunning : UpdateFailureKind.None,
                waitingForGame ? GameRunningMessage : ""));
            return new(UpdateState.Ready, release.Version, "Aggiornamento pronto. Riavvia per installarlo.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var restoredPhase = previousSnapshot.Phase is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Verifying
                ? UpdatePhase.Idle
                : previousSnapshot.Phase;
            PublishSnapshot(MakeSnapshot(restoredPhase, restoredPhase == UpdatePhase.Idle ? null : previousSnapshot.AvailableVersion));
            throw;
        }
        catch (InvalidDataException ex) when (Release.IsIncompatibleSchema(ex))
        {
            PublishSnapshot(MakeSnapshot(
                UpdatePhase.Failed,
                knownAvailableVersion,
                failure: UpdateFailureKind.IncompatibleSchema,
                error: Release.IncompatibleSchemaMessage));
            return new(UpdateState.Error, null, Release.IncompatibleSchemaMessage);
        }
        catch (Exception ex) when (InvalidPackage(ex))
        {
            PublishSnapshot(MakeSnapshot(
                UpdatePhase.Failed,
                knownAvailableVersion,
                failure: UpdateFailureKind.Verification,
                error: VerificationFailedMessage));
            return new(UpdateState.Error, null, VerificationFailedMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException or SocketException or OperationCanceledException)
        {
            PublishSnapshot(MakeSnapshot(
                UpdatePhase.Failed,
                knownAvailableVersion,
                failure: UpdateFailureKind.Network,
                error: NetworkFailedMessage));
            return new(UpdateState.Error, null, NetworkFailedMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PublishSnapshot(MakeSnapshot(
                UpdatePhase.Failed,
                knownAvailableVersion,
                failure: UpdateFailureKind.FileSystem,
                error: FileSystemFailedMessage));
            return new(UpdateState.Error, null, FileSystemFailedMessage);
        }
        finally { Gate.Release(); }
    }

    public static Task<bool> StartInstallAsync() => Task.Run(StartInstall);

    public static bool StartInstall()
    {
        LastInstallError = "Aggiornamento non disponibile.";
        if (!IsConfigured || !Gate.Wait(0)) return false;
        try
        {
            var stage = Stage;
            using var lease = stage.Acquire();
            var ready = stage.Verify(Channel!, Current, UtcNow);
            if (IsGameRunning)
            {
                LastInstallError = GameRunningMessage;
                PublishSnapshot(_snapshot with
                {
                    Phase = UpdatePhase.WaitingForGame,
                    CurrentVersion = Current.ToString(4),
                    AvailableVersion = ready.Version,
                    DownloadPercent = 100,
                    FailureKind = UpdateFailureKind.GameRunning,
                    LastError = GameRunningMessage,
                    JustUpdatedVersion = JustUpdatedVersion
                });
                return false;
            }
            PublishSnapshot(_snapshot with
            {
                Phase = UpdatePhase.Applying,
                CurrentVersion = Current.ToString(4),
                AvailableVersion = ready.Version,
                DownloadPercent = 100,
                FailureKind = UpdateFailureKind.None,
                LastError = "",
                JustUpdatedVersion = JustUpdatedVersion
            });
            LaunchWorker(stage, stage.Legacy ? LegacyApplyFlag : ApplyFlag);
            LastInstallError = "";
            return true;
        }
        catch (InvalidDataException ex) when (Release.IsIncompatibleSchema(ex))
        {
            LastInstallError = Release.IncompatibleSchemaMessage;
            PublishSnapshot(_snapshot with
            {
                Phase = UpdatePhase.Failed,
                CurrentVersion = Current.ToString(4),
                FailureKind = UpdateFailureKind.IncompatibleSchema,
                LastError = LastInstallError,
                JustUpdatedVersion = JustUpdatedVersion
            });
            return false;
        }
        catch (Exception)
        {
            LastInstallError = "Avvio dell’aggiornamento non riuscito. Controlla la cartella e riprova.";
            PublishSnapshot(_snapshot with
            {
                Phase = UpdatePhase.Failed,
                CurrentVersion = Current.ToString(4),
                FailureKind = UpdateFailureKind.FileSystem,
                LastError = LastInstallError,
                JustUpdatedVersion = JustUpdatedVersion
            });
            return false;
        }
        finally { Gate.Release(); }
    }

    private static void LaunchWorker(UpdateStage stage, string flag)
    {
        UpdateStage.Delete(stage.Worker);
        using var app = UpdateStage.Open(stage.App);
        var existing = Artifact.Measure(app);
        File.Copy(stage.App, stage.Worker, overwrite: false);
        using var worker = UpdateStage.Open(stage.Worker);
        existing.Verify(worker);
        using var parent = Process.GetCurrentProcess();
        var start = StartInfo(stage.Worker);
        start.ArgumentList.Add(flag);
        start.ArgumentList.Add(parent.Id.ToString());
        start.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString());
        using var child = Process.Start(start) ?? throw new IOException();
    }

    private static ProcessStartInfo StartInfo(string path) => new(path)
    {
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(path)!,
        CreateNoWindow = true
    };

    // Call before acquiring a single-instance mutex or constructing any WPF window.
    public static bool TryHandleApply(string[] args)
    {
        if (args is ["--verify-installation"]) return false;
        if (args.Length != 0 && args[0] is ApplyFlag or LegacyApplyFlag)
        {
            try
            {
                if (Channel != null && IsBundle && args.Length == 3 && int.TryParse(args[1], out var pid) &&
                    long.TryParse(args[2], out var ticks) && pid > 0 && ticks > 0)
                    RunWorker(pid, ticks, args[0] == LegacyApplyFlag);
            }
            catch (Exception) { /* Fail closed. A partial replacement retains the previous files for recovery. */ }
            return true;
        }
        if (args.Length != 0 && args[0] is RecoverFlag or LegacyRecoverFlag)
        {
            try
            {
                if (Channel != null && IsBundle && args.Length == 3 && int.TryParse(args[1], out var pid) &&
                    long.TryParse(args[2], out var ticks) && pid > 0 && ticks > 0)
                    RunRecoveryWorker(pid, ticks, args[0] == LegacyRecoverFlag);
            }
            catch (Exception) { /* Fail closed. Recovery retains backups if restoration cannot complete safely. */ }
            return true;
        }
        if (IsConfigured)
        {
            var stage = Stage;
            bool hadBackup = stage.HasBackup;
            if (hadBackup && TryRecoverOnStartup(stage)) return true;
            bool hasWorker = File.Exists(stage.Worker);
            bool failed = File.Exists(stage.Failed);
            // Apply.exe keeps .previous backups and holds the busy lease during its 4s early-exit watchdog
            // before deleting backups and writing post-update. Detecting the cryptographically verified
            // committed installation here ensures JustUpdatedVersion and PostUpdateMaintenancePending
            // are immediately ready on startup at T+0.1s (for both v1.0.0.66->v1.0.0.67 and v1.0.0.67+).
            bool committedDuringApply = hasWorker && !failed && stage.HasBackup &&
                stage.IsCommittedFor(Channel!, Current, UtcNow);
            ApplyPostUpdateDetection(stage, Current, hadBackup, hasWorker, failed, committedDuringApply);
            if (hasWorker) _cleanup = Task.Run(CleanupWorkerAsync);
            else if (Directory.Exists(stage.Folder) && !stage.HasBackup && !stage.HasPending)
                _cleanup = Task.Run(CleanupStaleStageAsync);
        }
        return false;
    }

    private static void CleanupStaleStageAsync()
    {
        try
        {
            var stage = Stage;
            using var lease = stage.TryAcquire();
            if (lease == null || stage.HasBackup || stage.HasPending) return;
            stage.CleanupStaleTempFiles();
        }
        catch (Exception) { }
    }

    private static bool TryRecoverOnStartup(UpdateStage stage)
    {
        try
        {
            using var lease = stage.TryAcquire();
            if (lease == null || !stage.HasBackup) return false;
            if (!stage.HasAppBackup || stage.IsCommittedFor(Channel!, Current, UtcNow))
            {
                stage.RecoverInterrupted(Channel, Current, () => IsGameRunning, UtcNow);
                return false;
            }
            if (IsGameRunning) return false;
            if (stage.ReadVerifiedTransaction(Channel!, UtcNow) == null) return false;
            LaunchWorker(stage, stage.Legacy ? LegacyRecoverFlag : RecoverFlag);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static async Task CleanupWorkerAsync()
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                var stage = Stage;
                using var lease = stage.Acquire();
                UpdateStage.Delete(stage.Worker);
                if (!stage.HasBackup && !stage.HasPending)
                {
                    // Consume any post-update marker written after Apply.exe's 4s watchdog completed
                    // (guarded against double-firing if TryHandleApply already recorded post-update).
                    ApplyPostUpdateDetection(stage, Current, hadBackup: false, hasWorker: false, failed: File.Exists(stage.Failed));
                    UpdateStage.Delete(stage.PostUpdateMarker);
                    stage.CleanupStaleTempFiles();
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500).ConfigureAwait(false);
            }
            catch (Exception) { return; }
        }
    }

    private static bool WaitForParentExit(int parentPid, long parentStart)
    {
        Process? parent = null;
        try
        {
            parent = Process.GetProcessById(parentPid);
            if (parent.StartTime.ToUniversalTime().Ticks != parentStart || !parent.WaitForExit(60000)) return false;
        }
        catch (ArgumentException) { /* The parent closed before the helper completed startup. */ }
        catch (InvalidOperationException) when (parent is { HasExited: true }) { /* The parent exited before StartTime could be queried. */ }
        finally { parent?.Dispose(); }
        return true;
    }

    private static void RunRecoveryWorker(int parentPid, long parentStart, bool legacy)
    {
        string? path = Environment.ProcessPath;
        var root = Path.GetDirectoryName(path) is { } folder ? Directory.GetParent(folder) : null;
        if (root == null) return;
        var stage = new UpdateStage(root.FullName, legacy);
        if (!string.Equals(path, stage.Worker, StringComparison.OrdinalIgnoreCase)) return;
        if (!WaitForParentExit(parentPid, parentStart)) return;

        using var lease = stage.Acquire();
        if (!stage.HasBackup) return;
        var tx = stage.ReadVerifiedTransaction(Channel!, UtcNow);
        if (tx == null) return;
        stage.RecoverInterrupted(Channel!, Current, () => IsGameRunning, UtcNow);
        stage.EnsureClean();
        using var app = UpdateStage.Open(stage.App);
        tx.OriginalApp.Verify(app);
        using var attest = tx.OriginalAttest == null ? null : UpdateStage.Open(stage.Attest);
        if (attest != null) tx.OriginalAttest!.Verify(attest);
        else if (tx.CreatedAttest && UpdateStage.IsFile(stage.Attest))
            throw new InvalidDataException("Ripristino del modulo di attestazione non coerente.");
        using var restored = Process.Start(StartInfo(stage.App));
    }

    private static void RunWorker(int parentPid, long parentStart, bool legacy)
    {
        string? path = Environment.ProcessPath;
        var root = Path.GetDirectoryName(path) is { } folder ? Directory.GetParent(folder) : null;
        if (root == null) return;
        var stage = new UpdateStage(root.FullName, legacy);
        if (!string.Equals(path, stage.Worker, StringComparison.OrdinalIgnoreCase)) return;
        if (!WaitForParentExit(parentPid, parentStart)) return;

        using var lease = stage.Acquire();
        using var helper = UpdateStage.Open(stage.Worker);
        var original = Artifact.Measure(helper);
        using (var app = UpdateStage.Open(stage.App)) original.Verify(app);
        bool started = false;
        try
        {
            var release = stage.Verify(Channel!, Current, UtcNow);
            stage.ReplaceAndStart(release, original, () => IsGameRunning, () =>
            {
                var verifyInfo = StartInfo(stage.App);
                verifyInfo.ArgumentList.Add("--verify-installation");
                using (var verify = Process.Start(verifyInfo) ?? throw new IOException())
                {
                    if (!verify.WaitForExit(45000))
                    {
                        try { verify.Kill(entireProcessTree: true); verify.WaitForExit(5000); } catch { }
                        throw new IOException("Verifica della nuova installazione scaduta.");
                    }
                    if (verify.ExitCode != 0)
                        throw new IOException($"Verifica della nuova installazione non riuscita ({verify.ExitCode}).");
                }
                using var next = Process.Start(StartInfo(stage.App)) ?? throw new IOException();
                if (next.WaitForExit(4000)) throw new IOException("Chiusura imprevista del nuovo launcher.");
                started = true;
            });
        }
        catch (Exception) when (!started)
        {
            // Restart only if all files rolled back and the original launcher still matches this helper.
            stage.EnsureClean();
            using var app = UpdateStage.Open(stage.App);
            original.Verify(app);
            try
            {
                UpdateStage.Delete(stage.Failed);
                using var marker = File.Open(stage.Failed, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) { }
            using var previous = Process.Start(StartInfo(stage.App));
        }
    }
}
