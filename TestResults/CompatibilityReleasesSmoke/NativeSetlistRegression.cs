using System.Text;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

internal static class NativeSetlistRegression
{
    internal static byte[] Fixture(int seed = 1234567, bool trailing = false)
    {
        using var prefix = new MemoryStream(); using var p = new BinaryWriter(prefix);
        p.Write((byte)0x7a); p.Write(25); p.Write((byte)0x7a); p.Write(28); p.Write(new byte[64]);
        using var suffix = new MemoryStream(); using var w = new BinaryWriter(suffix);
        void Start(int version) { w.Write((byte)0x7a); w.Write(version); }
        void End() => w.Write((byte)0x7b);
        Start(0); w.Write(0L); Start(0); w.Write(0); w.Write(0); End(); End();
        Start(0); w.Write(0); End();
        Start(6); w.Write(new byte[24]); w.Write(0); w.Write(new byte[20]); End();
        Start(1); w.Write(0); w.Write(0); w.Write(new byte[4]); End();
        w.Write(0); End();
        using var header = new MemoryStream(); using var h = new BinaryWriter(header);
        h.Write((byte)0x7a); h.Write(0); h.Write(seed);
        return NativeSetlistCodec.Write(new(header.ToArray(), prefix.ToArray(), suffix.ToArray(), [], trailing ? [0xde, 0xad, 0xbe, 0xef, 0x7b] : []), []);
    }
    public static void Run(string root)
    {
        foreach (var seed in new[] { 1, 1234567, int.MaxValue, -1, int.MinValue })
        {
            var raw = Fixture(seed, true); var doc = NativeSetlistCodec.Read(raw);
            Check(raw.SequenceEqual(NativeSetlistCodec.Write(doc, doc.Setlists)), "signed seeds and opaque trailing bytes round-trip exactly");
            var list = new NativeSetlist("Músicas favoritas", 123000, [90023914, 1020499], true, Guid.NewGuid().ToByteArray());
            var edited = NativeSetlistCodec.Read(NativeSetlistCodec.Write(doc, [list]));
            Check(edited.Setlists.Single().SongIds.SequenceEqual(list.SongIds) && edited.Setlists[0].Name == list.Name && edited.Setlists[0].Shuffle, "UTF-8 names, song order and shuffle retained");
            Check(edited.Prefix.SequenceEqual(doc.Prefix) && edited.Suffix.SequenceEqual(doc.Suffix) && edited.TrailingBytes.SequenceEqual(doc.TrailingBytes), "unrelated profile bytes preserved");
            Reject(() => NativeSetlistCodec.Write(doc, [list with { SongIds = [] }]), "empty list rejected");
            Reject(() => NativeSetlistCodec.Write(doc, [list with { DurationMs = float.NaN }]), "invalid duration rejected");
            Reject(() => NativeSetlistCodec.Write(doc, Enumerable.Repeat(list, 33).ToArray()), "setlist count limit enforced");
            var corrupt = raw.ToArray(); corrupt[1] = 9;
            Reject(() => NativeSetlistCodec.Read(corrupt), "unknown envelope rejected");
        }
        var user = Path.Combine(root, "setlist-user");
        var path = NativeSetlistService.ProfilePath(user, "CUSA02084", "1000");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, Fixture());
        var snapshot = NativeSetlistService.Read(user, "CUSA02084", "1000");
        var draft = new NativeSetlist("PC setlist", 100000, [5045], false, Guid.NewGuid().ToByteArray());
        Reject(() => NativeSetlistService.Write(user, "CUSA02084", "1000", snapshot, [draft], () => true), "live-game write rejected");
        Check(File.ReadAllBytes(path).SequenceEqual(Fixture()), "live guard preserves original");
        var receipt = NativeSetlistService.Write(user, "CUSA02084", "1000", snapshot, [draft], () => false);
        Check(NativeSetlistService.Read(user, "CUSA02084", "1000").Document.Setlists.Single().Name == draft.Name, "export saved to selected player");
        Reject(() => NativeSetlistService.Write(user, "CUSA02084", "1000", snapshot, [draft], () => false), "stale snapshot rejected");
        NativeSetlistService.Restore(user, "CUSA02084", "1000", receipt, () => false);
        Check(File.ReadAllBytes(path).SequenceEqual(Fixture()), "undo restores exact original bytes");
        receipt = NativeSetlistService.Write(user, "CUSA02084", "1000", snapshot, [draft], () => false);
        File.AppendAllText(path, "later progress");
        Reject(() => NativeSetlistService.Restore(user, "CUSA02084", "1000", receipt, () => false), "undo protects later progress");
        Reject(() => NativeSetlistService.ProfilePath(user, "CUSA02084", "../1000"), "player path traversal rejected");

        var gameRoot = Path.Combine(root, "setlist-catalog"); var baseRoot = Path.Combine(gameRoot, "CUSA02084"); var patchRoot = baseRoot + "-patch";
        var original = Song(5045, "Stock song"); var tutorial = Song(5200, " "); tutorial[912] = 1;
        Archive(baseRoot, 9, [original, tutorial]);
        Archive(patchRoot, 10, [Song(5045, "Updated stock song"), Song(9999, "Uninstalled DLC")]);
        var songs = SetlistSongCatalog.Load(new("CUSA02084", gameRoot, false, "2.21", 0), Path.Combine(root, "no-addons"), default);
        Check(songs.Count == 1 && songs[0].Id == 5045 && songs[0].Name == "Updated stock song", "catalog reads v9/v10, applies stock metadata updates, excludes tutorials and uninstalled DLC");
        Console.WriteLine("Native setlists passed (signed envelopes, Unicode/order/shuffle, exact preservation, backups/undo, stale/live guards, v9/v10 catalog and uninstalled-DLC exclusion).");
    }
    private static byte[] Song(int id, string name)
    {
        var bytes = new byte[1208]; using var s = new MemoryStream(bytes); using var w = new BinaryWriter(s);
        w.Write(11); w.Write(id); s.Position = 36; w.Write(Encoding.UTF8.GetBytes(name)); s.Position = 292; w.Write(Encoding.UTF8.GetBytes("Artist")); s.Position = 880; w.Write(120000f); return bytes;
    }
    private static void Archive(string folder, int version, byte[][] songs)
    {
        Directory.CreateDirectory(folder); var archive = version == 9 ? "main_ps4_0.ark" : "patch_main_ps4_0.ark";
        File.WriteAllBytes(Path.Combine(folder, archive), songs.SelectMany(s => s).ToArray());
        using var stream = File.Create(Path.Combine(folder, "main_ps4.hdr")); using var w = new BinaryWriter(stream);
        void Text(string text) { var b = Encoding.UTF8.GetBytes(text); w.Write(b.Length); w.Write(b); }
        w.Write(version); w.Write(new byte[20]); w.Write(1); w.Write(1); w.Write((uint)songs.Sum(s => s.Length)); w.Write(1); Text(archive);
        if (version == 9) w.Write(0);
        w.Write(0); w.Write(songs.Length); long offset = 0;
        for (var i = 0; i < songs.Length; i++) { w.Write(offset); Text($"ps4/songs/test{i}/test{i}.songdta_ps4"); w.Write(0); w.Write((uint)songs[i].Length); if (version == 9) w.Write(0); offset += songs[i].Length; }
        w.Write(songs.Length); foreach (var _ in songs) w.Write(0);
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static void Reject(Action action, string message)
    {
        try { action(); } catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException) { return; }
        throw new Exception(message);
    }
}

