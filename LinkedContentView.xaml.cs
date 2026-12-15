using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

namespace RB4ShadPS4Installer;

public partial class LinkedContentView : UserControl
{
    private readonly string _root, _title;
    private readonly string? _executable;
    public bool Changed { get; private set; }
    internal LinkedContentView(string root, string title, string? executable)
    {
        _root = root; _title = title; _executable = executable;
        InitializeComponent(); Refresh();
    }
    private void Refresh()
    {
        LinksList.ItemsSource = LinkedContentService.Find(_root, _title);
        SupportButton.Visibility = LinkedContentService.Supports(_executable) ? Visibility.Collapsed : Visibility.Visible;
        SupportButton.IsEnabled = LocalTrophySupportService.HasBundledLinkedContentCore();
        if (!SupportButton.IsEnabled)
            StatusText.Text = "Linking new folders requires a compatible shadPS4 core. This installer build does not bundle one; existing links can still be managed.";
    }
    private async void InstallSupport(object sender, RoutedEventArgs e)
    {
        if (!LocalTrophySupportService.HasBundledLinkedContentCore())
        {
            StatusText.Text = "This installer build has no compatible RB4 support core. Linked folders require a compatible emulator build.";
            return;
        }
        if (_executable is null) { StatusText.Text = "Select an emulator core in Settings first."; return; }
        var confirm = new ConfirmationWindow("RB4 support core", "Install the experimental RB4 support core?",
            "This replaces the selected emulator executable and backs up the previous version. It includes keyboard guitar, local trophies and external song folders.", "Install support") { Owner = Window.GetWindow(this) };
        if (confirm.ShowDialog() != true) return;
        await Run(() => { var backup = LocalTrophySupportService.Install(_executable, "RB4_LINKED_CONTENT_V1"); return "Support installed. Previous core: " + backup; });
    }
    private async void ChooseFolder(object sender, RoutedEventArgs e)
    {
        if (!LinkedContentService.Supports(_executable)) { StatusText.Text = "Install the RB4 support core before linking folders."; return; }
        var picker = new OpenFolderDialog { Title = "Choose an extracted add-on or a folder of extracted add-ons" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        IsEnabled = false;
        try
        {
            var candidates = await Task.Run(() => LinkedContentService.Discover(picker.FolderName, _title)
                .Select(p => { var m = AddonMetadataService.ReadPackageRoot(p); AddonMetadataService.Validate(m, _title); return m; }).ToArray());
            if (candidates.Length == 0) throw new InvalidOperationException("No extracted add-ons found. Each package needs sce_sys\\param.sfo directly inside its folder.");
            if (candidates.Length > 2500) throw new InvalidOperationException("Choose a smaller folder (up to 2,500 packages).");
            IsEnabled = true;
            var preview = string.Join("\n", candidates.Take(12).Select(m => "• " + m.Name));
            if (candidates.Length > 12) preview += $"\n…and {candidates.Length - 12} more";
            var confirm = new ConfirmationWindow("Link external songs", $"Link {candidates.Length} extracted package(s)?",
                preview + "\n\nNo files will be copied. These folders must remain available at their current location. Existing copied or linked IDs are rejected.", "Link folders") { Owner = Window.GetWindow(this) };
            if (confirm.ShowDialog() != true) return;
            IsEnabled = false;
            var count = await Task.Run(() => LinkedContentService.Add(_root, _title, candidates.Select(m => m.Root).ToArray()));
            Changed = true; Refresh(); StatusText.Text = $"Linked {count} package(s). They load on the next game launch.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { IsEnabled = true; }
    }
    private InstalledContentItem[] Selected() => LinksList.SelectedItems.Cast<InstalledContentItem>().ToArray();
    private async void EnableSelected(object sender, RoutedEventArgs e) => await SetEnabled(true);
    private async void DisableSelected(object sender, RoutedEventArgs e) => await SetEnabled(false);
    private async Task SetEnabled(bool enabled)
    {
        var items = Selected();
        if (items.Length == 0) return;
        await Run(() => { var count = ContentProfileService.SetEnabled(_root, _title, items, enabled); return $"Changed {count} link(s). Original files untouched."; });
    }
    private async void RemoveSelected(object sender, RoutedEventArgs e)
    {
        var items = Selected(); if (items.Length == 0) return;
        var confirm = new ConfirmationWindow("Remove links", $"Remove {items.Length} link(s)?", "The game will stop loading these folders. All original files remain where they are.", "Remove links") { Owner = Window.GetWindow(this) };
        if (confirm.ShowDialog() == true) await Run(() => $"Removed {LinkedContentService.Remove(_root, _title, items)} link(s). Original files untouched.");
    }
    private async Task Run(Func<string> action)
    {
        IsEnabled = false;
        try { var message = await Task.Run(action); Changed = true; Refresh(); StatusText.Text = message; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { IsEnabled = true; }
    }
    internal event EventHandler? CloseRequested;
    internal bool TryClose() => IsEnabled;
    private void CloseClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
