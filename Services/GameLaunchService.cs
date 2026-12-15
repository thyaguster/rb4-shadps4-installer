using System.Diagnostics;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal sealed record PlayTimeInfo(TimeSpan TotalPlayTime, DateTimeOffset? LastPlayed);

internal sealed record PreLaunchHealth(bool HasFirmwareModules, bool HasSystemFonts, string? WarningMessage);

internal sealed record LauncherEnvironment(
    string? ShadPs4Directory,
    string? SilentExecutable,
    string? SettingsExecutable,
    string UserDirectory,
    IReadOnlyList<InstalledGame> Games,
    string? PreferredTitleId);

internal static class GameLaunchService
{
    public static LauncherEnvironment DiscoverEnvironment()
    {
        var saved = PreferencesService.Load();
        var shadPs4Dir = ResolveShadPs4Directory(saved?.ShadPs4Directory);
        var silentExe = shadPs4Dir is null ? null : FindSilentExecutable(shadPs4Dir);
        var settingsExe = shadPs4Dir is null ? null : ShadPs4Locator.FindLauncherExecutable(shadPs4Dir);

        var userDir = !string.IsNullOrWhiteSpace(saved?.UserDirectory) && Directory.Exists(saved.UserDirectory)
            ? saved.UserDirectory
            : shadPs4Dir is not null
                ? ShadPs4Locator.InferUserDirectory(shadPs4Dir)
                : ShadPs4Locator.DefaultUserDirectory;

        var games = ShadPs4Locator.FindInstalledGames(userDir, saved?.GameLibrary);
        return new LauncherEnvironment(
            shadPs4Dir,
            silentExe,
            settingsExe,
            userDir,
            games,
            saved?.TitleId);
    }

    public static string? FindSilentExecutable(string shadPs4Directory)
    {
        if (string.IsNullOrWhiteSpace(shadPs4Directory) || !Directory.Exists(shadPs4Directory))
            return null;

        try
        {
            // Launch the selected bundle directly. Qt's saved emulator selection can
            // otherwise start an executable from a different installation.
            var managedEmulator = Path.Combine(shadPs4Directory, "emulator", "shadPS4.exe");
            if (File.Exists(managedEmulator))
                return managedEmulator;

            var directEmulator = Path.Combine(shadPs4Directory, "shadPS4.exe");
            if (File.Exists(directEmulator))
                return directEmulator;

            return ShadPs4Locator.FindLauncherExecutable(shadPs4Directory)
                ?? Directory.EnumerateFiles(shadPs4Directory, "shadPS4.exe", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return null; }
    }

    public static Process LaunchGameSilently(string executable, InstalledGame game)
        => Process.Start(BuildGameStartInfo(executable, game))
            ?? throw new InvalidOperationException("Windows could not start the shadPS4 process.");

    internal static ProcessStartInfo BuildGameStartInfo(string executable, InstalledGame game)
    {
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            throw new FileNotFoundException("shadPS4 executable was not found.", executable);

        var ebootPath = Path.Combine(game.GameLibrary, game.TitleId, "eboot.bin");
        if (!File.Exists(ebootPath))
            throw new FileNotFoundException($"Could not find eboot.bin for {game.TitleId}.", ebootPath);

        var isQtLauncher = Path.GetFileName(executable).Contains("QtLauncher", StringComparison.OrdinalIgnoreCase);
        var executableDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var workingDirectory = executableDirectory;
        var parent = Directory.GetParent(executableDirectory)?.FullName;
        if (!isQtLauncher && Path.GetFileName(executableDirectory).Equals("emulator", StringComparison.OrdinalIgnoreCase) &&
            parent is not null && File.Exists(Path.Combine(parent, "shadPS4QtLauncher.exe")))
            workingDirectory = parent; // The fork resolves portable user\ from its working directory.
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (isQtLauncher) startInfo.ArgumentList.Add("-d");
        startInfo.ArgumentList.Add("-g");
        startInfo.ArgumentList.Add(ebootPath);
        return startInfo;
    }

    public static void LaunchSettings(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            throw new FileNotFoundException("shadPS4 executable was not found.", executable);

        Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = true
        });
    }

    public static PlayTimeInfo GetPlayTimeInfo(string userDirectory, string titleId)
    {
        var playTimePath = Path.Combine(userDirectory, "play_time.txt");
        if (!File.Exists(playTimePath))
            return new PlayTimeInfo(TimeSpan.Zero, null);

        try
        {
            foreach (var line in File.ReadLines(playTimePath))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !parts[0].Equals(titleId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var duration = TryParsePlayTimeDuration(parts[1]);
                DateTimeOffset? lastPlayed = null;
                if (parts.Length >= 3 && long.TryParse(parts[2], out var unixSeconds) && unixSeconds > 0)
                    lastPlayed = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();

                return new PlayTimeInfo(duration, lastPlayed);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return new PlayTimeInfo(TimeSpan.Zero, null);
    }

    public static PreLaunchHealth CheckPreLaunchHealth(string userDirectory)
    {
        var moduleStatus = FirmwareModuleService.GetStatus(ShadPs4Locator.FindSysModulesDirectory(userDirectory));
        var hasModules = moduleStatus.SupportedInstalled > 0;

        var fontsDir = ShadPs4Locator.FindFontsDirectory(userDirectory);
        var hasFonts = DirectoryHasFiles(Path.Combine(fontsDir, "font")) ||
                       DirectoryHasFiles(Path.Combine(fontsDir, "font2"));

        if (hasModules && hasFonts)
            return new PreLaunchHealth(true, true, null);

        var missing = new List<string>();
        if (!hasModules) missing.Add("PS4 firmware modules");
        if (!hasFonts) missing.Add("system fonts");

        return new PreLaunchHealth(
            hasModules,
            hasFonts,
            $"Missing {string.Join(" and ", missing)}. Open Installer & Setup to import them if the game fails to boot.");
    }

    private static TimeSpan TryParsePlayTimeDuration(string raw)
    {
        var segments = raw.Split(':');
        if (segments.Length == 3 &&
            int.TryParse(segments[0], out var hours) &&
            int.TryParse(segments[1], out var minutes) &&
            int.TryParse(segments[2], out var seconds))
        {
            return new TimeSpan(hours, minutes, seconds);
        }
        return TimeSpan.TryParse(raw, out var parsed) ? parsed : TimeSpan.Zero;
    }

    private static bool DirectoryHasFiles(string path)
    {
        try
        {
            return Directory.Exists(path) && Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any();
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? ResolveShadPs4Directory(string? savedDirectory)
    {
        if (!string.IsNullOrWhiteSpace(savedDirectory) &&
            Directory.Exists(savedDirectory) &&
            (ShadPs4Locator.FindLauncherExecutable(savedDirectory) is not null ||
             FindSilentExecutable(savedDirectory) is not null))
        {
            return savedDirectory;
        }

        foreach (var candidate in GetDefaultSearchDirectories())
        {
            if (!Directory.Exists(candidate)) continue;
            var dir = ShadPs4Locator.FindLauncherDirectory(candidate);
            if (dir is not null) return candidate;
        }

        return null;
    }

    private static IEnumerable<string> GetDefaultSearchDirectories()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        yield return Path.Combine(localAppData, "shadPS4");
        yield return Path.Combine(localAppData, "Programs", "shadPS4");
        yield return Path.Combine(desktop, "shadPS4");
        yield return Path.Combine(docs, "shadPS4");
        yield return @"C:\shadPS4";
    }
}
