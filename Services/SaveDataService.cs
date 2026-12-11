using System.IO.Compression;
using System.Text.Json;

namespace RB4ShadPS4Installer.Services;

internal sealed record SaveSummary(int TitleFolderCount, int FileCount, IReadOnlyList<string> TitleIds);

internal static class SaveDataService
{
    private static readonly string[] SupportedTitleIds = ["CUSA02084", "CUSA02901"];

    public static SaveSummary InspectSaves(string userDirectory)
    {
        var folders = FindTitleSaveFolders(userDirectory).ToList();
        var fileCount = 0;
        var titleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (titleId, path) in folders)
        {
            titleIds.Add(titleId);
            try
            {
                fileCount += Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Count();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return new SaveSummary(folders.Count, fileCount, titleIds.OrderBy(id => id).ToArray());
    }

    public static async Task<int> ExportSavesAsync(string userDirectory, string destinationZipPath, CancellationToken token = default)
    {
        var folders = FindTitleSaveFolders(userDirectory).ToList();
        if (folders.Count == 0)
            throw new InvalidOperationException("No Rock Band 4 save data was found in the active shadPS4 user profile.");

        var parentDir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
            Directory.CreateDirectory(parentDir);

        var tempZip = destinationZipPath + ".rb4-tmp";
        if (File.Exists(tempZip)) File.Delete(tempZip);

        var exportedFiles = 0;
        await Task.Run(() =>
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                var usersJson = Path.Combine(userDirectory, "users.json");
                if (File.Exists(usersJson))
                {
                    archive.CreateEntryFromFile(usersJson, "users.json", CompressionLevel.Optimal);
                }

                foreach (var (_, folderPath) in folders)
                {
                    foreach (var file in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        var relative = "home/" + Path.GetRelativePath(ShadPs4Locator.FindHomeDirectory(userDirectory), file).Replace('\\', '/');
                        archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
                        exportedFiles++;
                    }
                }
            }

            File.Move(tempZip, destinationZipPath, overwrite: true);
        }, token);

