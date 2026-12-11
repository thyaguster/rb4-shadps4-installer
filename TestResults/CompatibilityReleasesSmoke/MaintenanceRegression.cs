using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

internal static class MaintenanceRegression
{
    public static async Task Run(string root)
    {
        var user = Path.Combine(root, "save-user");
        var home = Path.Combine(root, "external-home");
        Write(Path.Combine(user, "config.json"), JsonSerializer.Serialize(new { General = new { home_dir = home } }));
        Write(Path.Combine(home, "1000/savedata/CUSA02084/slot017/rb_profile.bin"), "original");
        Check(SaveDataService.InspectSaves(user).FileCount == 1, "custom save home must be scanned");
        var zip = Path.Combine(root, "saves.zip");
        await SaveDataService.ExportSavesAsync(user, zip);
        using (var archive = ZipFile.OpenRead(zip))
            Check(archive.Entries.Any(e => e.FullName == "home/1000/savedata/CUSA02084/slot017/rb_profile.bin") &&
                archive.Entries.All(e => !e.FullName.Contains("..")), "export must use a portable home-relative layout");
        var fresh = Path.Combine(root, "fresh-user");
        await SaveDataService.ImportSavesAsync(zip, fresh);
        Check(File.Exists(Path.Combine(fresh, "home/1000/savedata/CUSA02084/slot017/rb_profile.bin")), "fresh imports must use user 1000");
        Write(Path.Combine(user, "users.json"), """{"Users":{"user":[{"user_id":1000,"player_index":2},{"user_id":1002,"player_index":1}]}}""");
        await SaveDataService.ImportSavesAsync(zip, user);
        Check(File.Exists(Path.Combine(home, "1002/savedata/CUSA02084/slot017/rb_profile.bin")), "import must target player one from users.json");
        Check(Directory.EnumerateFiles(Path.Combine(user, "rb4-save-backups"), "rb_profile.bin", SearchOption.AllDirectories).Any(), "custom-home saves must be backed up inside the profile");
        var multiZip = Path.Combine(root, "multiple-players.zip");
        await SaveDataService.ExportSavesAsync(user, multiZip);
        try { await SaveDataService.ImportSavesAsync(multiZip, fresh); throw new Exception("multi-player saves silently merged"); }
        catch (InvalidDataException) { }

        var fonts = Path.Combine(root, "external-fonts");
        Write(Path.Combine(user, "home/1002/savedata/CUSA02084/slot017/rb_profile.bin"), "inactive-home");
        Write(Path.Combine(fonts, "font/test.bin"), "font");
        Write(Path.Combine(user, "config.json"), JsonSerializer.Serialize(new { General = new { home_dir = home, font_dir = fonts } }));
        var app = Path.Combine(root, "package");
        Write(Path.Combine(app, "emulator/shadPS4.exe"), "fixture");
        await ManagedEmulatorProfile.PreparePortableUserAsync(app, user, null, CancellationToken.None);
        Check(File.Exists(Path.Combine(app, "user/fonts/font/test.bin")), "custom fonts must migrate");
        Check(File.Exists(Path.Combine(app, "user/home/1002/savedata/CUSA02084/slot017/rb_profile.bin")), "custom saves must migrate");
        Check(File.ReadAllText(Path.Combine(app, "user/home/1002/savedata/CUSA02084/slot017/rb_profile.bin")) == "original", "inactive default-home saves must not override active custom-home saves");
        var moved = Path.Combine(root, "moved-package");
        Directory.Move(app, moved);
        Check(ShadPs4Locator.FindHomeDirectory(Path.Combine(moved, "user")) == Path.Combine(moved, "user", "home"), "migrated paths must survive staging rename");

        var release = new EmulatorReleaseOption(EmulatorReleaseChannel.LlysixRb4, "pinned", "asset.zip", "https://example.test/a.zip", "sha256:AA", DateTimeOffset.UtcNow, false);
        Check(ComponentUpdateService.ResolvePinnedRelease([release], "pinned") == release, "pin must resolve exact release");
        var preferences = new InstallerPreferences(null, null, null, null, null, null, Rb4EmulatorReleaseTag: "pinned");
        Check(ComponentUpdateService.PinnedRelease(preferences, ManagedEmulatorChannel.LlysixRb4) == "pinned" &&
            ComponentUpdateService.PinnedRelease(preferences, ManagedEmulatorChannel.Official) is null, "channel pins must remain independent");
        try { ComponentUpdateService.ResolvePinnedRelease([release], "missing"); throw new Exception("missing pin silently fell back"); }
        catch (InvalidOperationException) { }
        Check(new EmulatorReleaseSelection("unavailable", null, "pinned").SelectedTag == "pinned", "unavailable selection must preserve pin");

        var source = Path.Combine(root, "deluxe-source");
        var goldHen = Path.Combine(source, "GoldHEN");
        var version = Path.Combine(goldHen, "RB4DX/ps4/dx/dx_version.dta_dta_ps4");
        Write(version, "\u0001\u0000RB4DX Nightly abcdef1");
        Write(Path.Combine(goldHen, "plugins/RB4DX-Plugin.prx"), "new-plugin");
        Check(ComponentUpdateService.ReadArtifactCommit(goldHen) == "abcdef1", "version must come from artifact bytes");
        Write(version, "RB4DX Nightly abcdef1-dirty");
        Check(ComponentUpdateService.ReadArtifactCommit(goldHen) is null, "dirty artifact must not claim exact commit identity");
        Write(version, "RB4DX Nightly abcdef1");
        var dxUser = Path.Combine(root, "dx-user");
        var game = Path.Combine(root, "games/CUSA02084");
        Write(Path.Combine(game, "sce_module/RB4DX-Plugin.prx"), "old-plugin");
        Write(Path.Combine(dxUser, "data/GoldHEN/obsolete.bin"), "old-content");
        Directory.CreateDirectory(Path.Combine(dxUser, "data/GoldHEN/blocked.bin"));
        Write(Path.Combine(goldHen, "blocked.bin"), "new-content");
        var progress = new QuietProgress();
        try
        {
            await ComponentUpdateService.InstallRb4dxFromDirectoryAsync(dxUser, game, "CUSA02084", true, source, progress, CancellationToken.None);
            throw new Exception("expected copy failure was not raised");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Check(File.ReadAllText(Path.Combine(dxUser, "data/GoldHEN/obsolete.bin")) == "old-content", "failed update must restore deleted files");
        Check(File.ReadAllText(Path.Combine(game, "sce_module/RB4DX-Plugin.prx")) == "old-plugin", "failed update must preserve plugin");
        Check(InstallationRecoveryService.FindPending(dxUser) is null, "successful automatic rollback must clear recovery");
        Directory.Delete(Path.Combine(dxUser, "data/GoldHEN/blocked.bin"));
        await ComponentUpdateService.InstallRb4dxFromDirectoryAsync(dxUser, game, "CUSA02084", true, source, progress, CancellationToken.None);
        Check(!File.Exists(Path.Combine(dxUser, "data/GoldHEN/obsolete.bin")), "successful update must remove obsolete files");
        Check(File.ReadAllText(Path.Combine(game, "sce_module/RB4DX-Plugin.prx")) == "new-plugin", "successful update must replace plugin");
        Check(File.ReadAllText(Path.Combine(dxUser, ".rb4dx-version.json")).Contains("abcdef1"), "installed marker must use actual artifact revision");
        Console.WriteLine("Maintenance regression checks passed (save routing, migration, pins, artifact identity, failed/successful updates).");
    }

    private static void Write(string path, string value) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, value, Encoding.UTF8); }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private sealed class QuietProgress : IProgress<InstallProgress> { public void Report(InstallProgress value) { } }
}
