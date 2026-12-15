using System.Buffers.Binary;
using System.Text;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal sealed record SetlistSong(int Id, string Name, string Artist, float DurationMs, string[] Collections, string Source)
{
    public string Display => Name + " — " + Artist;
    public string AvailabilityLabel => DurationMs <= 0 ? Source : string.Empty;
}
internal static class SetlistSongCatalog
{
    internal static SetlistSong Read(byte[] data, string[] collections, string source)
    {
        if (data.Length is < 884 or > 131072 || BinaryPrimitives.ReadInt32LittleEndian(data) is not (11 or 12))
            throw new InvalidDataException("Unsupported song metadata layout: " + source);
        string Text(int offset) { var bytes = data.AsSpan(offset, 256); var end = bytes.IndexOf((byte)0); return new UTF8Encoding(false, true).GetString(end < 0 ? bytes : bytes[..end]); }
        var id = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        var length = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(880)));
        var name = Text(36); var artist = Text(292);
        if (id <= 0 || string.IsNullOrWhiteSpace(name) || !float.IsFinite(length) || length <= 0 || length > 24 * 60 * 60 * 1000f)
            throw new InvalidDataException("Invalid song ID, title or duration: " + source);
        return new(id, name, artist, length, collections, source);
    }
    public static IReadOnlyList<SetlistSong> Load(InstalledGame game, string addons, CancellationToken token)
    {
        var songs = new Dictionary<int, SetlistSong>();
        var baseRoot = Path.Combine(game.GameLibrary, game.TitleId);
        foreach (var directory in new[] { baseRoot, baseRoot + "-patch" }.Where(Directory.Exists))
        {
            var header = Path.Combine(directory, "main_ps4.hdr"); if (!File.Exists(header)) continue;
            var assets = StartupMovieModService.LocateAssets(File.ReadAllBytes(header), p => p.EndsWith(".songdta_ps4", StringComparison.OrdinalIgnoreCase), allowVersion9: true);
            foreach (var group in assets.GroupBy(p => p.Value.Archive))
            {
                token.ThrowIfCancellationRequested();
                var archive = Path.Combine(directory, group.Key);
                if (!File.Exists(archive)) archive = Path.Combine(baseRoot, group.Key);
                using var stream = File.OpenRead(archive);
                foreach (var entry in group)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Value.Size > 131072) throw new InvalidDataException("Song metadata is too large.");
                    stream.Position = entry.Value.Offset; var data = new byte[entry.Value.Size]; stream.ReadExactly(data);
                    if (data.Length > 912 && data[912] == 1) continue; // Tutorial charts are not library songs.
                    SetlistSong song;
                    try { song = Read(data, [], "Rock Band 4"); }
                    catch (InvalidDataException ex) { throw new InvalidDataException(entry.Key + ": " + ex.Message, ex); }
                    // Update archives also contain metadata for DLC the user has not installed.
                    if (!directory.Equals(baseRoot, StringComparison.OrdinalIgnoreCase) && !songs.ContainsKey(song.Id)) continue;
                    songs[song.Id] = song;
                }
            }
        }
        foreach (var package in ContentProfileService.FindAll(addons, game.TitleId).Where(i => i.IsEnabled && i.IsAvailable))
        {
            var pending = new Stack<string>(); pending.Push(package.Folder);
            while (pending.TryPop(out var folder))
            {
                token.ThrowIfCancellationRequested();
                foreach (var file in Directory.EnumerateFiles(folder, "*.songdta_ps4"))
                {
                    token.ThrowIfCancellationRequested();
                    var data = File.ReadAllBytes(file);
                    if (data.Length > 912 && data[912] == 1) continue;
                    var song = Read(data, package.Collections?.ToArray() ?? [], package.Name);
                    if (songs.TryGetValue(song.Id, out var previous) && previous.Name != song.Name)
                        throw new InvalidDataException($"Conflicting native song ID {song.Id}: {previous.Name} / {song.Name}. Resolve it before exporting setlists.");
                    songs[song.Id] = song;
                }
                foreach (var child in Directory.EnumerateDirectories(folder))
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
            }
        }
        return songs.Values.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
