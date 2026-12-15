using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RB4ShadPS4Installer.Services;

internal sealed record SharedSetlistSong(int Id, string Name, string Artist);
internal sealed record SharedSetlist(int FormatVersion, string Game, string Name, bool Shuffle, SharedSetlistSong[] Songs);
internal sealed record ImportedSetlist(string Name, bool Shuffle, SetlistSong[] Songs, int MissingCount);

// Portable references only: no song assets, native profile IDs, GUIDs or filesystem paths.
internal static class SetlistTransferService
{
    private static readonly JsonSerializerOptions Json = new()
    { WriteIndented = true, MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static void Validate(SharedSetlist value)
    {
        bool Text(string? text, int limit, bool empty = false) => text is not null && text.Length <= limit &&
            !text.Any(char.IsControl) && (empty || !string.IsNullOrWhiteSpace(text));
        if (value is null || value.FormatVersion != 1 || value.Game != "RockBand4" || !Text(value.Name, 32) ||
            value.Songs is null || value.Songs.Length is < 1 or > 100 ||
            value.Songs.Any(s => s is null || s.Id <= 0 || !Text(s.Name, 512) || !Text(s.Artist, 512, true)))
            throw new InvalidDataException("Invalid or unsupported RB4 playlist file. Expected a name and 1–100 song references.");
    }
    public static SharedSetlist Create(string name, bool shuffle, IReadOnlyList<SetlistSong> songs)
    {
        if (songs.Any(s => s.Id <= 0 || !float.IsFinite(s.DurationMs) || s.DurationMs <= 0))
            throw new InvalidOperationException("Enable or remove unavailable songs before exporting this playlist.");
        var value = new SharedSetlist(1, "RockBand4", name.Trim(), shuffle, songs.Select(s => new SharedSetlistSong(s.Id, s.Name, s.Artist)).ToArray());
        Validate(value); return value;
    }
    public static SharedSetlist Read(string path)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Playlist files must be smaller than 1 MB.");
        try
        {
            var value = JsonSerializer.Deserialize<SharedSetlist>(File.ReadAllText(path, Encoding.UTF8), Json)
                ?? throw new InvalidDataException("Playlist file is empty.");
            Validate(value); return value;
        }
        catch (JsonException ex) { throw new InvalidDataException("This is not a supported RB4 playlist file.", ex); }
    }
    public static void Write(string path, SharedSetlist value)
    {
        Validate(value);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Choose an absolute playlist file path.");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json), new UTF8Encoding(false)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static string Normalize(string value) => value.Trim().Normalize(NormalizationForm.FormC);
    private static bool Same(string a, string b) => Normalize(a).Equals(Normalize(b), StringComparison.OrdinalIgnoreCase);
    public static ImportedSetlist Resolve(SharedSetlist value, IReadOnlyList<SetlistSong> catalog)
    {
        Validate(value); var result = new List<SetlistSong>(); var missing = 0;
        foreach (var reference in value.Songs)
        {
            // A native ID alone is insufficient: another installation can have a custom
            // song with that ID. Verify metadata before preferring the ID match.
            var candidates = catalog.Where(s => Same(s.Name, reference.Name) && Same(s.Artist, reference.Artist)).ToArray();
            var exact = candidates.Where(s => s.Id == reference.Id).ToArray();
            SetlistSong? song = exact.Length == 1 ? exact[0] : candidates.Length == 1 ? candidates[0] : null;
            if (song is null)
            {
                missing++;
                song = new(-result.Count - 1, reference.Name, reference.Artist, 0, [],
                    candidates.Length > 1 ? "Ambiguous song match" : "Song not installed or enabled");
            }
            result.Add(song);
        }
        return new(value.Name, value.Shuffle, result.ToArray(), missing);
    }
    public static string UniqueName(string original, IEnumerable<string> existingNames, bool copy)
    {
        var existing = existingNames.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var root = original.Trim();
        if (root.Length == 0) root = "Setlist";
        if (!copy && root.Length <= 32 && !existing.Contains(root)) return root;
        for (var number = copy ? 1 : 2; number < 1000; number++)
        {
            var suffix = copy ? (number == 1 ? " (copy)" : $" (copy {number})") : $" ({number})";
            var name = root[..Math.Min(root.Length, 32 - suffix.Length)];
            if (name.Length > 0 && char.IsHighSurrogate(name[^1])) name = name[..^1];
            name += suffix;
            if (!existing.Contains(name)) return name;
        }
        throw new InvalidOperationException("Choose a different playlist name.");
    }
}