        return exportedFiles;
    }

    public static async Task<(int ImportedFiles, IReadOnlyList<string> TitleIds)> ImportSavesAsync(
        string sourcePath,
        string targetUserDirectory,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("Select a save folder or .zip archive to import.", nameof(sourcePath));

        string? tempExtractDir = null;
        try
        {
            var effectiveSourceRoot = sourcePath;
            if (File.Exists(sourcePath) && Path.GetExtension(sourcePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                tempExtractDir = Path.Combine(Path.GetTempPath(), "rb4-save-import-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempExtractDir);
                await Task.Run(() => ExtractZipSafely(sourcePath, tempExtractDir, token), token);
                effectiveSourceRoot = tempExtractDir;
            }
            else if (!Directory.Exists(sourcePath))
            {
                throw new DirectoryNotFoundException("The selected save source does not exist: " + sourcePath);
            }

            var discovered = DiscoverImportableSaveFolders(effectiveSourceRoot).ToList();
            if (discovered.Count == 0)
                throw new InvalidOperationException("No Rock Band 4 save data (CUSA02084 / CUSA02901) was found in the selected source.");
            if (discovered.GroupBy(item => item.TitleId, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                throw new InvalidDataException("The source contains saves for multiple players. Select one player's title folder to import.");

            var targetUserId = ResolveTargetUserId(targetUserDirectory);
            var targetSaveRoot = Path.Combine(ShadPs4Locator.FindHomeDirectory(targetUserDirectory), targetUserId, "savedata");

            // Back up existing RB4 saves before overwriting.
            BackupExistingSaves(targetUserDirectory);

            var importedFiles = 0;
            var importedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await Task.Run(() =>
            {
                foreach (var (titleId, sourceTitleDir) in discovered)
                {
                    token.ThrowIfCancellationRequested();
                    var destinationTitleDir = Path.Combine(targetSaveRoot, titleId);
                    CopyDirectory(sourceTitleDir, destinationTitleDir, ref importedFiles, token);
                    importedTitles.Add(titleId);
                }
            }, token);

            return (importedFiles, importedTitles.OrderBy(id => id).ToArray());
        }
        finally
        {
            if (tempExtractDir is not null && Directory.Exists(tempExtractDir))
            {
                try { Directory.Delete(tempExtractDir, recursive: true); }
                catch { }
            }
        }
    }

    private static IEnumerable<(string TitleId, string Path)> FindTitleSaveFolders(string userDirectory)
    {
        var homeDir = ShadPs4Locator.FindHomeDirectory(userDirectory);
        if (!Directory.Exists(homeDir)) yield break;

        IEnumerable<string> userDirs;
        try { userDirs = Directory.EnumerateDirectories(homeDir).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        foreach (var userProfile in userDirs)
        {
            var saveDataDir = Path.Combine(userProfile, "savedata");
            if (!Directory.Exists(saveDataDir)) continue;

            foreach (var titleId in SupportedTitleIds)
            {
                var titleDir = Path.Combine(saveDataDir, titleId);
                if (Directory.Exists(titleDir))
                    yield return (titleId, titleDir);
            }
        }
    }

    private static IEnumerable<(string TitleId, string Path)> DiscoverImportableSaveFolders(string root)
    {
        var results = new List<(string TitleId, string Path)>();

        // 1. Direct title folder (e.g. user selected ...\CUSA02084)
        var folderName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (SupportedTitleIds.Contains(folderName, StringComparer.OrdinalIgnoreCase))
        {
            results.Add((folderName.ToUpperInvariant(), root));
            return results;
        }

        // 2. Direct savedata folder containing CUSA02084 / CUSA02901
        foreach (var titleId in SupportedTitleIds)
        {
            var directTitle = Path.Combine(root, titleId);
            if (Directory.Exists(directTitle))
                results.Add((titleId, directTitle));
        }
        if (results.Count > 0) return results;

        // 3. Standard shadPS4 user/home/<id>/savedata/<TitleId>
        results.AddRange(FindTitleSaveFolders(root));
        if (results.Count > 0) return results;

        // 4. Fallback: search up to 4 levels deep for savedata/<TitleId>
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "savedata", SearchOption.AllDirectories))
            {
                foreach (var titleId in SupportedTitleIds)
                {
                    var titleDir = Path.Combine(dir, titleId);
                    if (Directory.Exists(titleDir))
                        results.Add((titleId, titleDir));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return results;
    }

    private static string ResolveTargetUserId(string userDirectory)
    {
        var usersPath = Path.Combine(userDirectory, "users.json");
        if (File.Exists(usersPath))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(usersPath));
            if (document.RootElement.TryGetProperty("Users", out var users) &&
                users.TryGetProperty("user", out var entries))
            {
                var active = entries.EnumerateArray().Where(entry =>
                    entry.TryGetProperty("player_index", out var player) && player.GetInt32() == 1).ToArray();
                if (active.Length == 1 && active[0].TryGetProperty("user_id", out var id) && id.GetInt32() >= 0)
                    return id.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
                throw new InvalidDataException("Select a default player in shadPS4 before importing saves.");
            }
        }
        var homeDir = ShadPs4Locator.FindHomeDirectory(userDirectory);
        if (Directory.Exists(homeDir))
        {
            var existing = Directory.EnumerateDirectories(homeDir)
                .Select(Path.GetFileName)
                .Where(name => int.TryParse(name, out var id) && id >= 0).ToArray();
            if (existing.Length == 1) return existing[0]!;
            if (existing.Length > 1)
                throw new InvalidDataException("Multiple save profiles were found. Select a default player in shadPS4 before importing saves.");
        }
        return "1000";
    }

    private static void BackupExistingSaves(string userDirectory)
    {
        var existing = FindTitleSaveFolders(userDirectory).ToList();
        if (existing.Count == 0) return;

        var backupRoot = Path.Combine(
            userDirectory,
            "rb4-save-backups",
            DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + "-" + Guid.NewGuid().ToString("N"));

        foreach (var (_, folderPath) in existing)
        {
            var relative = Path.Combine("home", Path.GetRelativePath(ShadPs4Locator.FindHomeDirectory(userDirectory), folderPath));
            var target = Path.Combine(backupRoot, relative);
            var count = 0;
            CopyDirectory(folderPath, target, ref count, CancellationToken.None);
        }
    }

    private static void ExtractZipSafely(string zipPath, string destinationRoot, CancellationToken token)
    {
        var fullDestinationRoot = Path.GetFullPath(destinationRoot);
        if (!fullDestinationRoot.EndsWith(Path.DirectorySeparatorChar))
            fullDestinationRoot += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;

            var targetPath = Path.GetFullPath(Path.Combine(fullDestinationRoot, entry.FullName));
            if (!targetPath.StartsWith(fullDestinationRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Zip entry escapes target directory: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static void CopyDirectory(string source, string destination, ref int fileCount, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
            fileCount++;
        }
    }
}
