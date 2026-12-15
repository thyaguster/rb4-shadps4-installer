using System.Text.Json;
using RB4ShadPS4Installer.Services;

internal static class SetlistManagementRegression
{
    public static void Run(string root)
    {
        var area = Path.Combine(root, "setlist-management"); Directory.CreateDirectory(area);
        var a = new SetlistSong(5045, "Música", "Artista", 1000, [], "Stock");
        var b = new SetlistSong(5024, "Second song", "Band", 2000, [], "Custom");
        var shared = SetlistTransferService.Create("Favourites", true, [a,b,a]);
        var file = Path.Combine(area, "shared.rb4setlist"); SetlistTransferService.Write(file, shared);
        var loaded = SetlistTransferService.Read(file);
        Check(loaded.Name == "Favourites" && loaded.Shuffle && loaded.Songs.Select(s => s.Id).SequenceEqual(new[]{a.Id,b.Id,a.Id}), "portable file preserves name, shuffle, repeated songs and order");
        using (var json = JsonDocument.Parse(File.ReadAllText(file)))
            Check(json.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[]{"FormatVersion","Game","Name","Shuffle","Songs"}.Order()), "file contains references rather than player saves or paths");
        var localB = b with { Id = 900001, DurationMs = 4321 };
        var resolved = SetlistTransferService.Resolve(loaded, [a,localB]);
        Check(resolved.MissingCount == 0 && resolved.Songs[1].Id == localB.Id && resolved.Songs[1].DurationMs == localB.DurationMs, "matching metadata resolves changed native IDs and uses local durations");
        var wrong = b with { Name = "Different song", Artist = "Someone else" };
        resolved = SetlistTransferService.Resolve(loaded, [a,wrong]);
        Check(resolved.MissingCount == 1 && resolved.Songs[1].Id < 0 && resolved.Songs.Length == 3, "an ID collision never silently selects an unrelated song or drops a reference");
        resolved = SetlistTransferService.Resolve(loaded, [a,localB,localB with { Id = 900002 }]);
        Check(resolved.MissingCount == 1 && resolved.Songs[1].Source.Contains("Ambiguous"), "ambiguous title/artist matches are kept unresolved");
        resolved = SetlistTransferService.Resolve(loaded, [a,b,localB]);
        Check(resolved.MissingCount == 0 && resolved.Songs[1].Id == b.Id, "verified original ID disambiguates equivalent metadata");
        var unicode = a with { Name = "Mu\u0301sica", Artist = "ARTISTA" };
        Check(SetlistTransferService.Resolve(SetlistTransferService.Create("Unicode", false, [a]), [unicode]).MissingCount == 0, "canonical Unicode and case differences match");
        var before = File.ReadAllBytes(file);
        Reject(() => SetlistTransferService.Write(file, shared with { FormatVersion = 2 }), "unknown format version rejected");
        Check(File.ReadAllBytes(file).SequenceEqual(before), "invalid export does not replace an existing playlist");
        Reject(() => SetlistTransferService.Create("Empty", false, []), "empty playlist rejected");
        Reject(() => SetlistTransferService.Create("Too long", false, Enumerable.Repeat(a,101).ToArray()), "100-song file limit enforced");
        Reject(() => SetlistTransferService.Create("Unresolved", false, [a with { DurationMs = 0 }]), "unresolved references cannot be exported with invented metadata");
        File.WriteAllText(file, "{\"FormatVersion\":1,\"Game\":\"RockBand4\",\"Name\":\"Bad\",\"Shuffle\":false,\"Songs\":[null]}");
        Reject(() => SetlistTransferService.Read(file), "null song entry rejected");
        File.WriteAllText(file, JsonSerializer.Serialize(shared).TrimEnd('}') + ",\"Executable\":\"ignored.exe\"}");
        Reject(() => SetlistTransferService.Read(file), "unknown executable/path fields rejected");
        File.WriteAllBytes(file, new byte[1024*1024+1]); Reject(() => SetlistTransferService.Read(file), "oversized file rejected");
        var firstCopy = SetlistTransferService.UniqueName(new string('x',32), [], true);
        var nextCopy = SetlistTransferService.UniqueName(new string('x',32), [firstCopy], true);
        Check(firstCopy.Length <= 32 && nextCopy.Length <= 32 && firstCopy != nextCopy, "copy suffixes respect name limits and existing copies");
        Check(SetlistTransferService.UniqueName("Favourites", ["FAVOURITES"], false) != "Favourites", "import names avoid case-insensitive collisions");

        const string title = "CUSA02084"; const string player = "1000";
        var user = Path.Combine(area,"user"); var path = NativeSetlistService.ProfilePath(user,title,player);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var doc = NativeSetlistCodec.Read(NativeSetlistRegression.Fixture());
        var one = new NativeSetlist("First", 1000, [a.Id], false, Guid.NewGuid().ToByteArray());
        var two = new NativeSetlist("Second", 2000, [b.Id], true, Guid.NewGuid().ToByteArray());
        var raw = NativeSetlistCodec.Write(doc,[one,two]); File.WriteAllBytes(path,raw);
        var snapshot = NativeSetlistService.Read(user,title,player);
        Reject(() => NativeSetlistService.Delete(user,title,player,snapshot,one.Identity,()=>true), "deletion blocked while emulator is running");
        Reject(() => NativeSetlistService.Delete(user,title,player,snapshot,Guid.NewGuid().ToByteArray(),()=>false), "unknown identity cannot delete a playlist");
        var receipt = NativeSetlistService.Delete(user,title,player,snapshot,one.Identity,()=>false);
        var after = NativeSetlistService.Read(user,title,player);
        Check(after.Document.Setlists.Length == 1 && after.Document.Setlists[0].Identity.SequenceEqual(two.Identity) && after.Document.Setlists[0].Shuffle, "deletion removes just the selected identity and retains other playlists");
        Check(after.Document.Prefix.SequenceEqual(snapshot.Document.Prefix) && after.Document.Suffix.SequenceEqual(snapshot.Document.Suffix), "deletion preserves unrelated profile sections");
        Reject(() => NativeSetlistService.Delete(user,title,player,snapshot,two.Identity,()=>false), "stale deletion rejected");
        var lastReceipt = NativeSetlistService.Delete(user,title,player,after,two.Identity,()=>false);
        Check(NativeSetlistService.Read(user,title,player).Document.Setlists.Length == 0, "last saved setlist can be deleted");
        NativeSetlistService.Restore(user,title,player,lastReceipt,()=>false);
        NativeSetlistService.Restore(user,title,player,receipt,()=>false);
        Check(File.ReadAllBytes(path).SequenceEqual(raw), "deletion backups restore exact original bytes");
        File.WriteAllBytes(path,NativeSetlistCodec.Write(doc,[one,two with {Identity=one.Identity}]));
        var ambiguous = NativeSetlistService.Read(user,title,player);
        Reject(() => NativeSetlistService.Delete(user,title,player,ambiguous,one.Identity,()=>false), "ambiguous identity refuses bulk deletion");
        Console.WriteLine("Setlist management passed (portable references, ID collision/ambiguity handling, limits, unique names, deletion isolation, backups/undo and live/stale guards).");
    }
    private static void Check(bool value,string message) { if(!value)throw new Exception(message); }
    private static void Reject(Action action,string message)
    { try { action(); } catch(Exception ex) when(ex is InvalidDataException or InvalidOperationException or ArgumentException) { return; } throw new Exception(message); }
}
