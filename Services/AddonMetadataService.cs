using System.Text.RegularExpressions;

namespace RB4ShadPS4Installer.Services;

internal sealed record AddonMetadata(string Root, string TitleId, string ContentId, string Name, string Category);

internal static partial class AddonMetadataService
{
    public static AddonMetadata ReadPackageRoot(string source)
    {
        var values = ParamSfoReader.Read(Path.Combine(source, "sce_sys", "param.sfo"));
        string Value(string key) => values.GetValueOrDefault(key)?.Trim() ?? string.Empty;
        return new(source, Value("TITLE_ID"), Value("CONTENT_ID"), Value("TITLE"), Value("CATEGORY"));
    }
    public static AddonMetadata ReadExtracted(string source)
    {
        var files = Directory.EnumerateFiles(source, "param.sfo", SearchOption.AllDirectories)
            .Where(file => string.Equals(Path.GetFileName(Path.GetDirectoryName(file)), "sce_sys", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (files.Length == 0) throw new InvalidDataException("No sce_sys\\param.sfo was found.");
        if (files.Length > 1) throw new InvalidDataException("This folder contains several packages. Add each extracted add-on separately.");
        var values = ParamSfoReader.Read(files[0]);
        string Value(string key) => values.GetValueOrDefault(key)?.Trim() ?? string.Empty;
        return new(Directory.GetParent(Path.GetDirectoryName(files[0])!)!.FullName,
            Value("TITLE_ID"), Value("CONTENT_ID"), Value("TITLE"), Value("CATEGORY"));
    }

    public static void Validate(AddonMetadata metadata, string expectedTitleId)
    {
        if (!metadata.TitleId.Equals(expectedTitleId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Targets {metadata.TitleId}, but the selected game is {expectedTitleId}.");
        if (!metadata.Category.Equals("ac", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This is not an add-on package. Import base games and updates through the installer.");
        var match = ContentIdentity().Match(metadata.ContentId);
        if (!match.Success)
            throw new InvalidDataException("The add-on CONTENT_ID is missing or invalid.");
        if (!match.Groups[1].Value.Equals(metadata.TitleId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The add-on CONTENT_ID and TITLE_ID target different game regions.");
    }

    // Validate the identity instead of rewriting it into an unrelated folder name.
    [GeneratedRegex(@"\A[A-Z]{2}[0-9]{4}-(CUSA[0-9]{5})_[0-9]{2}-[A-Z0-9_]{1,16}\z", RegexOptions.IgnoreCase)]
    private static partial Regex ContentIdentity();
}
