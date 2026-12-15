using System.ComponentModel;
using System.Globalization;

namespace RB4ShadPS4Installer.Models;

public sealed record SongSetlistMembership(string Name, string Player)
{
    public string Display => Name + " (player " + Player + ")";
}
public sealed record InstalledSongInfo(int Id, string Name, string Artist, float DurationMs,
    IReadOnlyList<SongSetlistMembership> Setlists, bool MembershipComplete) : INotifyPropertyChanged
{
    private bool _selected;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSelected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Duration => TimeSpan.FromMilliseconds(DurationMs).ToString(DurationMs >= 3600000 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
    public string PlaylistLabel => Setlists.Count > 0 ? "Setlists: " + string.Join(" · ", Setlists.Select(s => s.Display)) + (MembershipComplete ? "" : " · some profiles unreadable")
        : MembershipComplete ? "Not in a saved setlist" : "Setlist information incomplete";
    public string IdentityLabel => "Song ID " + Id.ToString(CultureInfo.InvariantCulture);
    public bool Matches(string query) => new[] { Name, Artist, Id.ToString(CultureInfo.InvariantCulture) }
        .Concat(Setlists.SelectMany(s => new[] { s.Name, s.Player })).Any(s => s.Contains(query, StringComparison.CurrentCultureIgnoreCase));
}
public sealed class ContentSongDetails(IReadOnlyList<InstalledSongInfo> songs, IReadOnlyList<string> issues, string? emptyLabel = null) : INotifyPropertyChanged
{
    public IReadOnlyList<InstalledSongInfo> Songs { get; } = songs;
    public IReadOnlyList<string> Issues { get; } = issues;
    public string IssueText => string.Join("\n", Issues.Take(5)) + (Issues.Count > 5 ? $"\n…and {Issues.Count - 5} more issues" : "");
    public bool HasIssues => Issues.Count > 0;
    private bool _expanded;
    private IReadOnlyList<InstalledSongInfo> _visible = songs;
    public IReadOnlyList<InstalledSongInfo> VisibleSongs => _visible;
    public string Summary => (Songs.Count == 0 ? emptyLabel ?? "No song metadata found" :
        _visible.Count != Songs.Count ? $"{_visible.Count} of {Songs.Count} songs" : $"{Songs.Count} {(Songs.Count == 1 ? "song" : "songs")}") + (HasIssues ? " · metadata issues" : "");
    public bool IsExpanded { get => _expanded; set { if (_expanded == value) return; _expanded = value; Changed(nameof(IsExpanded)); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
    public void ApplySearch(string query)
    {
        var matches = string.IsNullOrWhiteSpace(query) ? [] : Songs.Where(s => s.Matches(query)).ToArray();
        _visible = matches.Length > 0 ? matches : Songs;
        if (matches.Length > 0) IsExpanded = true;
        Changed(nameof(VisibleSongs)); Changed(nameof(Summary));
    }
}
