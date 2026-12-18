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

public static class LauncherUpdater
{
    private const string ApplyFlag = "--onda-apply-update";
    private const string LegacyApplyFlag = "--radiomixer-apply-update";
    private const string RecoverFlag = "--onda-recover-update";
    private const string LegacyRecoverFlag = "--radiomixer-recover-update";
    private static readonly UpdateChannel? EmbeddedChannelValue = UpdateChannel.Embedded();
    private static volatile UpdateChannel? _channel = EmbeddedChannelValue;
    private static volatile Func<DateTimeOffset>? _clock;
    private static readonly HttpClient Http = UpdateFeed.CreateClient();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Task _cleanup = Task.CompletedTask;
    private static UpdateChannel? Channel => _channel;
    private static DateTimeOffset UtcNow => _clock?.Invoke() ?? DateTimeOffset.UtcNow;
    internal static UpdateChannel? EmbeddedChannel => EmbeddedChannelValue;
    private static Version Current => NormalizeVersion(Assembly.GetEntryAssembly()!.GetName().Version!);
    internal static Version CurrentVersion => Current;
    private static string? ProcessName => Path.GetFileName(Environment.ProcessPath);
    private static UpdateStage Stage => new(AppContext.BaseDirectory, Release.IsLegacyApp(ProcessName));
    internal static UpdateStage CurrentStage => Stage;

    internal static Version NormalizeVersion(Version version) =>
        new(Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build), Math.Max(0, version.Revision));

    // Internal test-only overrides for isolated loopback HTTP & simulated clock integration tests.
    // Shipped ONDA.exe cannot access internal APIs; passing null restores production defaults.
    internal static void ConfigureTestChannel(UpdateChannel? channel) =>
        _channel = channel ?? EmbeddedChannelValue;

    internal static void ConfigureTestClock(Func<DateTimeOffset>? clock) =>
        _clock = clock;

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "A bundled entry assembly is required by design.")]
    private static bool IsBundle => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        Assembly.GetEntryAssembly()?.Location == string.Empty;

    public static bool IsConfigured => Channel != null && IsBundle && Release.IsLauncher(ProcessName);

    public static string LastInstallError { get; private set; } = "";

    public static Task<UpdateStatus> CheckAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => QueryAsync(false, null, cancellationToken), cancellationToken);

    public static Task<UpdateStatus> DownloadAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => QueryAsync(true, progress, cancellationToken), cancellationToken);

    internal static Task<UpdateStatus> CheckWithAsync(UpdateChannel channel, HttpClient http, UpdateStage stage,
        Version current, CancellationToken cancellationToken = default, Func<DateTimeOffset>? clock = null) =>
        Task.Run(() => QueryCoreAsync(channel, http, stage, current, false, null, cancellationToken, clock), cancellationToken);

    internal static Task<UpdateStatus> DownloadWithAsync(UpdateChannel channel, HttpClient http, UpdateStage stage,
        Version current, IProgress<double>? progress = null, CancellationToken cancellationToken = default, Func<DateTimeOffset>? clock = null) =>
        Task.Run(() => QueryCoreAsync(channel, http, stage, current, true, progress, cancellationToken, clock), cancellationToken);

    private static bool InvalidPackage(Exception ex) =>
        ex is InvalidDataException or CryptographicException or JsonException or FormatException or FileNotFoundException;

    private static async Task<UpdateStatus> QueryAsync(bool download, IProgress<double>? progress, CancellationToken token)
    {
        if (!IsConfigured) return new(UpdateState.Unconfigured, null, "Aggiornamenti non configurati per questa build.");
        await _cleanup.WaitAsync(token).ConfigureAwait(false);
        return await QueryCoreAsync(Channel!, Http, Stage, Current, download, progress, token, _clock).ConfigureAwait(false);
    }

    private static async Task<UpdateStatus> QueryCoreAsync(UpdateChannel channel, HttpClient http, UpdateStage stage,
        Version current, bool download, IProgress<double>? progress, CancellationToken token, Func<DateTimeOffset>? clock = null)
    {
        var currentVersion = NormalizeVersion(current);
        DateTimeOffset Now() => clock?.Invoke() ?? DateTimeOffset.UtcNow;
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (stage.HasBackup || File.Exists(stage.Failed) || stage.HasPending)
            {
                using var lease = stage.Acquire();
                if (stage.HasBackup)
                {
                    if (!stage.HasAppBackup || stage.IsCommittedFor(channel, currentVersion, Now()))
                        stage.RecoverInterrupted(channel, currentVersion, GameActivity.IsRunning, Now());
                    else
                        stage.EnsureClean();
                }
                if (File.Exists(stage.Failed))
                {
                    UpdateStage.Delete(stage.Failed);
                    if (!stage.HasBackup) stage.DiscardPending();
                    return new(UpdateState.Error, null, "Installazione annullata. È rimasta la versione precedente.");
                }
                if (File.Exists(stage.Manifest))
                {
                    try
                    {
                        var ready = stage.Verify(channel, currentVersion, Now());
                        progress?.Report(1d);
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
                return new(UpdateState.Current, currentVersion.ToString(4), "Hai già la versione più recente.");
            if (!download) return new(UpdateState.Available, release.Version, "Nuova versione disponibile.");
            await feed.DownloadAsync(stage, release, bytes, progress, token).ConfigureAwait(false);
            return new(UpdateState.Ready, release.Version, "Aggiornamento pronto. Riavvia per installarlo.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (InvalidDataException ex) when (Release.IsIncompatibleSchema(ex))
        {
            return new(UpdateState.Error, null, Release.IncompatibleSchemaMessage);
        }
        catch (Exception ex) when (InvalidPackage(ex))
        {
            return new(UpdateState.Error, null, "Verifica dell’aggiornamento non riuscita. Nessun file installato.");
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException or SocketException or OperationCanceledException)
        {
            return new(UpdateState.Error, null, "Canale di aggiornamento non raggiungibile. Riprova più tardi.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(UpdateState.Error, null, "Impossibile preparare l’aggiornamento nella cartella del launcher.");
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
            stage.Verify(Channel!, Current, UtcNow);
            if (GameActivity.IsRunning())
            {
                LastInstallError = "Chiudi il gioco prima di installare l’aggiornamento.";
                return false;
            }
            LaunchWorker(stage, stage.Legacy ? LegacyApplyFlag : ApplyFlag);
            LastInstallError = "";
            return true;
        }
        catch (InvalidDataException ex) when (Release.IsIncompatibleSchema(ex))
        {
            LastInstallError = Release.IncompatibleSchemaMessage;
            return false;
        }
        catch (Exception)
        {
            LastInstallError = "Avvio dell’aggiornamento non riuscito. Controlla la cartella e riprova.";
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
            if (stage.HasBackup && TryRecoverOnStartup(stage)) return true;
            if (File.Exists(stage.Worker)) _cleanup = Task.Run(CleanupWorkerAsync);
        }
        return false;
    }

    private static bool TryRecoverOnStartup(UpdateStage stage)
    {
        try
        {
            using var lease = stage.TryAcquire();
            if (lease == null || !stage.HasBackup) return false;
            if (!stage.HasAppBackup || stage.IsCommittedFor(Channel!, Current, UtcNow))
            {
                stage.RecoverInterrupted(Channel, Current, GameActivity.IsRunning, UtcNow);
                return false;
            }
            if (GameActivity.IsRunning()) return false;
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
        stage.RecoverInterrupted(Channel!, Current, GameActivity.IsRunning, UtcNow);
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
            stage.ReplaceAndStart(release, original, GameActivity.IsRunning, () =>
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
