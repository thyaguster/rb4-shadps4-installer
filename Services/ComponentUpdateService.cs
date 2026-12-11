using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal sealed record EmulatorUpdateStatus(
    ManagedEmulatorChannel Channel,
    string? InstalledTag,
    EmulatorReleaseOption? LatestRelease,
    bool UpdateAvailable,
    bool RollbackAvailable,
    string? PreviousVersion,
    string? Error);

internal sealed record Rb4dxUpdateStatus(
    bool DeluxeInstalled,
    string? InstalledCommit,
    DateTimeOffset? InstalledDate,
    string? LatestCommit,
    DateTimeOffset? LatestDate,
    bool UpdateAvailable,
    bool RollbackAvailable,
    string? PreviousCommit,
    string? Error);

internal sealed record ComponentUpdateReport(
    AppRelease? AppUpdate,
    EmulatorUpdateStatus Emulator,
    Rb4dxUpdateStatus Rb4dx)
{
    public bool HasAnyUpdate =>
        AppUpdate is not null || Emulator.UpdateAvailable || Rb4dx.UpdateAvailable;
}

internal static class ComponentUpdateService
{
    private const string Rb4dxCommitsApi = "https://api.github.com/repos/hmxmilohax/Rock-Band-4-Deluxe/commits/main";
    private const string Rb4BuildMarker = ".rb4-shadps4-build.json";
    private const string OfficialBuildMarker = ".rb4-shadps4-official-build.json";
    private const string Rb4dxVersionFile = ".rb4dx-version.json";
    private const string Rb4dxPreviousDir = ".rb4dx-previous";

    private sealed record Rb4dxMarker(string CommitSha, DateTimeOffset? CommitDateUtc, DateTimeOffset InstalledAtUtc);

