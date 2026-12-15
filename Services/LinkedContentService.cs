using System.Text;
using System.Text.Json;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal sealed record LinkedContentEntry(string TitleId, string ContentId, string Name, string Folder, string? Version, bool Enabled = true);
internal sealed record LinkedContentDocument(int FormatVersion, IReadOnlyList<LinkedContentEntry> Entries);

internal static class LinkedContentService
{
    private static readonly object Sync = new();
    public static string RegistryPath(string root) => Path.Combine(root, ".rb4-linked-content.json");
    public static string ManifestPath(string root, string titleId)
    {
        ValidateTitle(titleId);
        return Path.Combine(root, ".rb4-links", titleId + ".txt");
    }
    private static void ValidateTitle(string titleId)
    { if (titleId is not ("CUSA02084" or "CUSA02901")) throw new ArgumentException("Unsupported RB4 region."); }
    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    private static bool Inside(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase) || path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static LinkedContentDocument Load(string root)
    {
        if (!File.Exists(RegistryPath(root))) return new(1, []);
        try
        {
            if (new FileInfo(RegistryPath(root)).Length > 8 * 1024 * 1024) throw new InvalidDataException("Linked-content registry is too large; it was not overwritten.");
            var doc = JsonSerializer.Deserialize<LinkedContentDocument>(File.ReadAllText(RegistryPath(root)));
            if (doc is null || doc.FormatVersion != 1 || doc.Entries is null || doc.Entries.Any(e => e is null ||
                string.IsNullOrWhiteSpace(e.ContentId) || string.IsNullOrWhiteSpace(e.Folder) || !Path.IsPathFullyQualified(e.Folder) || e.Folder.Any(char.IsControl)))
                throw new InvalidDataException("Invalid linked-content registry. Restore its backup before editing it.");
            foreach (var e in doc.Entries)
            {
                ValidateTitle(e.TitleId);
                AddonMetadataService.Validate(new(e.Folder, e.TitleId, e.ContentId, e.Name, "ac"), e.TitleId);
            }
            if (doc.Entries.GroupBy(e => e.TitleId + ":" + e.ContentId, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1))
                throw new InvalidDataException("Duplicate linked-content identities in the registry.");
            return doc;
        }
        catch (JsonException ex) { throw new InvalidDataException("Linked-content registry is damaged; it was not overwritten.", ex); }
    }
    public static IReadOnlySet<string> RegisteredIds(string root, string titleId)
    {
        lock (Sync) return Load(root).Entries.Where(e => e.TitleId == titleId).Select(e => e.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    public static bool HasEnabled(string root, string titleId)
    { lock (Sync) return Load(root).Entries.Any(e => e.TitleId == titleId && e.Enabled); }
    public static bool Supports(string? executable) => LocalTrophySupportService.HasMarker(executable, "RB4_LINKED_CONTENT_V1");
    public static IReadOnlyList<InstalledContentItem> Find(string root, string titleId)
    {
        ValidateTitle(titleId);
        lock (Sync)
            return Load(root).Entries.Where(e => e.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase)).Select(e =>
            {
                var available = false;
                try
                {
                    var values = ParamSfoReader.Read(Path.Combine(e.Folder, "sce_sys", "param.sfo"));
                    available = values.GetValueOrDefault("TITLE_ID") == titleId && values.GetValueOrDefault("CONTENT_ID") == e.ContentId && values.GetValueOrDefault("CATEGORY") == "ac";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                return new InstalledContentItem(e.Name, e.ContentId, e.Folder, e.Version, e.Enabled, IsLinked: true, IsAvailable: available);
            }).ToArray();
    }
    public static IReadOnlyList<string> Discover(string selected, string titleId)
    {
        ValidateTitle(titleId);
        selected = Normalize(selected);
        if (File.Exists(Path.Combine(selected, "sce_sys", "param.sfo"))) return [selected];
        // Only package-root children, optionally inside a title-ID wrapper. Do not recurse into songs.
        var root = Directory.Exists(Path.Combine(selected, titleId)) ? Path.Combine(selected, titleId) : selected;
        return Directory.EnumerateDirectories(root).Where(p => File.Exists(Path.Combine(p, "sce_sys", "param.sfo"))).Take(5001).ToArray();
    }
    public static int Add(string root, string titleId, IReadOnlyList<string> folders, Func<bool>? isEmulatorRunning = null)
    {
        ValidateTitle(titleId);
        if (isEmulatorRunning?.Invoke() ?? ShadPs4ProcessGuard.FindRunning().Count > 0) throw new InvalidOperationException("Close shadPS4 before changing linked content.");
        lock (Sync)
        {
            var doc = Load(root); var entries = doc.Entries.ToList();
            var installed = InstalledContentScanner.Find(root, titleId).Concat(InstalledContentScanner.Find(Path.Combine(root, ".rb4-disabled-content"), titleId, false));
            var identities = new HashSet<string>(installed.Select(i => i.ContentId).Concat(entries.Where(e => e.TitleId == titleId).Select(e => e.ContentId)), StringComparer.OrdinalIgnoreCase);
            var count = 0;
            foreach (var folder in folders)
            {
                var source = Normalize(folder);
                var managed = Normalize(root);
                if (Inside(source, managed) || Inside(managed, source) || source.Any(char.IsControl))
                    throw new InvalidOperationException("Choose an external extracted package, outside the managed add-on directory.");
                var direct = Path.Combine(source, "sce_sys", "param.sfo");
                if (!File.Exists(direct)) throw new InvalidDataException("Linked folders must contain sce_sys\\param.sfo directly. Extract PKGs first.");
                var metadata = AddonMetadataService.ReadPackageRoot(source);
                AddonMetadataService.Validate(metadata, titleId);
                if (!identities.Add(metadata.ContentId)) throw new InvalidOperationException("This content ID is already copied or linked: " + metadata.ContentId);
                var values = ParamSfoReader.Read(direct);
                entries.Add(new(titleId, metadata.ContentId, metadata.Name, source, values.GetValueOrDefault("VERSION")));
                count++;
            }
            if (identities.Count > 2500) throw new InvalidOperationException("The emulator supports up to 2,500 add-on packages per game. Remove unused packages first.");
            if (count > 0) Write(root, titleId, new(1, entries));
            return count;
        }
    }
    public static void SetStates(string root, string titleId, IReadOnlyList<InstalledContentItem> changed, Func<bool>? isEmulatorRunning = null)
    {
        if (changed.Count == 0) return;
        if (isEmulatorRunning?.Invoke() ?? ShadPs4ProcessGuard.FindRunning().Count > 0) throw new InvalidOperationException("Close shadPS4 before changing linked content.");
        lock (Sync)
        {
            var doc = Load(root); var entries = doc.Entries.ToList();
            foreach (var item in changed)
            {
                var index = entries.FindIndex(e => e.TitleId == titleId && e.ContentId.Equals(item.ContentId, StringComparison.OrdinalIgnoreCase) && Normalize(e.Folder).Equals(Normalize(item.Folder), StringComparison.OrdinalIgnoreCase));
                if (!item.IsLinked || index < 0 || entries[index].Enabled != item.IsEnabled) throw new InvalidOperationException("Linked content changed; refresh the library before switching profiles.");
                entries[index] = entries[index] with { Enabled = !item.IsEnabled };
            }
            if (changed.Count > 0) Write(root, titleId, new(1, entries));
        }
    }
    public static int Remove(string root, string titleId, IReadOnlyList<InstalledContentItem> items, Func<bool>? isEmulatorRunning = null)
    {
        if (isEmulatorRunning?.Invoke() ?? ShadPs4ProcessGuard.FindRunning().Count > 0) throw new InvalidOperationException("Close shadPS4 before removing links.");
        lock (Sync)
        {
            var doc = Load(root);
            if (items.Any(i => !i.IsLinked)) throw new InvalidOperationException("Only external links can be removed with this action.");
            var remaining = doc.Entries.Where(e => e.TitleId != titleId || !items.Any(i => e.ContentId.Equals(i.ContentId, StringComparison.OrdinalIgnoreCase) && Normalize(e.Folder).Equals(Normalize(i.Folder), StringComparison.OrdinalIgnoreCase))).ToArray();
            var count = doc.Entries.Count - remaining.Length;
            if (count > 0) Write(root, titleId, new(1, remaining));
            return count;
        }
    }
    private static void Write(string root, string titleId, LinkedContentDocument document)
    {
        var registry = RegistryPath(root); var manifest = ManifestPath(root, titleId);
        var transactionRoot = Path.Combine(root, ".rb4-link-transactions", Guid.NewGuid().ToString("N"));
        using var transaction = new FileTransaction(transactionRoot, titleId, false);
        try
        {
            transaction.PrepareFile(registry); transaction.PrepareFile(manifest);
            AtomicWrite(registry, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
            var lines = document.Entries.Where(e => e.TitleId == titleId && e.Enabled).Select(e => e.ContentId + "\t" + e.Folder);
            AtomicWrite(manifest, "RB4_LINKED_CONTENT_V1\n" + string.Join("\n", lines) + "\n");
            transaction.Commit();
        }
        catch { transaction.Rollback(); throw; }
    }
    private static void AtomicWrite(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, value, new UTF8Encoding(false)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
