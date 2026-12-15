using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

namespace RB4ShadPS4Installer;

public partial class SongImportView : UserControl
{
    private sealed record SourceRow(string Source, string Name, string Kind);
    private readonly InstalledGame _game;
    private readonly string _user;
    private readonly string _addons;
    private readonly List<SourceRow> _sources = [];
    private CancellationTokenSource? _cancellation;
    private int _warnings;
    public bool Imported { get; private set; }
    internal SongImportView(InstalledGame game, string user, string? addonDirectory = null)
    {
        _game = game; _user = user; _addons = addonDirectory ?? ShadPs4Locator.FindAddonDirectory(user);
        InitializeComponent(); ToolPathText.Text = SongConversionService.FindTool() ?? string.Empty;
        DestinationText.Text = game.TitleId + " · " + _addons;
    }
    private void AddFiles(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null) return;
        var dialog = new OpenFileDialog { Title = "Choose song packages or charts", Multiselect = true,
            Filter = "Song packages and charts|*.pkg;*.sng;*.chart;*.mid;*rb3con|All files|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) AddSources(dialog.FileNames);
    }
    private void AddFolder(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null) return;
        var dialog = new OpenFolderDialog { Title = "Choose a Clone Hero song folder" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) AddSources([dialog.FolderName]);
    }
    private void AddSources(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                var source = SongConversionService.NormalizeSource(path);
                if (_sources.Any(r => r.Source.Equals(source, StringComparison.OrdinalIgnoreCase))) continue;
                _sources.Add(new(source, Path.GetFileName(source.TrimEnd('\\', '/')),
                    PackageExtractor.IsPackage(source) ? "RB4 PKG · direct install" : SongConversionService.IsCon(source) ? "RB3 CON · conversion" : "Clone Hero · conversion"));
            }
            catch (Exception ex) { StatusText.Text = ex.Message; }
        }
        SourcesList.ItemsSource = _sources.ToArray();
    }
    private void DragSources(object sender, DragEventArgs e) { e.Effects = _cancellation is null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    private void DropSources(object sender, DragEventArgs e) { if (_cancellation is null && e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddSources(paths); }
    private void RemoveSelected(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null) return;
        foreach (var row in SourcesList.SelectedItems.Cast<SourceRow>().ToArray()) _sources.Remove(row);
        SourcesList.ItemsSource = _sources.ToArray();
    }
    private void BrowseTool(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null) return;
        var dialog = new OpenFileDialog { Title = "Choose ForgeTool.exe", Filter = "ForgeTool|ForgeTool.exe" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ToolPathText.Text = dialog.FileName;
    }
    private IProgress<string> Progress() => new Progress<string>(message =>
    {
        StatusText.Text = message;
        if (message.Contains("Warning:", StringComparison.OrdinalIgnoreCase)) _warnings++;
        if (LogText.Text.Length > 24000) LogText.Text = LogText.Text[^12000..];
        LogText.AppendText(message + Environment.NewLine); LogText.ScrollToEnd();
    });
    private void Busy(bool busy)
    {
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ImportButton.IsEnabled = !busy; ReplaceCheck.IsEnabled = !busy;
        CloseButton.Content = busy ? "Cancel" : "Close";
    }
    private async void DownloadTool(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null) return;
        _cancellation = new(); Busy(true);
        try { ToolPathText.Text = await SongConversionService.DownloadAsync(Progress(), _cancellation.Token); StatusText.Text = "Converter ready."; }
        catch (OperationCanceledException) { StatusText.Text = "Download cancelled."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _cancellation.Dispose(); _cancellation = null; Busy(false); }
    }
    private async void Import(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null) return;
        if (_sources.Count == 0) { StatusText.Text = "Add at least one song source."; return; }
        if (ShadPs4ProcessGuard.FindRunning().Count > 0) { StatusText.Text = "Close shadPS4 before importing songs."; return; }
        if (_sources.Any(s => !PackageExtractor.IsPackage(s.Source)) && !File.Exists(ToolPathText.Text))
        { StatusText.Text = "Download the supported converter or browse to ForgeTool.exe first."; return; }
        _cancellation = new(); Busy(true);
        var stage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RB4ShadPS4Installer", "song-conversions", Guid.NewGuid().ToString("N"));
        _warnings = 0; LogText.Clear();
        try
        {
            var outputs = new List<string>(); var originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var progress = Progress(); var tool = ToolPathText.Text;
            for (var i = 0; i < _sources.Count; i++)
            {
                var source = _sources[i].Source;
                var output = PackageExtractor.IsPackage(source) ? source : await SongConversionService.ConvertAsync(tool, source, Path.Combine(stage, (i + 1).ToString()), _game.TitleId, progress, _cancellation.Token);
                outputs.Add(output); originals[output] = source;
            }
            if (ShadPs4ProcessGuard.FindRunning().Count > 0) throw new InvalidOperationException("The game started during conversion. Close it and retry importing.");
            var request = new InstallRequest(InstallMode.Content, _user, _game.GameLibrary, null, null, null,
                PackageExtractor.FindBundled(), _addons, outputs, _game.TitleId, true,
                ReplaceExistingContent: ReplaceCheck.IsChecked == true, OriginalAddonSources: originals);
            var result = await new InstallerService().InstallAsync(request, new Progress<InstallProgress>(p => progress.Report(p.Message)), _cancellation.Token);
            Imported = result.InstalledContentCount > 0;
            var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RB4ShadPS4Installer", "logs", "song-import-" + Path.GetFileName(stage) + ".log");
            try { Directory.CreateDirectory(Path.GetDirectoryName(logPath)!); File.WriteAllText(logPath, LogText.Text); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { progress.Report("Could not retain the activity log: " + ex.Message); }
            // Conversion output is temporary; the importer has committed its own copies and provenance.
            try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { progress.Report("Temporary conversion files remain at " + stage); }
            StatusText.Text = $"Imported {result.InstalledContentCount} package(s); skipped {result.SkippedExistingContentCount} already installed. Restart RB4 to see them." +
                (_warnings > 0 ? $" {_warnings} conversion warning(s)—see Activity log." : "");
            if (_warnings > 0) LogExpander.IsExpanded = true;
            if (Imported) { _sources.Clear(); SourcesList.ItemsSource = _sources.ToArray(); }
        }
        catch (OperationCanceledException) { StatusText.Text = "Import cancelled; installation changes were rolled back."; }
        catch (Exception ex) { StatusText.Text = ex.Message + (Directory.Exists(stage) ? " Conversion logs: " + stage : string.Empty); }
        finally { _cancellation.Dispose(); _cancellation = null; Busy(false); }
    }
    internal event EventHandler? CloseRequested;
    internal bool TryClose()
    {
        if (_cancellation is null) return true;
        _cancellation.Cancel();
        return false;
    }
    private void CloseOrCancel(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
