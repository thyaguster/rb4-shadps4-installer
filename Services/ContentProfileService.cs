using System.Text.Json;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal sealed record ContentProfileSummary(string Name, int EnabledCount)
{
    public string Display => $"{Name}  •  {EnabledCount:N0} enabled";
}

internal sealed record ContentProfilesDocument(
    int FormatVersion,
    Dictionary<string, Dictionary<string, string[]>> Regions,
    Dictionary<string, string>? Active = null);

internal sealed record ContentProfileState(string? Name, bool Modified, int EnabledCount)
{
    public string Display => Name is null ? "Current selection" : Name + (Modified ? " (modified)" : "");
}

internal static class ContentProfileService
{
    private const string ProfilesFile = ".rb4-content-profiles.json";
    private const string DisabledFolder = ".rb4-disabled-content";

    public static string DisabledRoot(string addonDirectory, string titleId) =>
        Path.Combine(addonDirectory, DisabledFolder, titleId);

    public static IReadOnlyList<InstalledContentItem> FindAll(string addonDirectory, string titleId) =>
        ContentLibraryService.Decorate(addonDirectory, titleId, InstalledContentScanner.Find(addonDirectory, titleId)
            .Concat(InstalledContentScanner.Find(Path.Combine(addonDirectory, DisabledFolder), titleId, enabled: false))
            .Concat(LinkedContentService.Find(addonDirectory, titleId))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.ContentId, StringComparer.OrdinalIgnoreCase)
            .ToArray());

    public static IReadOnlyList<ContentProfileSummary> List(string addonDirectory, string titleId)
    {
        var profiles = GetRegion(Load(addonDirectory), titleId);
        return profiles.OrderBy(pair => pair.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(pair => new ContentProfileSummary(pair.Key, pair.Value.Length)).ToArray();
    }

    public static string[] EnabledKeys(string addonDirectory, string titleId, string name)
    {
        var region = GetRegion(Load(addonDirectory), titleId);
        var entry = region.FirstOrDefault(p => p.Key.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        return entry.Value?.ToArray() ?? throw new InvalidOperationException("The selected content profile no longer exists.");
    }
    public static ContentProfileState State(string addonDirectory, string titleId, IEnumerable<InstalledContentItem> items)
    {
        var doc = Load(addonDirectory); var region = GetRegion(doc, titleId);
        var active = doc.Active?.FirstOrDefault(p => p.Key.Equals(titleId, StringComparison.OrdinalIgnoreCase)).Value;
        var enabled = items.Where(i => i.IsEnabled).Select(i => i.ProfileKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = region.FirstOrDefault(p => p.Key.Equals(active, StringComparison.CurrentCultureIgnoreCase));
        return selected.Value is null ? new(null, false, enabled.Count) : new(selected.Key, !enabled.SetEquals(selected.Value), enabled.Count);
    }
    private static ContentProfilesDocument Remember(ContentProfilesDocument doc, string title, string name)
    {
        var active = doc.Active ?? new(StringComparer.OrdinalIgnoreCase);
        var key = active.Keys.FirstOrDefault(k => k.Equals(title, StringComparison.OrdinalIgnoreCase));
        if (key is not null) active.Remove(key);
        active[title] = name; return doc with { Active = active };
    }
    public static bool RememberIfCurrent(string addonDirectory, string titleId, string name)
    {
        var keys = EnabledKeys(addonDirectory, titleId, name);
        if (!FindAll(addonDirectory, titleId).Where(i => i.IsEnabled).Select(i => i.ProfileKey).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(keys)) return false;
        var doc = Load(addonDirectory); Write(addonDirectory, Remember(doc, titleId, name)); return true;
    }
    public static void Rename(string addonDirectory, string titleId, string oldName, string newName)
    {
        newName = NormalizeName(newName); var doc = Load(addonDirectory); var region = GetOrCreateRegion(doc, titleId);
        var old = region.Keys.FirstOrDefault(k => k.Equals(oldName, StringComparison.CurrentCultureIgnoreCase))
            ?? throw new InvalidOperationException("The selected content profile no longer exists.");
        if (region.Keys.Any(k => !k.Equals(old, StringComparison.Ordinal) && k.Equals(newName, StringComparison.CurrentCultureIgnoreCase)))
            throw new InvalidOperationException("Another content profile already has this name.");
        var keys = region[old]; region.Remove(old); region[newName] = keys;
        if (doc.Active?.Any(p => p.Key.Equals(titleId, StringComparison.OrdinalIgnoreCase) && p.Value.Equals(old, StringComparison.CurrentCultureIgnoreCase)) == true)
            doc = Remember(doc, titleId, newName);
        Write(addonDirectory, doc);
    }
    public static void Save(string addonDirectory, string titleId, string name, IEnumerable<InstalledContentItem> items) =>
        SaveKeys(addonDirectory, titleId, name, items.Where(item => item.IsEnabled).Select(item => item.ProfileKey));

    internal static void SaveKeys(string addonDirectory, string titleId, string name, IEnumerable<string> keys)
    {
        name = NormalizeName(name);
        var document = Load(addonDirectory);
        var region = GetOrCreateRegion(document, titleId);
        var existing = region.Keys.FirstOrDefault(value => value.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (existing is not null && !existing.Equals(name, StringComparison.Ordinal)) region.Remove(existing);
        region[name] = keys
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        Write(addonDirectory, document);
    }

    public static void Delete(string addonDirectory, string titleId, string name)
    {
        var document = Load(addonDirectory);
        var region = GetOrCreateRegion(document, titleId);
        var key = region.Keys.FirstOrDefault(value => value.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (key is null) return;
        region.Remove(key);
        if (document.Active is not null)
            foreach (var activeKey in document.Active.Where(p => p.Key.Equals(titleId, StringComparison.OrdinalIgnoreCase) && p.Value.Equals(key, StringComparison.CurrentCultureIgnoreCase)).Select(p => p.Key).ToArray()) document.Active.Remove(activeKey);
        Write(addonDirectory, document);
    }

    public static int Apply(string addonDirectory, string titleId, string name, Func<bool>? isEmulatorRunning = null)
    {
        var document = Load(addonDirectory);
        var region = GetRegion(document, titleId);
        var profile = region.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (string.IsNullOrWhiteSpace(profile.Key)) throw new InvalidOperationException("The selected content profile no longer exists.");
        var enabled = new HashSet<string>(profile.Value, StringComparer.OrdinalIgnoreCase);
        var all = FindAll(addonDirectory, titleId);
        return MoveTransactional(addonDirectory, titleId,
            all.Where(item => item.IsEnabled != enabled.Contains(item.ProfileKey)).ToArray(), isEmulatorRunning,
            () => Write(addonDirectory, Remember(document, titleId, profile.Key)));
    }

    public static int SetEnabled(string addonDirectory, string titleId, IReadOnlyList<InstalledContentItem> items, bool enabled, Func<bool>? isEmulatorRunning = null) =>
        MoveTransactional(addonDirectory, titleId, items.Where(item => item.IsEnabled != enabled).ToArray(), isEmulatorRunning);

    private static int MoveTransactional(string addonDirectory, string titleId, IReadOnlyList<InstalledContentItem> items, Func<bool>? isEmulatorRunning = null, Action? afterChanges = null)
    {
        if (items.Count > 0 && (isEmulatorRunning?.Invoke() ?? ShadPs4ProcessGuard.FindRunning().Count > 0))
            throw new InvalidOperationException("Close shadPS4 before changing enabled content.");
        var activeRoot = Path.GetFullPath(Path.Combine(addonDirectory, titleId));
        var disabledRoot = Path.GetFullPath(DisabledRoot(addonDirectory, titleId));
        var moves = new List<(string Source, string Destination)>();
        foreach (var item in items.Where(i => !i.IsLinked))
        {
            var source = Path.GetFullPath(item.Folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var expectedParent = item.IsEnabled ? activeRoot : disabledRoot;
            if (!string.Equals(Path.GetDirectoryName(source), expectedParent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A selected content folder is outside the managed active/disabled locations.");
            var destinationRoot = item.IsEnabled ? disabledRoot : activeRoot;
            var destination = Path.Combine(destinationRoot, Path.GetFileName(source));
            if (Directory.Exists(destination))
                throw new IOException($"Content already exists in the target profile: {Path.GetFileName(source)}");
            moves.Add((source, destination));
        }

        var completed = new List<(string Source, string Destination)>();
        var linked = items.Where(i => i.IsLinked).ToArray(); var linksChanged = false;
        try
        {
            foreach (var move in moves)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(move.Destination)!);
                Directory.Move(move.Source, move.Destination);
                completed.Add(move);
            }
            LinkedContentService.SetStates(addonDirectory, titleId, linked, isEmulatorRunning); linksChanged = linked.Length > 0;
            afterChanges?.Invoke();
            return completed.Count + linked.Length;
        }
        catch (Exception original)
        {
            var failures = new List<Exception>();
            if (linksChanged)
                try { LinkedContentService.SetStates(addonDirectory, titleId, linked.Select(i => i with { IsEnabled = !i.IsEnabled }).ToArray(), isEmulatorRunning); }
                catch (Exception ex) { failures.Add(ex); }
            foreach (var move in completed.AsEnumerable().Reverse())
                try { if (Directory.Exists(move.Destination) && !Directory.Exists(move.Source)) Directory.Move(move.Destination, move.Source); }
                catch (Exception ex) { failures.Add(ex); }
            if (failures.Count > 0) throw new AggregateException("Content-profile changes could not be fully restored.", new[] { original }.Concat(failures));
            throw;
        }
    }

    private static string NormalizeName(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 60) throw new ArgumentException("Enter a profile name between 1 and 60 characters.");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("The profile name contains invalid characters.");
        return name;
    }

    private static ContentProfilesDocument Load(string addonDirectory)
    {
        var path = Path.Combine(addonDirectory, ProfilesFile);
        if (!File.Exists(path)) return new(1, new(StringComparer.OrdinalIgnoreCase));
        try
        {
            var doc = JsonSerializer.Deserialize<ContentProfilesDocument>(File.ReadAllText(path));
            if (doc is null || doc.FormatVersion != 1 || doc.Regions is null || doc.Regions.Any(r => r.Value is null || r.Value.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value is null || p.Value.Any(string.IsNullOrWhiteSpace))) || doc.Active?.Any(a => string.IsNullOrWhiteSpace(a.Value)) == true)
                throw new InvalidDataException("Invalid content-profile data. It was not overwritten.");
            return doc;
        }
        catch (JsonException ex) { throw new InvalidDataException("Content-profile data is damaged. It was not overwritten.", ex); }
    }

    private static Dictionary<string, string[]> GetRegion(ContentProfilesDocument document, string titleId) =>
        document.Regions.FirstOrDefault(pair => pair.Key.Equals(titleId, StringComparison.OrdinalIgnoreCase)).Value
        ?? new Dictionary<string, string[]>(StringComparer.CurrentCultureIgnoreCase);

    private static Dictionary<string, string[]> GetOrCreateRegion(ContentProfilesDocument document, string titleId)
    {
        var existing = document.Regions.FirstOrDefault(pair => pair.Key.Equals(titleId, StringComparison.OrdinalIgnoreCase));
        if (existing.Value is not null) return existing.Value;
        var created = new Dictionary<string, string[]>(StringComparer.CurrentCultureIgnoreCase);
        document.Regions[titleId] = created;
        return created;
    }

    private static void Write(string addonDirectory, ContentProfilesDocument document)
    {
        Directory.CreateDirectory(addonDirectory);
        var path = Path.Combine(addonDirectory, ProfilesFile);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true })); File.Move(temporary, path, overwrite: true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
