using System.Security.Cryptography;
using System.Text.Json;

namespace RB4ShadPS4Installer.Services;

internal sealed record SetlistSnapshot(string Path, string Hash, NativeSetlistDocument Document);
internal sealed record SetlistBackup(string Original, string BeforeHash, string AfterHash, string BackupFile);
internal static class NativeSetlistService
{
    public static string ProfilePath(string user, string title, string player)
    {
        if (title is not ("CUSA02084" or "CUSA02901") || player.Length is < 1 or > 12 || !player.All(char.IsAsciiDigit))
            throw new ArgumentException("Select a valid RB4 region and local player.");
        return Path.GetFullPath(Path.Combine(user, "home", player, "savedata", title, "slot017", "rb_profile.bin"));
    }
    public static string[] Players(string user, string title)
    {
        var home = Path.Combine(user, "home");
        if (!Directory.Exists(home)) return [];
        return Directory.EnumerateDirectories(home).Select(Path.GetFileName).OfType<string>()
            .Where(p => p.Length is > 0 and <= 12 && p.All(char.IsAsciiDigit) && File.Exists(ProfilePath(user, title, p))).Order().ToArray();
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static SetlistSnapshot Read(string user, string title, string player)
    {
        var path = ProfilePath(user, title, player);
        if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new InvalidDataException("Player save is too large for this editor.");
        var bytes = File.ReadAllBytes(path);
        return new(path, Hash(bytes), NativeSetlistCodec.Read(bytes));
    }
    public static string Write(string user, string title, string player, SetlistSnapshot snapshot, IReadOnlyList<NativeSetlist> lists, Func<bool>? isRunning = null)
    {
        bool Running() => isRunning?.Invoke() ?? ShadPs4ProcessGuard.FindRunning().Count > 0;
        if (Running()) throw new InvalidOperationException("Close shadPS4 before exporting setlists.");
        var path = ProfilePath(user, title, player);
        if (!path.Equals(snapshot.Path, StringComparison.OrdinalIgnoreCase) || Hash(File.ReadAllBytes(path)) != snapshot.Hash)
            throw new InvalidOperationException("The player save changed. Refresh before exporting.");
        var current = Read(user, title, player);
        if (current.Hash != snapshot.Hash) throw new InvalidOperationException("The player save changed. Refresh before exporting.");
        var bytes = NativeSetlistCodec.Write(current.Document, lists);
        var backup = Path.Combine(Path.GetFullPath(user), ".rb4-setlist-backups", title + "-" + player, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup); var backupFile = Path.Combine(backup, "rb_profile.bin");
        File.Copy(path, backupFile);
        if (Hash(File.ReadAllBytes(backupFile)) != snapshot.Hash) throw new IOException("Save changed during backup; nothing was exported.");
        var receipt = new SetlistBackup(path, snapshot.Hash, Hash(bytes), backupFile);
        File.WriteAllText(Path.Combine(backup, "receipt.json"), JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
        if (Running() || Hash(File.ReadAllBytes(path)) != snapshot.Hash) throw new InvalidOperationException("Save changed or game started. Nothing was exported.");
        AtomicWrite(path, bytes); return Path.Combine(backup, "receipt.json");
    }
    public static string Delete(string user, string title, string player, SetlistSnapshot snapshot, byte[] identity, Func<bool>? isRunning = null)
    {
        if (identity.Length != 16 || snapshot.Document.Setlists.Count(s => s.Identity.SequenceEqual(identity)) != 1)
            throw new InvalidOperationException("The selected setlist is missing or ambiguous. Refresh before deleting it.");
        return Write(user, title, player, snapshot, snapshot.Document.Setlists.Where(s => !s.Identity.SequenceEqual(identity)).ToArray(), isRunning);
    }
    public static void Restore(string user, string title, string player, string receiptPath, Func<bool>? isRunning = null)
    {
        if (isRunning?.Invoke() ?? ShadPs4ProcessGuard.FindRunning().Count > 0) throw new InvalidOperationException("Close shadPS4 before undoing the export.");
        var root = Path.Combine(Path.GetFullPath(user), ".rb4-setlist-backups", title + "-" + player) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(receiptPath).StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Backup belongs to a different player or game.");
        var receipt = JsonSerializer.Deserialize<SetlistBackup>(File.ReadAllText(receiptPath)) ?? throw new InvalidDataException("Invalid backup receipt.");
        var path = ProfilePath(user, title, player);
        if (!receipt.Original.Equals(path, StringComparison.OrdinalIgnoreCase) || !Path.GetFullPath(receipt.BackupFile).Equals(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(receiptPath))!, "rb_profile.bin"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Backup location does not match this save.");
        var original = File.ReadAllBytes(receipt.BackupFile);
        if (Hash(original) != receipt.BeforeHash || Hash(File.ReadAllBytes(path)) != receipt.AfterHash)
            throw new InvalidOperationException("The save or backup changed. Undo was refused to preserve later game progress.");
        AtomicWrite(path, original);
    }
    private static void AtomicWrite(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, bytes); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
