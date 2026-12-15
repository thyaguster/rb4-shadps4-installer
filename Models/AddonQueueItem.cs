using System.ComponentModel;

namespace RB4ShadPS4Installer.Models;

public sealed class AddonQueueItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public AddonQueueItem(
        string Source,
        string DisplayName,
        string? DetectedContentId,
        bool IsInstalled,
        bool MetadataVerified,
        bool WrongRegion = false,
        string? DetectedRegion = null,
        string? ValidationError = null)
    {
        this.Source = Source;
        this.DisplayName = DisplayName;
        this.DetectedContentId = DetectedContentId;
        this.IsInstalled = IsInstalled;
        this.MetadataVerified = MetadataVerified;
        this.WrongRegion = WrongRegion;
        this.DetectedRegion = DetectedRegion;
        this.ValidationError = ValidationError;
        _isSelected = CanSelect;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Source { get; }
    public string DisplayName { get; }
    public string? DetectedContentId { get; }
    public bool IsInstalled { get; }
    public bool MetadataVerified { get; }
    public bool WrongRegion { get; }
    public string? DetectedRegion { get; }

    public string? ValidationError { get; }
    public bool CanSelect => !WrongRegion && ValidationError is null;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            var next = CanSelect && value;
            if (_isSelected == next) return;
            _isSelected = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public string Details => ValidationError is not null ? ValidationError : WrongRegion
        ? $"Targets {DetectedRegion ?? "another region"} — automatically unchecked and skipped"
        : IsInstalled
            ? $"Already installed{FormatContentId()}"
            : MetadataVerified
                ? $"Ready to install{FormatContentId()}"
                : "Content ID will be verified after PKG extraction";

    public string Status => ValidationError is not null && !WrongRegion ? "UNSUPPORTED" : WrongRegion
        ? $"WRONG REGION ({DetectedRegion})"
        : IsInstalled
            ? "INSTALLED"
            : MetadataVerified
                ? "READY"
                : "PKG";

    public string StatusColor => !CanSelect
        ? "#FF6B81"
        : IsInstalled
            ? "#43D17A"
            : MetadataVerified
                ? "#73A7FF"
                : "#73A7FF";

    private string FormatContentId() => string.IsNullOrWhiteSpace(DetectedContentId)
        ? string.Empty
        : "  •  " + DetectedContentId;
}
