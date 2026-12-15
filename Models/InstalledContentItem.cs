namespace RB4ShadPS4Installer.Models;

public sealed record InstalledContentItem(
    string Name,
    string ContentId,
    string Folder,
    string? Version,
    bool IsEnabled = true,
    IReadOnlyList<string>? Collections = null,
    ContentSourceKind? Source = null,
    IReadOnlyList<ContentImportRecord>? ImportHistory = null,
    bool IsLinked = false,
    bool IsAvailable = true,
    [property: System.Text.Json.Serialization.JsonIgnore] ContentSongDetails? SongDetails = null)
{
    private bool HasCustomTitle =>
        Name.StartsWith("Custom:", StringComparison.OrdinalIgnoreCase) ||
        Name.StartsWith("Custom Pack", StringComparison.OrdinalIgnoreCase);
    public ContentSourceKind EffectiveSource => Source ?? (HasCustomTitle ? ContentSourceKind.CommunityCustom : ContentSourceKind.Unknown);
    public bool IsCustomSong => EffectiveSource == ContentSourceKind.CommunityCustom;
    public string SourceLabel => EffectiveSource switch
    {
        ContentSourceKind.CommunityCustom => Source is null ? "Community custom · package title" : "Community custom · your label",
        ContentSourceKind.OfficialDlc => "Official DLC · your label",
        _ => "Unknown source"
    };
    public string CollectionLabel => Collections is { Count: > 0 } ? string.Join(" · ", Collections) : "Uncollected";
    public string OrganisationDetails => SourceLabel + "  •  " + CollectionLabel + (IsLinked ? "  •  Linked folder" : "") + (!IsAvailable ? "  •  Source unavailable" : "");
    public string StorageStatus => (IsEnabled ? "Enabled" : "Disabled") + (IsLinked ? (IsAvailable ? " · Linked folder available" : " · Linked source unavailable") : " · Installed copy");
    public string ProfileKey => IsLinked ? "link:" + ContentId : Path.GetFileName(Folder);
    public string Kind => (IsCustomSong ? "Custom song / pack" : EffectiveSource == ContentSourceKind.OfficialDlc ? "Official DLC · label" : "DLC / unclassified") + (IsEnabled ? string.Empty : " • Disabled");

    public string Details => (string.IsNullOrWhiteSpace(Version)
        ? ContentId
        : $"{ContentId}  •  Version {Version}") + (IsEnabled ? string.Empty : "  •  Not loaded by shadPS4");
}
