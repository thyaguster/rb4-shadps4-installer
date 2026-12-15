using System.Text;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal static class ContentSongLibraryService
{
    public static IReadOnlyList<InstalledContentItem> Load(IReadOnlyList<InstalledContentItem> packages, string user, string title, CancellationToken token)
    {
        var membership = new Dictionary<int, List<SongSetlistMembership>>(); var complete = true;
        string[] players;
        try { players = NativeSetlistService.Players(user, title); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { players = []; complete = false; }
        foreach (var player in players)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var list in NativeSetlistService.Read(user, title, player).Document.Setlists)
                    foreach (var id in list.SongIds.Distinct())
                    {
                        if (!membership.TryGetValue(id, out var references)) membership[id] = references = [];
                        references.Add(new(list.Name, player));
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
            { complete = false; }
        }
        var result = new List<InstalledContentItem>();
        foreach (var package in packages)
        {
            token.ThrowIfCancellationRequested();
            var songs = new List<InstalledSongInfo>(); var issues = new List<string>();
            var identities = new HashSet<(int, string, string)>(); var ids = new HashSet<int>();
            var status = package.IsAvailable ? null : "Source unavailable";
            if (package.IsAvailable)
            {
                var pending = new Stack<string>(); pending.Push(package.Folder); var scanned = 0;
                while (pending.TryPop(out var folder))
                {
                    token.ThrowIfCancellationRequested();
                    string[] files, children;
                    try
                    {
                        files = Directory.EnumerateFiles(folder, "*.songdta_ps4").Take(10001).ToArray();
                        children = Directory.EnumerateDirectories(folder).ToArray();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { issues.Add("Could not read " + Path.GetFileName(folder) + ": " + ex.Message); continue; }
                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        if (++scanned > 10000) { issues.Add("Only the first 10,000 song metadata entries were scanned."); break; }
                        try
                        {
                            var info = new FileInfo(file);
                            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { issues.Add("Skipped linked metadata file: " + info.Name); continue; }
                            if (info.Length > 131072) throw new InvalidDataException("Song metadata exceeds 128 KB.");
                            var data = File.ReadAllBytes(file);
                            if (data.Length > 912 && data[912] == 1) continue;
                            var song = SetlistSongCatalog.Read(data, package.Collections?.ToArray() ?? [], package.Name);
                            if (!identities.Add((song.Id, song.Name, song.Artist))) continue;
                            if (!ids.Add(song.Id)) issues.Add("Conflicting metadata for song ID " + song.Id + ": " + song.Name);
                            songs.Add(new(song.Id, song.Name, song.Artist, song.DurationMs,
                                membership.GetValueOrDefault(song.Id)?.ToArray() ?? [], complete));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
                        { issues.Add(Path.GetFileName(file) + ": " + ex.Message); }
                    }
                    if (scanned > 10000) break;
                    foreach (var child in children)
                    {
                        try { if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { issues.Add("Could not inspect " + Path.GetFileName(child)); }
                    }
                }
            }
            var details = new ContentSongDetails(songs.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(), issues, status)
                { IsExpanded = package.SongDetails?.IsExpanded == true };
            result.Add(package with { SongDetails = details });
        }
        return result;
    }
}
