using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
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
    private const string Rb4dxCommitsAtom = "https://github.com/hmxmilohax/Rock-Band-4-Deluxe/commits/main.atom";
    private const string Rb4LatestReleasePage = "https://github.com/LlysiX/shadps4-rb4-qtlauncher/releases/latest";
    private const string OfficialLatestReleasePage = "https://github.com/shadps4-emu/shadps4-qtlauncher/releases/latest";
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
        var installedCommit = game is null ? null :
            ReadArtifactCommit(Path.Combine(userDirectory, "data", "GoldHEN")) ??
            ReadArtifactCommit(Path.Combine(userDirectory, "data", game.TitleId, "GoldHEN"));

        var installedDate = marker?.CommitDateUtc;
        if (installed && installedDate is null && game is not null)
        {
            installedDate = GetFallbackInstalledRb4dxDate(userDirectory, game);
        }

        return new(
            installed,
            installedCommit,
            installedDate,
            null,
            null,
            false,
            game is not null && Directory.Exists(Path.Combine(userDirectory, Rb4dxPreviousDir, game.TitleId, "GoldHEN")) &&
                File.Exists(Path.Combine(userDirectory, Rb4dxPreviousDir, game.TitleId, "RB4DX-Plugin.prx")),
            previousMarker?.CommitSha,
            null);
    }

    public static Task RecordInstalledRb4dxFromInstallerAsync(string userDirectory, CancellationToken token, string? goldHenDirectory = null)
    {
        token.ThrowIfCancellationRequested();
        WriteRb4dxMarker(userDirectory, ReadArtifactMarker(goldHenDirectory));
        return Task.CompletedTask;
    }

    private static Rb4dxMarker ReadArtifactMarker(string? goldHenDirectory) =>
        new(ReadArtifactCommit(goldHenDirectory) ?? "installed", null, DateTimeOffset.UtcNow);

    internal static string? ReadArtifactCommit(string? goldHenDirectory)
    {
        if (goldHenDirectory is null) return null;
        var path = Path.Combine(goldHenDirectory, "RB4DX", "ps4", "dx", "dx_version.dta_dta_ps4");
        if (!File.Exists(path) || new FileInfo(path).Length > 65536) return null;
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
        var match = Regex.Match(text, @"RB4DX Nightly ([a-fA-F0-9]{7,40})(?![a-zA-Z0-9-])");
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    internal static string? PinnedRelease(InstallerPreferences? preferences, ManagedEmulatorChannel channel) =>
        channel == ManagedEmulatorChannel.LlysixRb4 ? preferences?.Rb4EmulatorReleaseTag : preferences?.OfficialEmulatorReleaseTag;

    internal static EmulatorReleaseOption ResolvePinnedRelease(IReadOnlyList<EmulatorReleaseOption> releases, string tag) =>
        releases.FirstOrDefault(release => release.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"Pinned emulator release {tag} is unavailable. Change the release selection in Settings to continue.");

    public static async Task<Rb4ShadPs4DownloadResult> UpdateEmulatorAsync(
        string? currentShadPs4Directory,
        EmulatorReleaseOption? release,
        IProgress<InstallProgress> progress,
        CancellationToken token)
    {
        EnsureShadPs4NotRunning();
        var effectiveRelease = release is not null && string.IsNullOrWhiteSpace(release.Url) ? null : release;

        var isRb4 = effectiveRelease?.Channel == EmulatorReleaseChannel.LlysixRb4 ||
                    string.IsNullOrWhiteSpace(currentShadPs4Directory) ||
                    ManagedEmulatorProfile.IsLlysixRb4(currentShadPs4Directory);
        var pin = PinnedRelease(PreferencesService.Load(), isRb4 ? ManagedEmulatorChannel.LlysixRb4 : ManagedEmulatorChannel.Official);
        if (pin is not null)
            effectiveRelease = ResolvePinnedRelease(await OfficialDownloads.GetReleaseOptionsAsync(
                isRb4 ? EmulatorReleaseChannel.LlysixRb4 : EmulatorReleaseChannel.Official, token), pin);

        if (isRb4)
        {
            return await OfficialDownloads.DownloadRb4ShadPs4Async(
                OfficialDownloads.Rb4ShadPs4Directory,
                effectiveRelease,
                progress,
                token);
        }

        var installedDir = await OfficialDownloads.DownloadShadPs4Async(
            OfficialDownloads.DefaultShadPs4Directory,
            effectiveRelease,
            progress,
            token);
        return new Rb4ShadPs4DownloadResult(installedDir, effectiveRelease?.Tag ?? "latest", true, false);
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
        await InstallRb4dxFromDirectoryAsync(userDirectory, gameDirectory, titleId, isLlysixRb4, extractDir, progress, token);
    }

    internal static async Task InstallRb4dxFromDirectoryAsync(string userDirectory, string gameDirectory,
        string titleId, bool isLlysixRb4, string extractDir, IProgress<InstallProgress> progress, CancellationToken token)
    {

        var goldHenSource = Directory.EnumerateDirectories(extractDir, "GoldHEN", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("The downloaded RB4 Deluxe archive does not contain a GoldHEN folder.");
        var pluginSource = Directory.EnumerateFiles(goldHenSource, "RB4DX-Plugin.prx", SearchOption.AllDirectories).FirstOrDefault()
            ?? Directory.EnumerateFiles(extractDir, "RB4DX-Plugin.prx", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("The downloaded RB4 Deluxe archive does not contain RB4DX-Plugin.prx.");

        var goldHenDest = isLlysixRb4
            ? Path.Combine(userDirectory, "data", "GoldHEN")
            : Path.Combine(userDirectory, "data", titleId, "GoldHEN");

        progress.Report(new InstallProgress(85, "Snapshotting previous RB4 Deluxe files for rollback"));
        await Task.Run(() => SnapshotRb4dx(userDirectory, titleId, goldHenDest, gameDirectory), token);

        progress.Report(new InstallProgress(92, "Installing updated RB4 Deluxe"));
        await Task.Run(() => ApplyRb4dxFiles(userDirectory, gameDirectory, titleId, isLlysixRb4,
            goldHenSource, pluginSource, ReadArtifactMarker(goldHenSource), token), token);
        progress.Report(new InstallProgress(100, "RB4 Deluxe updated successfully"));
    }

    private static void ApplyRb4dxFiles(string userDirectory, string gameDirectory, string titleId, bool isLlysixRb4,
        string goldHenSource, string pluginSource, Rb4dxMarker? marker, CancellationToken token)
    {
        var destination = isLlysixRb4 ? Path.Combine(userDirectory, "data", "GoldHEN")
            : Path.Combine(userDirectory, "data", titleId, "GoldHEN");
        var pluginDest = Path.Combine(gameDirectory, "sce_module", "RB4DX-Plugin.prx");
        var alternatePlugin = Path.Combine(gameDirectory, "sce_module", "zRB4DX-Plugin.prx");
        if (!File.Exists(pluginDest) && File.Exists(alternatePlugin)) pluginDest = alternatePlugin;
        var request = new InstallRequest(InstallMode.Deluxe, userDirectory, Directory.GetParent(gameDirectory)!.FullName,
            null, null, Directory.GetParent(goldHenSource)!.FullName, null, Path.Combine(userDirectory, "addcont"), [],
            titleId, true, isLlysixRb4 ? ShadPs4Profile.LlysixRb4 : ShadPs4Profile.Standard);
        var recovery = InstallationRecoveryService.Begin(request, "", null);
        using var transaction = new FileTransaction(recovery.Root, titleId, persistent: true);
        try
        {
            InstallationRecoveryService.UpdateStage(recovery, "Updating RB4 Deluxe files");
            var sourceFiles = Directory.EnumerateFiles(goldHenSource, "*", SearchOption.AllDirectories)
                .ToDictionary(file => Path.GetRelativePath(goldHenSource, file), StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(destination))
                foreach (var oldFile in Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories))
                    if (!sourceFiles.ContainsKey(Path.GetRelativePath(destination, oldFile)))
                    {
                        token.ThrowIfCancellationRequested();
                        transaction.PrepareFile(oldFile);
                        File.Delete(oldFile);
                    }
            foreach (var (relative, source) in sourceFiles)
            {
                token.ThrowIfCancellationRequested();
                var target = Path.Combine(destination, relative);
                transaction.PrepareFile(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, true);
            }
            token.ThrowIfCancellationRequested();
            transaction.PrepareFile(pluginDest);
            Directory.CreateDirectory(Path.GetDirectoryName(pluginDest)!);
            File.Copy(pluginSource, pluginDest, true);
            transaction.PrepareFile(Path.Combine(userDirectory, Rb4dxVersionFile));
            if (marker is not null) WriteRb4dxMarker(userDirectory, marker);
            else DeleteIfExists(Path.Combine(userDirectory, Rb4dxVersionFile));
            transaction.Commit();
            InstallationRecoveryService.Complete(recovery);
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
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
        var prevMarker = ReadRb4dxPreviousMarker(userDirectory, titleId);
        var currentMarker = ReadRb4dxMarker(userDirectory);

        var tempSwap = Path.Combine(userDirectory, Rb4dxPreviousDir, titleId + "-swap-" + Guid.NewGuid().ToString("N"));
        SnapshotInto(tempSwap, goldHenDest, gameDirectory, currentMarker);
        ApplyRb4dxFiles(userDirectory, gameDirectory, titleId, isLlysixRb4,
            prevGoldHen, prevPlugin, prevMarker, CancellationToken.None);
        PublishSnapshot(tempSwap, prevRoot);
        return prevMarker?.CommitSha;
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
            var pin = PinnedRelease(PreferencesService.Load(), local.Channel);
            if (pin is not null) latest = ResolvePinnedRelease(releases, pin);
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
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            if (PinnedRelease(PreferencesService.Load(), local.Channel) is { } pin)
                return local with { Error = $"Could not resolve pinned release {pin}. Retry later; no fallback will be installed." };
            // Fallback to GitHub web redirect when api.github.com rate limit is exceeded.
            try
            {
                var fallbackChannel = local.Channel == ManagedEmulatorChannel.LlysixRb4
                    ? EmulatorReleaseChannel.LlysixRb4
                    : EmulatorReleaseChannel.Official;
                var tag = await ResolveLatestReleaseTagViaRedirectAsync(fallbackChannel, token);
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    var placeholder = new EmulatorReleaseOption(
                        fallbackChannel, tag, string.Empty, string.Empty, null, DateTimeOffset.MinValue, true);
                    var updateAvailable = !string.IsNullOrWhiteSpace(local.InstalledTag) &&
                                          !string.Equals(local.InstalledTag, tag, StringComparison.OrdinalIgnoreCase);
                    return local with { LatestRelease = placeholder, UpdateAvailable = updateAvailable };
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            return local with { Error = "GitHub API rate limit exceeded; try again shortly." };
        }
        catch (Exception ex)
        {
            return local with { Error = ex.Message };
        }
    }

    private static async Task<string?> ResolveLatestReleaseTagViaRedirectAsync(EmulatorReleaseChannel channel, CancellationToken token)
    {
        var url = channel == EmulatorReleaseChannel.LlysixRb4 ? Rb4LatestReleasePage : OfficialLatestReleasePage;
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RB4ShadPS4Installer", "1.0"));
        using var response = await client.GetAsync(url, token);
        var location = response.Headers.Location?.ToString();
        if (string.IsNullOrWhiteSpace(location)) return null;
        var marker = "/releases/tag/";
        var idx = location.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? Uri.UnescapeDataString(location[(idx + marker.Length)..].Trim('/')) : null;
    }

    private static async Task<Rb4dxUpdateStatus> CheckRb4dxRemoteAsync(Rb4dxUpdateStatus local, CancellationToken token)
    {
        if (!local.DeluxeInstalled)
            return local;

        try
        {
            var latest = await FetchLatestRb4dxCommitAsync(token);
            var shortSha = latest?.Sha;
            var commitDate = latest?.Date;

            bool updateAvailable;
            if (!string.IsNullOrWhiteSpace(local.InstalledCommit) &&
                !string.Equals(local.InstalledCommit, "installed", StringComparison.OrdinalIgnoreCase))
            {
                updateAvailable = !string.IsNullOrWhiteSpace(shortSha) &&
                                  !(local.InstalledCommit.StartsWith(shortSha, StringComparison.OrdinalIgnoreCase) ||
                                    shortSha.StartsWith(local.InstalledCommit, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                updateAvailable = false;
            }

            return local with
            {
                LatestCommit = shortSha,
                LatestDate = commitDate,
                UpdateAvailable = updateAvailable,
                Error = local.InstalledCommit is null or "installed"
                    ? "Installed build revision is unknown; use Deluxe repair to install the latest build." : null
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return local with { Error = ex.Message };
        }
    }

    private static async Task<(string? Sha, DateTimeOffset? Date)?> FetchLatestRb4dxCommitAsync(CancellationToken token)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RB4ShadPS4Installer", "1.0"));
        using var response = await client.GetAsync(Rb4dxCommitsAtom, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var doc = await XDocument.LoadAsync(stream, LoadOptions.None, token);
        XNamespace atom = "http://www.w3.org/2005/Atom";

        var entry = doc.Root?.Element(atom + "entry");
        var idValue = entry?.Element(atom + "id")?.Value ?? string.Empty;
        var shaIndex = idValue.LastIndexOf('/');
        var sha = shaIndex >= 0 ? idValue[(shaIndex + 1)..] : string.Empty;
        var shortSha = string.IsNullOrWhiteSpace(sha) ? null : sha[..Math.Min(7, sha.Length)];

        DateTimeOffset? commitDate = null;
        var updatedValue = entry?.Element(atom + "updated")?.Value;
        if (!string.IsNullOrWhiteSpace(updatedValue) && DateTimeOffset.TryParse(updatedValue, out var parsedDate))
            commitDate = parsedDate;

        return (shortSha, commitDate);
    }

    private static DateTimeOffset? GetFallbackInstalledRb4dxDate(string userDirectory, InstalledGame game)
    {
        try
        {
            var gameDir = Path.Combine(game.GameLibrary, game.TitleId);
            var plugin = Path.Combine(gameDir, "sce_module", "RB4DX-Plugin.prx");
            if (!File.Exists(plugin))
                plugin = Path.Combine(gameDir, "sce_module", "zRB4DX-Plugin.prx");
            if (File.Exists(plugin))
                return File.GetLastWriteTimeUtc(plugin);

            var goldHen = Path.Combine(userDirectory, "data", game.TitleId, "GoldHEN");
            if (!Directory.Exists(goldHen))
                goldHen = Path.Combine(userDirectory, "data", "GoldHEN");
            if (Directory.Exists(goldHen))
                return Directory.GetLastWriteTimeUtc(goldHen);
        }
        catch { }
        return null;
    }

    private static void EnsureShadPs4NotRunning()
    {
        var running = ShadPs4ProcessGuard.FindRunning();
        if (running.Count > 0)
            throw new InvalidOperationException($"Close {string.Join(" and ", running)} before updating or rolling back.");
    }

    internal static string? ReadInstalledEmulatorTag(string directory, ManagedEmulatorChannel channel)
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
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static void SnapshotRb4dx(string userDirectory, string titleId, string goldHenDest, string gameDirectory)
    {
        var prevRoot = Path.Combine(userDirectory, Rb4dxPreviousDir, titleId);
        var currentMarker = ReadRb4dxMarker(userDirectory);
        var staging = prevRoot + "-staging-" + Guid.NewGuid().ToString("N");
        SnapshotInto(staging, goldHenDest, gameDirectory, currentMarker);
        PublishSnapshot(staging, prevRoot);
    }

    private static void PublishSnapshot(string staging, string destination)
    {
        var old = destination + "-old-" + Guid.NewGuid().ToString("N");
        if (Directory.Exists(destination)) Directory.Move(destination, old);
        try { Directory.Move(staging, destination); }
        catch
        {
            if (Directory.Exists(old)) Directory.Move(old, destination);
            throw;
        }
        try { if (Directory.Exists(old)) Directory.Delete(old, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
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
