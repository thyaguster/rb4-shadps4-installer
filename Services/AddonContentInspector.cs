using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer.Services;

internal static class AddonContentInspector
{
    public static AddonQueueItem Inspect(
        string source,
        string expectedTitleId,
        IReadOnlyList<InstalledContentItem> installed)
    {
        var normalized = PathUtility.Normalize(source);
        var displayName = Path.GetFileName(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (Directory.Exists(normalized))
        {
            AddonMetadata? metadata = null;
            try
            {
                metadata = AddonMetadataService.ReadExtracted(normalized);
                AddonMetadataService.Validate(metadata, expectedTitleId);
                return new(normalized, string.IsNullOrWhiteSpace(metadata.Name) ? displayName : metadata.Name,
                    metadata.ContentId, IsInstalled(metadata.ContentId, installed), true, DetectedRegion: metadata.TitleId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new(normalized, displayName, metadata?.ContentId, false, false,
                    WrongRegion: metadata is not null && !metadata.TitleId.Equals(expectedTitleId, StringComparison.OrdinalIgnoreCase),
                    DetectedRegion: metadata?.TitleId, ValidationError: ex.Message);
            }
        }
        if (!PackageExtractor.IsPackage(normalized))
            return new(normalized, displayName, null, false, false,
                ValidationError: "Choose an RB4 .pkg or an extracted add-on folder. Loose charts need conversion first.");

        var packageName = Path.GetFileNameWithoutExtension(normalized);
        var detectedPkgRegion = DetectRegionFromName(packageName);
        var wrongPkgRegion = !string.IsNullOrWhiteSpace(detectedPkgRegion) &&
                             !detectedPkgRegion.Equals(expectedTitleId, StringComparison.OrdinalIgnoreCase);
        var matched = installed
            .OrderByDescending(item => item.ContentId.Length)
            .FirstOrDefault(item => ContainsIdentity(packageName, item));
        return new AddonQueueItem(normalized, displayName, matched?.ContentId, matched is not null, MetadataVerified: false,
            WrongRegion: wrongPkgRegion, DetectedRegion: detectedPkgRegion);
    }

    private static string? DetectRegionFromName(string name)
    {
        if (name.Contains("CUSA02084", StringComparison.OrdinalIgnoreCase)) return "CUSA02084";
        if (name.Contains("CUSA02901", StringComparison.OrdinalIgnoreCase)) return "CUSA02901";
        return null;
    }

    private static bool IsInstalled(string contentId, IReadOnlyList<InstalledContentItem> installed) =>
        installed.Any(item => IdentityEquals(contentId, item.ContentId) ||
                              IdentityEquals(contentId, Path.GetFileName(item.Folder)));

    private static bool ContainsIdentity(string packageName, InstalledContentItem item) =>
        ContainsUseful(packageName, item.ContentId) || ContainsUseful(packageName, Path.GetFileName(item.Folder));

    private static bool ContainsUseful(string text, string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity) || identity.Length < 8) return false;
        return text.Contains(identity, StringComparison.OrdinalIgnoreCase) ||
               NormalizeIdentity(text).Contains(NormalizeIdentity(identity), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IdentityEquals(string left, string right) =>
        string.Equals(NormalizeIdentity(left), NormalizeIdentity(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeIdentity(string value) =>
        new(value.Where(char.IsLetterOrDigit).ToArray());
}
