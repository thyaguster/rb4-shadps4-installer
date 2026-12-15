using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

namespace RB4ShadPS4Installer;

public partial class ContentProfileManagerWindow : Window
{
    internal sealed class PackageChoice(InstalledContentItem item, bool included)
    {
        public InstalledContentItem Item { get; } = item;
        public bool Included { get; set; } = included;
    }

    private readonly string _root, _title;
    private readonly Func<string, bool>? _confirm;
    private IReadOnlyList<InstalledContentItem> _items = [];
    private string? _selected;
    private string _baselineName = "";
    private HashSet<string> _baselineKeys = new(StringComparer.OrdinalIgnoreCase);
    private string[] _unavailableKeys = [];
    private bool _loading, _busy;
    public bool Changed { get; private set; }

    internal ContentProfileManagerWindow(string root, string title, Func<string, bool>? confirm = null)
    {
        _root = root; _title = title; _confirm = confirm;
        InitializeComponent();
        Closing += OnClosing;
        try { Reload(ContentProfileService.State(_root, _title, ContentProfileService.FindAll(_root, _title)).Name); }
        catch (Exception ex) { StatusText.Text = ex.Message; IsEnabled = false; }
    }

    private PackageChoice[] Choices => PackagesList.Items.Cast<PackageChoice>().ToArray();
    private HashSet<string> DraftKeys => Choices.Where(p => p.Included).Select(p => p.Item.ProfileKey)
        .Concat(_unavailableKeys).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private bool Dirty => !_loading && (NameBox.Text != _baselineName || !_baselineKeys.SetEquals(DraftKeys));
    private bool Confirm(string message, string action) => _confirm?.Invoke(message) ??
        new ConfirmationWindow("Content profiles", message, "Installed files are retained.", action) { Owner = this }.ShowDialog() == true;
    private bool CanDiscard() => !Dirty || Confirm("Discard unsaved profile changes?", "Discard changes");

    private void Reload(string? select = null)
    {
        _items = ContentProfileService.FindAll(_root, _title);
        _loading = true;
        try
        {
            var profiles = ContentProfileService.List(_root, _title);
            ProfilesList.ItemsSource = profiles;
            ProfilesEmptyText.Visibility = profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ProfilesList.SelectedItem = profiles.FirstOrDefault(p => p.Name == select);
        }
        finally { _loading = false; }
        LoadDraft(select);
        ActiveText.Text = "Active: " + ContentProfileService.State(_root, _title, _items).Display;
    }

    private void LoadDraft(string? name)
    {
        _loading = true;
        try
        {
            _selected = name;
            var keys = (name is null ? _items.Where(i => i.IsEnabled).Select(i => i.ProfileKey) : ContentProfileService.EnabledKeys(_root, _title, name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _unavailableKeys = keys.Except(_items.Select(i => i.ProfileKey), StringComparer.OrdinalIgnoreCase).ToArray();
            NameBox.Text = _baselineName = name ?? "";
            PackagesList.ItemsSource = _items.Select(i => new PackageChoice(i, keys.Contains(i.ProfileKey))).ToArray();
            PackagesEmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _baselineKeys = keys;
            StatusText.Text = _unavailableKeys.Length > 0 ? $"{_unavailableKeys.Length} saved packages are missing. Their choices are preserved." : name is null ? "Name this selection, then save your profile." : "Edit package choices or apply this profile.";
        }
        finally { _loading = false; }
        UpdateButtons();
    }

    private void ProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var next = (ProfilesList.SelectedItem as ContentProfileSummary)?.Name;
        if (next == _selected) return;
        if (!CanDiscard())
        {
            _loading = true;
            ProfilesList.SelectedItem = ProfilesList.Items.Cast<ContentProfileSummary>().FirstOrDefault(p => p.Name == _selected);
            _loading = false; return;
        }
        try { LoadDraft(next); } catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void NewProfile(object sender, RoutedEventArgs e)
    {
        if (!CanDiscard()) return;
        _loading = true; ProfilesList.SelectedItem = null; _loading = false;
        LoadDraft(null); NameBox.Focus();
    }
    private void DraftChanged(object sender, RoutedEventArgs e) { if (!_loading && ApplyButton is not null) UpdateButtons(); }
    private void UpdateButtons()
    {
        ApplyButton.IsEnabled = _selected is not null && !Dirty;
        RenameButton.IsEnabled = _selected is not null && _baselineKeys.SetEquals(DraftKeys);
        DeleteButton.IsEnabled = _selected is not null;
        Title = "Content profiles" + (Dirty ? " - Unsaved changes" : "");
    }
    private void SaveProfile(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = NameBox.Text.Trim();
            if (ContentProfileService.List(_root, _title).Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && !p.Name.Equals(_selected, StringComparison.OrdinalIgnoreCase)) &&
                !Confirm($"Replace the saved profile “{name}”?", "Replace profile")) return;
            ContentProfileService.SaveKeys(_root, _title, name, DraftKeys);
            ContentProfileService.RememberIfCurrent(_root, _title, name);
            Changed = true; Reload(name); StatusText.Text = "Profile saved. Apply it to change what the game loads.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void RenameProfile(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        try { var name = NameBox.Text.Trim(); ContentProfileService.Rename(_root, _title, _selected, name); Changed = true; Reload(name); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void DeleteProfile(object sender, RoutedEventArgs e)
    {
        if (_selected is null || !Confirm($"Delete “{_selected}” and discard any unsaved edits? Only the profile definition is removed.", "Delete profile")) return;
        try { ContentProfileService.Delete(_root, _title, _selected); Changed = true; Reload(); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private async void ApplyProfile(object sender, RoutedEventArgs e)
    {
        if (_selected is null || Dirty || !Confirm($"Apply “{_selected}”? Packages outside this profile will be disabled.", "Apply profile")) return;
        var name = _selected;
        _busy = true; IsEnabled = false;
        try { var count = await Task.Run(() => ContentProfileService.Apply(_root, _title, name)); Changed = true; Reload(name); StatusText.Text = $"Applied “{name}”; {count} packages changed. Ready for the next launch."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _busy = false; IsEnabled = true; }
    }
    private void OnClosing(object? sender, CancelEventArgs e) { if (_busy || !CanDiscard()) e.Cancel = true; }
    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
