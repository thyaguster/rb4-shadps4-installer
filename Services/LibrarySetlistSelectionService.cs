using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal static class LibrarySetlistSelectionService
{
    public static InstalledSongInfo[] Selected(IEnumerable<InstalledContentItem> packages) => packages
        .Where(p => p.IsEnabled && p.IsAvailable)
        .SelectMany(p => p.SongDetails?.Songs ?? [])
        .Where(s => s.IsSelected)
        .DistinctBy(s => (s.Id, s.Name, s.Artist)).ToArray();

    public static SetlistSong[] Resolve(IEnumerable<InstalledSongInfo> selected, IReadOnlyList<SetlistSong> catalog)
    {
        var result = new Dictionary<int, SetlistSong>();
        foreach (var song in selected)
        {
            var matches = catalog.Where(c => c.Id == song.Id &&
                c.Name.Normalize().Equals(song.Name.Normalize(), StringComparison.OrdinalIgnoreCase) &&
                c.Artist.Normalize().Equals(song.Artist.Normalize(), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException($"“{song.Name}” is unavailable or its song ID conflicts. Refresh the library and enable its package before adding it.");
            result[song.Id] = matches[0];
        }
        if (result.Count > 100) throw new InvalidOperationException("A setlist can contain up to 100 songs. Select fewer songs.");
        return result.Values.ToArray();
    }
}
