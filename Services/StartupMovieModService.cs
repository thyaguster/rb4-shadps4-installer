using System.Buffers.Binary;
using System.Text;
using System.Security.Cryptography;

namespace RB4ShadPS4Installer.Services;

// Limited format reader, independently implemented from the ARK v10 layout documented
// by maxton/GameArchives. Bink container fields: wiki.multimedia.cx/Bink_Container.
internal static class StartupMovieModService
{
    private const string MoviePath = "ps4/ui/startup/mnemonix.bk2";
    internal sealed record ArchiveAssetLocation(string Archive, long Offset, int Size);

    internal static ArchiveAssetLocation LocateMovie(byte[] header) => LocateAsset(header, MoviePath);

    internal static int InspectIndexVersion(byte[] header) => BinaryPrimitives.ReadInt32LittleEndian(DecodeIndex(header));

    internal static byte[] DecodeIndex(byte[] header)
    {
        if (header.Length < 64 || header.Length > 32 * 1024 * 1024)
            throw new InvalidDataException("The archive index has an unsupported size.");
        byte[] decoded;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) is >= 1 and <= 10) decoded = header;
        else
        {
            decoded = new byte[header.Length - 4];
            long state = BinaryPrimitives.ReadInt32LittleEndian(header);
            for (var i = 0; i < decoded.Length; i++)
            {
                state = state * 16807 % 2147483647;
                if (state <= 0) state += 2147483647;
                decoded[i] = (byte)(header[i + 4] ^ (byte)state);
            }
            if (BinaryPrimitives.ReadInt32LittleEndian(decoded) < 0)
                for (var i = 0; i < decoded.Length; i++) decoded[i] ^= 255;
        }
        return decoded;
    }

    internal static ArchiveAssetLocation LocateAsset(byte[] header, string assetPath, int maxAssetBytes = 32 * 1024 * 1024)
        => LocateAssets(header, path => path.Equals(assetPath, StringComparison.Ordinal), maxAssetBytes: maxAssetBytes).GetValueOrDefault(assetPath)
            ?? throw new InvalidDataException($"The required asset was not found in this index: {assetPath}");

    internal static IReadOnlyDictionary<string, ArchiveAssetLocation> LocateAssets(byte[] header, Func<string, bool> include, bool allowVersion9 = false, int maxAssetBytes = 32 * 1024 * 1024)
    {
        using var reader = new BinaryReader(new MemoryStream(DecodeIndex(header)), Encoding.UTF8);
        var version = reader.ReadInt32();
        if (version != 10 && !(allowVersion9 && version == 9))
            throw new InvalidDataException("These experimental asset recipes currently support ARK v10 indexes only. No files were changed.");
        Skip(reader, 20);
        var archiveCount = Count(reader, 1024);
        if (archiveCount == 0 || reader.ReadInt32() != archiveCount) throw new InvalidDataException("Invalid archive count.");
        var sizes = Enumerable.Range(0, archiveCount).Select(_ => (long)reader.ReadUInt32()).ToArray();
        if (reader.ReadInt32() != archiveCount) throw new InvalidDataException("Invalid archive path count.");
        var names = Enumerable.Range(0, archiveCount).Select(_ => ReadString(reader)).ToArray();
        if (version == 9) Skip(reader, (long)Count(reader, 100000) * 4);
        for (var group = Count(reader, 1024); group > 0; group--)
            for (var item = Count(reader, 100000); item > 0; item--) _ = ReadString(reader);
        var fileCount = Count(reader, 500000);
        var result = new Dictionary<string, ArchiveAssetLocation>(StringComparer.Ordinal);
        for (var i = 0; i < fileCount; i++)
        {
            var offset = reader.ReadInt64();
            var path = ReadString(reader);
            _ = reader.ReadInt32();
            var size = reader.ReadUInt32();
            if (version == 9) _ = reader.ReadUInt32();
            if (!include(path)) continue;
            var index = 0;
            while (index < sizes.Length && offset >= sizes[index]) offset -= sizes[index++];
            if (index == sizes.Length || offset < 0 || size < 1 || size > maxAssetBytes || offset + size > sizes[index])
                throw new InvalidDataException("Invalid asset archive range.");
            var name = names[index];
            if (!name.StartsWith("main_ps4_", StringComparison.Ordinal) && !name.StartsWith("patch_main_ps4_", StringComparison.Ordinal) ||
                Path.GetFileName(name) != name || name.Contains('/') || name.Contains('\\') || name.Contains(':') || !name.EndsWith(".ark", StringComparison.Ordinal))
                throw new InvalidDataException("Unsupported archive filename.");
            result[path] = new(name, offset, (int)size); // Later patch entries take precedence.
        }
        if (reader.ReadInt32() != fileCount) throw new InvalidDataException("Invalid archive file-table trailer.");
        Skip(reader, (long)fileCount * 4);
        return result;
    }

    internal static byte[] ShortenMovie(byte[] movie)
    {
        // Restrict the experiment to the Bink 2 revision/layout verified on RB4.
        if (movie.Length < 68 || !movie.AsSpan(0, 4).SequenceEqual("KB2j"u8))
            throw new InvalidDataException("Unsupported startup movie format; expected Bink 2 revision j.");
        uint Field(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(movie.AsSpan(offset, 4));
        var frames = Field(8);
        var fps = Field(28);
        var divisor = Field(32);
        if (frames <= 1) throw new InvalidDataException("This startup movie is already shortened.");
        if (frames > 100000 || Field(16) != frames || Field(4) != movie.Length - 8 ||
            Field(20) != 1920 || Field(24) != 1080 || fps != 60000 || divisor != 1001 || Field(40) != 1)
            throw new InvalidDataException("Unrecognized startup movie layout; no patch was generated.");
        // Revision j has a four-byte revision field before the audio tables.
        const int table = 60;
        var first = Field(table) & ~1u;
        var end = Field(table + 4) & ~1u;
        if ((Field(table) & 1) == 0 || first < table + ((long)frames + 1) * 4 || end <= first ||
            end > movie.Length || Field(12) < end - first)
            throw new InvalidDataException("Invalid first-frame boundaries.");
        var shortened = movie[..(int)end];
        BinaryPrimitives.WriteUInt32LittleEndian(shortened.AsSpan(4, 4), end - 8);
        BinaryPrimitives.WriteUInt32LittleEndian(shortened.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(shortened.AsSpan(16, 4), 1);
        return shortened;
    }

    internal static (string Path, string OriginalHash) GenerateArchive(string gameDirectory, string workingDirectory, byte[] header,
        Func<string, string>? originalPath = null)
    {
        var location = LocateMovie(header);
        var source = originalPath?.Invoke(location.Archive) ?? Path.Combine(gameDirectory, location.Archive);
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked archives are not supported.");
        Directory.CreateDirectory(workingDirectory);
        var destination = Path.Combine(workingDirectory, location.Archive);
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) input.CopyTo(output);
        using var stream = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var originalHash = Convert.ToHexString(SHA256.HashData(stream));
        if (location.Offset + location.Size > stream.Length) throw new InvalidDataException("The startup movie extends beyond its archive.");
        stream.Position = location.Offset;
        var movie = new byte[location.Size];
        stream.ReadExactly(movie);
        var shortened = ShortenMovie(movie);
        // Keep archive offsets and lengths intact; only the movie's container header changes.
        stream.Position = location.Offset;
        stream.Write(shortened.AsSpan(0, 20));
        return (destination, originalHash);
    }

    private static int Count(BinaryReader reader, int limit)
    {
        var count = reader.ReadInt32();
        return count >= 0 && count <= limit ? count : throw new InvalidDataException("Invalid archive table length.");
    }
    private static string ReadString(BinaryReader reader)
    {
        var length = Count(reader, 4096);
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return new UTF8Encoding(false, true).GetString(bytes);
    }
    private static void Skip(BinaryReader reader, long count)
    {
        if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position) throw new EndOfStreamException();
        reader.BaseStream.Position += count;
    }
}

