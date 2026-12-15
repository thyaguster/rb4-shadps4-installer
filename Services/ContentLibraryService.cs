using System.Text.Json;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal static class ContentLibraryService
{
    private static readonly object Sync = new();
    public static bool MatchesQuery(InstalledContentItem item, string query) => string.IsNullOrWhiteSpace(query) ||
        new[] { item.Name, item.ContentId, item.Folder, item.SourceLabel, item.CollectionLabel }
            .Concat((item.ImportHistory ?? []).Select(i => i.FileName))
            .Any(value => value.Contains(query, StringComparison.CurrentCultureIgnoreCase)) ||
            item.SongDetails?.Songs.Any(song => song.Matches(query)) == true;
    public static string MetadataPath(string root) => Path.Combine(root, ".rb4-content-library.json");

    public static IReadOnlyList<InstalledContentItem> Decorate(string root, string titleId, IReadOnlyList<InstalledContentItem> items)
    {
        lock (Sync)
        {
            var region = Region(Load(root), titleId);
            return items.Select(item => region.TryGetValue(item.ContentId, out var entry)
                ? item with { Collections = entry.Collections, Source = entry.Source, ImportHistory = entry.Imports }
                : item).ToArray();
        }
    }

    public static void Organise(string root, string titleId, IEnumerable<string> contentIds,
        IDictionary<string, bool?> collections, ContentSourceKind? source)
    {
        lock (Sync)
        {
            var changes = collections.Select(pair => (Name: CollectionName(pair.Key), pair.Value)).ToArray();
            if (source is not null && !Enum.IsDefined(source.Value)) throw new ArgumentException("Unknown source label.");
            var document = Load(root);
            var region = Region(document, titleId);
            foreach (var id in contentIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var previous = region.GetValueOrDefault(id) ?? new ContentLibraryEntry([], null, []);
                var names = new HashSet<string>(previous.Collections, StringComparer.CurrentCultureIgnoreCase);
                foreach (var change in changes)
                {
                    if (change.Value == true) names.Add(change.Name);
                    else if (change.Value == false) names.Remove(change.Name);
                }
                region[id] = previous with { Collections = names.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToArray(), Source = source ?? previous.Source };
            }
            Write(root, document);
        }
    }

    public static void RecordImports(string root, string titleId, IReadOnlyList<(string ContentId, string Source)> imports,
        string batchId, Action<string> prepareFile)
    {
        if (imports.Count == 0) return;
        lock (Sync)
        {
            var document = Load(root);
            var region = Region(document, titleId);
            var now = DateTimeOffset.UtcNow;
            foreach (var import in imports)
            {
                var previous = region.GetValueOrDefault(import.ContentId) ?? new ContentLibraryEntry([], null, []);
                var record = new ContentImportRecord(import.Source, Path.GetFileName(import.Source.TrimEnd('\\', '/')), batchId, now);
                region[import.ContentId] = previous with { Imports = [.. previous.Imports, record] };
            }
            prepareFile(MetadataPath(root));
            Write(root, document);
        }
    }

    public static string CollectionName(string value)
    {
        value = value.Trim();
        if (value.Length is 0 or > 64 || value.Any(char.IsControl))
            throw new ArgumentException("Use a collection name of 1–64 characters.");
        return value;
    }

    private static ContentLibraryDocument Load(string root)
    {
        var path = MetadataPath(root);
        if (!File.Exists(path)) return new(1, new(StringComparer.OrdinalIgnoreCase));
        try
        {
            var document = JsonSerializer.Deserialize<ContentLibraryDocument>(File.ReadAllText(path));
            if (document is null || document.FormatVersion != 1 || document.Regions is null)
                throw new InvalidDataException("Unsupported content library metadata.");
            var regions = new Dictionary<string, Dictionary<string, ContentLibraryEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var region in document.Regions)
            {
                if (region.Value is null) throw new InvalidDataException("Invalid content library region.");
                var entries = new Dictionary<string, ContentLibraryEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in region.Value)
                {
                    var entry = pair.Value;
                    if (entry is null || entry.Collections is null || entry.Imports is null ||
                        entry.Collections.Any(n => string.IsNullOrWhiteSpace(n)) || entry.Imports.Any(i => i is null) ||
                        (entry.Source is not null && !Enum.IsDefined(entry.Source.Value)))
                        throw new InvalidDataException("Invalid content library entry.");
                    entries.Add(pair.Key, entry);
                }
                regions.Add(region.Key, entries);
            }
            return new(1, regions);
        }
        catch (JsonException ex) { throw new InvalidDataException("Content library metadata is damaged; restore its backup before editing it.", ex); }
    }

    private static Dictionary<string, ContentLibraryEntry> Region(ContentLibraryDocument document, string titleId)
    {
        if (!document.Regions.TryGetValue(titleId, out var region))
            document.Regions[titleId] = region = new(StringComparer.OrdinalIgnoreCase);
        return region;
    }

    private static void Write(string root, ContentLibraryDocument document)
    {
        Directory.CreateDirectory(root);
        var path = MetadataPath(root);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
