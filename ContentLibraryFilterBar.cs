using System.Windows;
using System.Windows.Controls;
using RB4ShadPS4Installer.Models;

namespace RB4ShadPS4Installer;

public sealed class ContentLibraryFilterBar : UserControl
{
    private readonly ComboBox _collections = new() { MinWidth = 160, MaxWidth = 260, Margin = new Thickness(0, 0, 8, 8) };
    private readonly ComboBox _sources = new() { MinWidth = 150, Margin = new Thickness(0, 0, 8, 8) };
    private readonly ComboBox _states = new() { MinWidth = 120, Margin = new Thickness(0, 0, 0, 8) };
    public event EventHandler? FilterChanged;
    public ContentLibraryFilterBar()
    {
        _collections.ItemsSource = new[] { "All collections", "Uncollected" };
        _sources.ItemsSource = new[] { "All sources", "Community custom", "Official DLC · label", "Unknown source" };
        _states.ItemsSource = new[] { "All states", "Enabled", "Disabled" };
        _collections.SelectedIndex = _sources.SelectedIndex = _states.SelectedIndex = 0;
        var panel = new WrapPanel(); panel.Children.Add(_collections); panel.Children.Add(_sources); panel.Children.Add(_states);
        Content = panel;
        _collections.SelectionChanged += Changed; _sources.SelectionChanged += Changed; _states.SelectionChanged += Changed;
    }
    public void Refresh(IEnumerable<InstalledContentItem> items)
    {
        var selected = _collections.SelectedIndex >= 2 ? _collections.SelectedItem as string : null;
        var index = _collections.SelectedIndex;
        var names = items.SelectMany(i => i.Collections ?? []).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(n => n).ToArray();
        _collections.ItemsSource = new[] { "All collections", "Uncollected" }.Concat(names).ToArray();
        _collections.SelectedIndex = selected is null ? Math.Max(0, index) : Array.FindIndex(names, n => n.Equals(selected, StringComparison.CurrentCultureIgnoreCase)) + 2;
        if (selected is not null && !names.Contains(selected, StringComparer.CurrentCultureIgnoreCase)) _collections.SelectedIndex = 0;
    }
    public bool Matches(InstalledContentItem item) =>
        (_collections.SelectedIndex <= 0 || (_collections.SelectedIndex == 1 ? item.Collections is not { Count: > 0 } :
            item.Collections?.Contains((string)_collections.SelectedItem, StringComparer.CurrentCultureIgnoreCase) == true)) &&
        (_sources.SelectedIndex <= 0 || item.EffectiveSource == (_sources.SelectedIndex switch
        { 1 => ContentSourceKind.CommunityCustom, 2 => ContentSourceKind.OfficialDlc, _ => ContentSourceKind.Unknown })) &&
        (_states.SelectedIndex <= 0 || item.IsEnabled == (_states.SelectedIndex == 1));
    private void Changed(object sender, SelectionChangedEventArgs e) => FilterChanged?.Invoke(this, EventArgs.Empty);
}
