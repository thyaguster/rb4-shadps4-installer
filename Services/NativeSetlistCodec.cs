using System.Buffers.Binary;
using System.Text;

namespace RB4ShadPS4Installer.Services;

internal sealed record NativeSetlist(string Name, float DurationMs, int[] SongIds, bool Shuffle, byte[] Identity)
{
    public string Summary => $"{SongIds.Length} {(SongIds.Length == 1 ? "song" : "songs")}" + (Shuffle ? " · Shuffle" : "");
}
internal sealed record NativeSetlistDocument(byte[] Header, byte[] Prefix, byte[] Suffix, NativeSetlist[] Setlists, byte[] TrailingBytes);

// Independently authored bounded editor. Format observations checked against davesave and
// the user's before/after saves. Only the setlist collection is reserialized.
internal static class NativeSetlistCodec
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static byte[] Transform(ReadOnlySpan<byte> bytes, int seed)
    {
        var result = new byte[bytes.Length]; long state = seed;
        for (var i = 0; i < bytes.Length; i++)
        {
            state = state * 16807 % 2147483647;
            if (state <= 0) state += 2147483647;
            result[i] = (byte)(bytes[i] ^ (byte)state ^ (seed < 0 ? 255 : 0));
        }
        return result;
    }
    public static NativeSetlistDocument Read(byte[] raw)
    {
        if (raw.Length is < 128 or > 32 * 1024 * 1024 || raw[0] != 0x7a || BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(1)) != 0 || raw[^1] != 0x7b)
            throw new InvalidDataException("Unsupported RB4 save envelope.");
        var decoded = Transform(raw.AsSpan(9, raw.Length - 10), BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(5)));
        var head = new Cursor(decoded, 0); head.Start(25); head.Start(28);
        var matches = new List<NativeSetlistDocument>();
        for (var at = 10; at < decoded.Length - 100; at++)
        {
            if (decoded[at] != 0x7a || BinaryPrimitives.ReadInt32LittleEndian(decoded.AsSpan(at + 1)) != 0) continue;
            try
            {
                var reader = new Cursor(decoded, at); reader.Start(0);
                var count = reader.Count(32); var lists = new NativeSetlist[count];
                for (var i = 0; i < count; i++)
                {
                    reader.Start(3); var name = reader.String(128); var duration = reader.Float();
                    var songs = Enumerable.Range(0, reader.Count(100)).Select(_ => reader.Int()).ToArray();
                    var shuffle = reader.Boolean(); if (reader.Int() != 1) throw new InvalidDataException();
                    var identity = reader.Bytes(16); reader.End();
                    var item = new NativeSetlist(name, duration, songs, shuffle, identity); Validate(item); lists[i] = item;
                }
                reader.End(); var end = reader.Position;
                ValidateTail(reader);
                var bodyEnd = reader.Position;
                if (bodyEnd + 9 >= raw.Length || raw[bodyEnd + 9] != 0x7b) throw new InvalidDataException();
                matches.Add(new(raw[..9], decoded[..at], decoded[end..bodyEnd], lists, raw[(bodyEnd + 10)..]));
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or EndOfStreamException or OverflowException) { }
        }
        if (matches.Count != 1) throw new InvalidDataException("This profile layout is unsupported or ambiguous. No save files were changed.");
        return matches[0];
    }
    private static void ValidateTail(Cursor r)
    {
        // BTM progress, venue unlocks, Rivals crew data, track skin and entitlement IDs.
        r.Start(0); r.Skip(8); r.Start(0); r.Skip(4); r.String(); r.End(); r.End();
        r.Start(0); for (var i = r.Count(10000); i > 0; i--) r.String(); r.End();
        r.Start(6); r.Skip(24);
        for (var songs = r.Count(10000); songs > 0; songs--)
        {
            r.Int();
            for (var scores = r.Count(64); scores > 0; scores--)
            {
                r.Boolean(); r.Skip(16); r.Boolean();
                for (var text = 0; text < 4; text++) r.String();
                r.Int(); r.Boolean();
            }
        }
        r.Skip(20); r.End();
        r.Start(1); r.String(); r.Skip(4); r.Boolean(); r.Skip(1); r.Boolean(); r.Boolean(); r.End();
        r.Skip(checked(r.Count(10000) * 4)); r.End();
    }
    internal static void Validate(NativeSetlist item)
    {
        if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 32 || item.Name.Any(char.IsControl) || Utf8.GetByteCount(item.Name) > 128 ||
            item.SongIds.Length is < 1 or > 100 || item.SongIds.Any(id => id <= 0) || item.Identity.Length != 16 ||
            !float.IsFinite(item.DurationMs) || item.DurationMs < 0 || item.DurationMs > 7 * 24 * 60 * 60 * 1000f)
            throw new InvalidDataException("Setlists need a name of 1–32 characters and 1–100 valid songs.");
    }
    public static byte[] Write(NativeSetlistDocument document, IReadOnlyList<NativeSetlist> lists)
    {
        if (lists.Count > 32) throw new InvalidDataException("RB4 supports up to 32 saved setlists per player.");
        using var decoded = new MemoryStream(); decoded.Write(document.Prefix);
        using (var w = new BinaryWriter(decoded, Utf8, true))
        {
            w.Write((byte)0x7a); w.Write(0); w.Write(lists.Count);
            foreach (var list in lists)
            {
                Validate(list); var name = Utf8.GetBytes(list.Name);
                w.Write((byte)0x7a); w.Write(3); w.Write(name.Length); w.Write(name); w.Write(list.DurationMs);
                w.Write(list.SongIds.Length); foreach (var id in list.SongIds) w.Write(id);
                w.Write(list.Shuffle); w.Write(1); w.Write(list.Identity); w.Write((byte)0x7b);
            }
            w.Write((byte)0x7b); w.Write(document.Suffix);
        }
        using var output = new MemoryStream(); output.Write(document.Header);
        output.Write(Transform(decoded.ToArray(), BinaryPrimitives.ReadInt32LittleEndian(document.Header.AsSpan(5)))); output.WriteByte(0x7b); output.Write(document.TrailingBytes);
        var raw = output.ToArray(); _ = Read(raw); return raw;
    }
    private sealed class Cursor(byte[] data, int position)
    {
        public int Position { get; private set; } = position;
        public int Length => data.Length;
        public byte[] Bytes(int count) { if (count < 0 || count > data.Length - Position) throw new EndOfStreamException(); var b = data.AsSpan(Position, count).ToArray(); Position += count; return b; }
        public void Skip(int count) { if (count < 0 || count > data.Length - Position) throw new EndOfStreamException(); Position += count; }
        public int Int() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));
        public float Float() => BitConverter.Int32BitsToSingle(Int());
        public int Count(int max) { var n = Int(); if (n < 0 || n > max) throw new InvalidDataException(); return n; }
        public string String(int max = 4096) => Utf8.GetString(Bytes(Count(max)));
        public bool Boolean() { var b = Bytes(1)[0]; if (b > 1) throw new InvalidDataException(); return b == 1; }
        public void Start(int version) { if (Bytes(1)[0] != 0x7a || Int() != version) throw new InvalidDataException(); }
        public void End() { if (Bytes(1)[0] != 0x7b) throw new InvalidDataException(); }
    }
}