    public static async Task<ComponentUpdateReport> CheckAllAsync(
        string? shadPs4Directory,
        string userDirectory,
        InstalledGame? game,
        bool checkApp,
        bool checkComponents,
        CancellationToken token)
    {
        AppRelease? appUpdate = null;
        if (checkApp)
        {
            try
            {
                var release = await AppUpdateService.CheckAsync(token);
                if (AppUpdateService.IsNewer(release))
                    appUpdate = release;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        var emulatorStatus = InspectLocalEmulator(shadPs4Directory);
        var rb4dxStatus = InspectLocalRb4dx(userDirectory, game);

        if (checkComponents)
        {
            var emuTask = CheckEmulatorRemoteAsync(emulatorStatus, token);
            var dxTask = CheckRb4dxRemoteAsync(rb4dxStatus, token);
            await Task.WhenAll(emuTask, dxTask);
            emulatorStatus = await emuTask;
            rb4dxStatus = await dxTask;
        }

        return new ComponentUpdateReport(appUpdate, emulatorStatus, rb4dxStatus);
    }

    public static EmulatorUpdateStatus InspectLocalEmulator(string? shadPs4Directory)
    {
        if (string.IsNullOrWhiteSpace(shadPs4Directory) || !Directory.Exists(shadPs4Directory))
            return new(ManagedEmulatorChannel.None, null, null, false, false, null, "No shadPS4 directory configured.");

        var rollback = EmulatorRollbackService.Inspect(
            shadPs4Directory,
            OfficialDownloads.DefaultShadPs4Directory,
            OfficialDownloads.Rb4ShadPs4Directory);

        var channel = rollback.IsManaged
            ? rollback.Channel
            : ManagedEmulatorProfile.IsLlysixRb4(shadPs4Directory)
                ? ManagedEmulatorChannel.LlysixRb4
                : ManagedEmulatorChannel.Official;

        var markerRoot = rollback.IsManaged ? rollback.Root : shadPs4Directory;
        var installedTag = ReadInstalledEmulatorTag(markerRoot, channel);

        return new(
            channel,
            installedTag,
            null,
            false,
            rollback.Available,
            rollback.Available ? rollback.PreviousVersion : null,
            null);
    }

    public static Rb4dxUpdateStatus InspectLocalRb4dx(string userDirectory, InstalledGame? game)
    {
        var installed = game?.DeluxeInstalled == true;
        var marker = ReadRb4dxMarker(userDirectory);
        var previousMarker = game is null ? null : ReadRb4dxPreviousMarker(userDirectory, game.TitleId);

        return new(
            installed,
            marker?.CommitSha,
            marker?.CommitDateUtc,
            null,
            null,
            false,
            previousMarker is not null,
            previousMarker?.CommitSha,
            null);
    }

    public static async Task<Rb4ShadPs4DownloadResult> UpdateEmulatorAsync(
        string? currentShadPs4Directory,
        EmulatorReleaseOption? release,
        IProgress<InstallProgress> progress,
        CancellationToken token)
    {
        EnsureShadPs4NotRunning();

        var isRb4 = release?.Channel == EmulatorReleaseChannel.LlysixRb4 ||
                    string.IsNullOrWhiteSpace(currentShadPs4Directory) ||
                    ManagedEmulatorProfile.IsLlysixRb4(currentShadPs4Directory);

        if (isRb4)
        {
            return await OfficialDownloads.DownloadRb4ShadPs4Async(
                OfficialDownloads.Rb4ShadPs4Directory,
                release,
                progress,
                token);
        }

        var installedDir = await OfficialDownloads.DownloadShadPs4Async(
            OfficialDownloads.DefaultShadPs4Directory,
            release,
            progress,
            token);
        return new Rb4ShadPs4DownloadResult(installedDir, release?.Tag ?? "latest", true, false);
    }

    public static EmulatorRollbackResult RollbackEmulator(string shadPs4Directory, CancellationToken token)
    {
        EnsureShadPs4NotRunning();
        return EmulatorRollbackService.Restore(
            shadPs4Directory,
            OfficialDownloads.DefaultShadPs4Directory,
            OfficialDownloads.Rb4ShadPs4Directory,
            token);
    }

    public static async Task UpdateRb4dxAsync(
        string userDirectory,
        string gameDirectory,
        string titleId,
        bool isLlysixRb4,
        string? latestCommit,
        DateTimeOffset? latestDate,
        IProgress<InstallProgress> progress,
        CancellationToken token)
    {
        EnsureShadPs4NotRunning();
        if (!Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        var extractDir = await OfficialDownloads.DownloadDeluxeAsync(progress, token);

        var goldHenSource = Directory.EnumerateDirectories(extractDir, "GoldHEN", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("The downloaded RB4 Deluxe archive does not contain a GoldHEN folder.");
        var pluginSource = Directory.EnumerateFiles(goldHenSource, "RB4DX-Plugin.prx", SearchOption.AllDirectories).FirstOrDefault()
            ?? Directory.EnumerateFiles(extractDir, "RB4DX-Plugin.prx", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("The downloaded RB4 Deluxe archive does not contain RB4DX-Plugin.prx.");

        var goldHenDest = isLlysixRb4
            ? Path.Combine(userDirectory, "data", "GoldHEN")
            : Path.Combine(userDirectory, "data", titleId, "GoldHEN");
        var pluginDest = Path.Combine(gameDirectory, "sce_module", "RB4DX-Plugin.prx");

        progress.Report(new InstallProgress(85, "Snapshotting previous RB4 Deluxe files for rollback"));
        await Task.Run(() => SnapshotRb4dx(userDirectory, titleId, goldHenDest, gameDirectory), token);

        progress.Report(new InstallProgress(92, "Installing updated RB4 Deluxe"));
        await Task.Run(() =>
        {
            if (Directory.Exists(goldHenDest)) Directory.Delete(goldHenDest, recursive: true);
            CopyDirectory(goldHenSource, goldHenDest, token);
            Directory.CreateDirectory(Path.GetDirectoryName(pluginDest)!);
            File.Copy(pluginSource, pluginDest, overwrite: true);
        }, token);

        var marker = new Rb4dxMarker(
            latestCommit ?? "nightly",
            latestDate,
            DateTimeOffset.UtcNow);
        WriteRb4dxMarker(userDirectory, marker);
        progress.Report(new InstallProgress(100, "RB4 Deluxe updated successfully"));
    }

    public static string? RollbackRb4dx(string userDirectory, string gameDirectory, string titleId, bool isLlysixRb4)
    {
        EnsureShadPs4NotRunning();
        var prevRoot = Path.Combine(userDirectory, Rb4dxPreviousDir, titleId);
        if (!Directory.Exists(prevRoot))
            throw new InvalidOperationException("No previous RB4 Deluxe snapshot is available to roll back.");

        var prevGoldHen = Path.Combine(prevRoot, "GoldHEN");
        var prevPlugin = Path.Combine(prevRoot, "RB4DX-Plugin.prx");
        if (!Directory.Exists(prevGoldHen) || !File.Exists(prevPlugin))
            throw new InvalidOperationException("The previous RB4 Deluxe snapshot is incomplete.");

        var goldHenDest = isLlysixRb4
            ? Path.Combine(userDirectory, "data", "GoldHEN")
            : Path.Combine(userDirectory, "data", titleId, "GoldHEN");
        var pluginDest = Path.Combine(gameDirectory, "sce_module", "RB4DX-Plugin.prx");

        var prevMarker = ReadRb4dxPreviousMarker(userDirectory, titleId);
        var currentMarker = ReadRb4dxMarker(userDirectory);

        var tempSwap = Path.Combine(userDirectory, Rb4dxPreviousDir, titleId + "-swap-" + Guid.NewGuid().ToString("N"));
        try
        {
            SnapshotInto(tempSwap, goldHenDest, gameDirectory, currentMarker);
            if (Directory.Exists(goldHenDest)) Directory.Delete(goldHenDest, recursive: true);
            CopyDirectory(prevGoldHen, goldHenDest, CancellationToken.None);
            Directory.CreateDirectory(Path.GetDirectoryName(pluginDest)!);
            File.Copy(prevPlugin, pluginDest, overwrite: true);

            if (prevMarker is not null) WriteRb4dxMarker(userDirectory, prevMarker);
            else DeleteIfExists(Path.Combine(userDirectory, Rb4dxVersionFile));

            Directory.Delete(prevRoot, recursive: true);
            Directory.Move(tempSwap, prevRoot);
            return prevMarker?.CommitSha;
        }
        catch
        {
            try { if (Directory.Exists(tempSwap)) Directory.Delete(tempSwap, recursive: true); }
            catch { }
            throw;
        }
    }

    private static async Task<EmulatorUpdateStatus> CheckEmulatorRemoteAsync(EmulatorUpdateStatus local, CancellationToken token)
    {
        if (local.Channel == ManagedEmulatorChannel.None)
            return local;

        try
        {
            var apiChannel = local.Channel == ManagedEmulatorChannel.LlysixRb4
                ? EmulatorReleaseChannel.LlysixRb4
                : EmulatorReleaseChannel.Official;
            var releases = await OfficialDownloads.GetReleaseOptionsAsync(apiChannel, token);
            var latest = releases.FirstOrDefault();
            if (latest is null)
                return local;

            var updateAvailable = !string.IsNullOrWhiteSpace(local.InstalledTag) &&
                                  !string.Equals(local.InstalledTag, latest.Tag, StringComparison.OrdinalIgnoreCase);

            return local with
            {
                LatestRelease = latest,
                UpdateAvailable = updateAvailable
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return local with { Error = ex.Message };
        }
    }

    private static async Task<Rb4dxUpdateStatus> CheckRb4dxRemoteAsync(Rb4dxUpdateStatus local, CancellationToken token)
    {
        if (!local.DeluxeInstalled)
            return local;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RB4ShadPS4Installer", "1.0"));
            using var response = await client.GetAsync(Rb4dxCommitsApi, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);

            var sha = doc.RootElement.GetProperty("sha").GetString();
            var shortSha = string.IsNullOrWhiteSpace(sha) ? null : sha[..Math.Min(7, sha.Length)];
            DateTimeOffset? commitDate = null;
            if (doc.RootElement.TryGetProperty("commit", out var commit) &&
                commit.TryGetProperty("committer", out var committer) &&
                committer.TryGetProperty("date", out var dateEl) &&
                DateTimeOffset.TryParse(dateEl.GetString(), out var parsedDate))
            {
                commitDate = parsedDate;
            }

            var updateAvailable = !string.IsNullOrWhiteSpace(local.InstalledCommit) &&
                                  !string.IsNullOrWhiteSpace(shortSha) &&
                                  !string.Equals(local.InstalledCommit, shortSha, StringComparison.OrdinalIgnoreCase);

            return local with
            {
                LatestCommit = shortSha,
                LatestDate = commitDate,
                UpdateAvailable = updateAvailable
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return local with { Error = ex.Message };
        }
    }

    private static void EnsureShadPs4NotRunning()
    {
        var running = ShadPs4ProcessGuard.FindRunning();
        if (running.Count > 0)
            throw new InvalidOperationException($"Close {string.Join(" and ", running)} before updating or rolling back.");
    }

    private static string? ReadInstalledEmulatorTag(string directory, ManagedEmulatorChannel channel)
    {
        var file = Path.Combine(directory, channel == ManagedEmulatorChannel.LlysixRb4 ? Rb4BuildMarker : OfficialBuildMarker);
        if (!File.Exists(file)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("tag", out var tag) ? tag.GetString() : null;
        }
        catch { return null; }
    }

    private static Rb4dxMarker? ReadRb4dxMarker(string userDirectory) =>
        ReadMarkerFile(Path.Combine(userDirectory, Rb4dxVersionFile));

    private static Rb4dxMarker? ReadRb4dxPreviousMarker(string userDirectory, string titleId) =>
        ReadMarkerFile(Path.Combine(userDirectory, Rb4dxPreviousDir, titleId, Rb4dxVersionFile));

    private static Rb4dxMarker? ReadMarkerFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<Rb4dxMarker>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    private static void WriteRb4dxMarker(string userDirectory, Rb4dxMarker marker)
    {
        var path = Path.Combine(userDirectory, Rb4dxVersionFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void SnapshotRb4dx(string userDirectory, string titleId, string goldHenDest, string gameDirectory)
    {
        var prevRoot = Path.Combine(userDirectory, Rb4dxPreviousDir, titleId);
        var currentMarker = ReadRb4dxMarker(userDirectory);
        if (Directory.Exists(prevRoot)) Directory.Delete(prevRoot, recursive: true);
        SnapshotInto(prevRoot, goldHenDest, gameDirectory, currentMarker);
    }

    private static void SnapshotInto(string targetRoot, string goldHenDest, string gameDirectory, Rb4dxMarker? marker)
    {
        Directory.CreateDirectory(targetRoot);
        if (Directory.Exists(goldHenDest))
            CopyDirectory(goldHenDest, Path.Combine(targetRoot, "GoldHEN"), CancellationToken.None);

        var activePlugin = Path.Combine(gameDirectory, "sce_module", "RB4DX-Plugin.prx");
        if (!File.Exists(activePlugin))
            activePlugin = Path.Combine(gameDirectory, "sce_module", "zRB4DX-Plugin.prx");
        if (File.Exists(activePlugin))
            File.Copy(activePlugin, Path.Combine(targetRoot, "RB4DX-Plugin.prx"), overwrite: true);

        if (marker is not null)
            File.WriteAllText(Path.Combine(targetRoot, Rb4dxVersionFile),
                JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void CopyDirectory(string source, string destination, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}
