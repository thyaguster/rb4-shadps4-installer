using System.Windows;
using System.Windows.Controls;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

namespace RB4ShadPS4Installer;

public partial class ContentOrganisationWindow : Window
{
    private readonly string _root;
    private readonly string _titleId;
    private readonly IReadOnlyList<InstalledContentItem> _selected;
    internal ContentOrganisationWindow(string root, string titleId, IReadOnlyList<InstalledContentItem> all, IReadOnlyList<InstalledContentItem> selected)
    {
        _root = root; _titleId = titleId; _selected = selected;
        InitializeComponent();
        MixedHint.Visibility = selected.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = selected.Count == 1 ? selected[0].Name : $"{selected.Count:N0} packages selected · collections do not enable or disable songs";
        foreach (var name in all.SelectMany(item => item.Collections ?? []).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(n => n))
        {
            var count = selected.Count(item => item.Collections?.Contains(name, StringComparer.CurrentCultureIgnoreCase) == true);
            AddCheck(name, count == 0 ? false : count == selected.Count ? true : null);
        }
        HistoryText.Text = string.Join("\n\n", selected.Select(item => item.Name + "\n" +
            (item.ImportHistory is { Count: > 0 } ? string.Join("\n", item.ImportHistory.Reverse().Select(import =>
                $"{import.ImportedAt.ToLocalTime():g} · {import.FileName}\nBatch: {import.BatchId}\n{import.SourcePath}"))
                : item.IsLinked ? "Linked in place; no package copy was imported." : "No recorded import; this package predates import tracking.")));
    }
    private void AddCheck(string name, bool? value) => CollectionChecks.Children.Add(new CheckBox
    { Content = name, Tag = name, Style = (Style)FindResource("CollectionCheckStyle"),
        IsThreeState = _selected.Count > 1, IsChecked = value, Margin = new Thickness(0, 3, 0, 3) });
    private void AddCollection(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = ContentLibraryService.CollectionName(NewCollectionText.Text);
            var existing = CollectionChecks.Children.OfType<CheckBox>().FirstOrDefault(c => name.Equals((string)c.Tag, StringComparison.CurrentCultureIgnoreCase));
            if (existing is not null) existing.IsChecked = true;
            else AddCheck(name, true);
            NewCollectionText.Clear(); StatusText.Text = string.Empty;
        }
        catch (ArgumentException ex) { StatusText.Text = ex.Message; }
    }
    private void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(NewCollectionText.Text))
            {
                ContentLibraryService.CollectionName(NewCollectionText.Text);
                AddCollection(sender, e);
            }
            ContentSourceKind? source = SourceCombo.SelectedIndex switch
            { 1 => ContentSourceKind.Unknown, 2 => ContentSourceKind.CommunityCustom, 3 => ContentSourceKind.OfficialDlc, _ => null };
            ContentLibraryService.Organise(_root, _titleId, _selected.Select(i => i.ContentId),
                CollectionChecks.Children.OfType<CheckBox>().ToDictionary(c => (string)c.Tag, c => c.IsChecked), source);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { StatusText.Text = "Could not save: " + ex.Message; }
    }
}
