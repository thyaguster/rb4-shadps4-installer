using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

namespace RB4ShadPS4Installer;

public partial class LauncherWindow : Window
{
    private sealed record LibraryItemRow(
        InstalledContentItem SourceItem,
        string Name,
        string ContentId,
        string TypeLabel,
        bool IsCustom,
        string StateLabel,
        double RowOpacity,
        Brush BadgeBackground,
        Brush BadgeForeground);

    private static readonly Brush CustomBadgeBg = new SolidColorBrush(Color.FromArgb(0x26, 0xEF, 0x31, 0x5D));
    private static readonly Brush CustomBadgeFg = new SolidColorBrush(Color.FromRgb(0xFF, 0x6E, 0x8E));
    private static readonly Brush DlcBadgeBg = new SolidColorBrush(Color.FromArgb(0x26, 0x3B, 0x82, 0xF6));
    private static readonly Brush DlcBadgeFg = new SolidColorBrush(Color.FromRgb(0x7A, 0xB3, 0xFF));

    private readonly MainWindow? _ownerInstaller;
    private readonly Button[] _menuButtons;
    private readonly GamepadInputService _gamepad = new();
    private readonly DispatcherTimer _gamepadTimer;
    private int _selectedIndex;
    private LauncherEnvironment? _environment;
    private int _selectedGameIndex;
    private bool _isLaunching;
    private bool _returningToInstaller;
    private InputDeviceKind? _currentInputDevice;
    private IReadOnlyList<LibraryItemRow> _allDlcItems = [];
    private string _dlcTypeFilter = "All";
    private int _settingsRowIndex = -1;
    private ComponentUpdateReport? _latestUpdateReport;
    private bool _isUpdatingComponent;

    public LauncherWindow(MainWindow? ownerInstaller = null)
    {
        InitializeComponent();
        _ownerInstaller = ownerInstaller;
        _menuButtons =
        [
            PlayMenuButton,
            LibraryMenuButton,
            InstallerMenuButton,
            EmulatorSettingsMenuButton,
            ExitMenuButton
        ];

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        LauncherVersionText.Text = version is null ? string.Empty : $"v{version.Major}.{version.Minor}.{version.Build}";

        _gamepadTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(60), DispatcherPriority.Input, PollGamepad, Dispatcher);
        _gamepadTimer.Start();
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        ApplySavedUiScales();
        RefreshEnvironment();
        SelectMenuIndex(0);
        SetControlPromptMode(_gamepad.DetectInitialDevice());
        Activate();
        await CheckForUpdatesPassiveAsync();
    }

    private async Task CheckForUpdatesPassiveAsync()
    {
        var saved = PreferencesService.Load();
        var checkApp = saved?.AutoCheckForUpdates != false;
        var checkComponents = saved?.AutoCheckComponentUpdates != false;
        if (!checkApp && !checkComponents)
        {
            ApplyUpdateReport(await ComponentUpdateService.CheckAllAsync(
                _environment?.ShadPs4Directory,
                _environment?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory,
                CurrentGame,
                checkApp: false,
                checkComponents: false,
                CancellationToken.None));
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var report = await ComponentUpdateService.CheckAllAsync(
                _environment?.ShadPs4Directory,
                _environment?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory,
                CurrentGame,
                checkApp,
                checkComponents,
                cts.Token);
            ApplyUpdateReport(report);
        }
        catch
        {
            // Passive check: ignore offline or rate-limit errors.
        }
    }

    private void ApplyUpdateReport(ComponentUpdateReport report)
    {
        _latestUpdateReport = report;

        var availableNames = new List<string>();
        if (report.Emulator.UpdateAvailable) availableNames.Add("shadPS4");
        if (report.Rb4dx.UpdateAvailable) availableNames.Add("RB4DX");
        if (report.AppUpdate is not null) availableNames.Add($"App {report.AppUpdate.Tag}");

        if (availableNames.Count > 0)
        {
            UpdateBadgeButton.Content = $"Updates available ({string.Join(", ", availableNames)}) — Manage";
            UpdateBadgeButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateBadgeButton.Visibility = Visibility.Collapsed;
        }

        AppUpdateRowDetailText.Text = report.AppUpdate is not null
            ? $"Newer app release {report.AppUpdate.Tag} is available (open Installer & Setup to update)."
            : $"Current app v{AppUpdateService.CurrentVersion.ToString(3)} is up to date.";

        // Emulator status
        var emu = report.Emulator;
        if (emu.Channel == ManagedEmulatorChannel.None)
        {
            EmulatorUpdateDetailText.Text = emu.Error ?? "No shadPS4 directory configured.";
            UpdateEmulatorButton.IsEnabled = false;
            RollbackEmulatorButton.IsEnabled = false;
        }
        else
        {
            var installedText = emu.InstalledTag ?? "untracked build";
            var latestText = emu.LatestRelease?.Tag ?? (emu.Error is not null ? "check failed" : "not checked");
            EmulatorUpdateDetailText.Text = emu.UpdateAvailable
                ? $"Installed: {installedText}  →  Latest: {latestText} (update available)"
                : $"Installed: {installedText}  •  Latest: {latestText}";
            var emuChecked = emu.LatestRelease is not null;
            UpdateEmulatorButton.IsEnabled = !_isUpdatingComponent && emuChecked && (emu.UpdateAvailable || string.IsNullOrWhiteSpace(emu.InstalledTag));
            RollbackEmulatorButton.IsEnabled = !_isUpdatingComponent && emu.RollbackAvailable;
        }

        // RB4DX status
        var dx = report.Rb4dx;
        var game = CurrentGame;
        if (game is null)
        {
            Rb4dxUpdateDetailText.Text = "Install Rock Band 4 before managing RB4 Deluxe updates.";
            UpdateRb4dxButton.IsEnabled = false;
            RollbackRb4dxButton.IsEnabled = false;
        }
        else
        {
            var dxInstalled = !dx.DeluxeInstalled
                ? "not installed"
                : !string.IsNullOrWhiteSpace(dx.InstalledCommit)
                    ? dx.InstalledCommit
                    : dx.InstalledDate is not null
                        ? $"installed ({dx.InstalledDate.Value.ToLocalTime():MMM d, yyyy})"
                        : "installed";
            var dxLatest = dx.LatestCommit ?? (dx.Error is not null ? "check failed" : "not checked");
            Rb4dxUpdateDetailText.Text = dx.UpdateAvailable
                ? $"Installed: {dxInstalled}  →  Latest: {dxLatest} (update available)"
                : $"Installed: {dxInstalled}  •  Latest: {dxLatest}";
            var dxChecked = !string.IsNullOrWhiteSpace(dx.LatestCommit);
            UpdateRb4dxButton.IsEnabled = !_isUpdatingComponent && dxChecked && (dx.UpdateAvailable || !dx.DeluxeInstalled);
            RollbackRb4dxButton.IsEnabled = !_isUpdatingComponent && dx.RollbackAvailable;
        }
    }

    private void UpdateBadgeClicked(object sender, RoutedEventArgs e)
    {
        RefreshEnvironment();
        LoadSettingsIntoOverlay();
        ShowSettingsTab(UpdatesTabButton);
        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void ApplySavedUiScales()
    {
        var saved = PreferencesService.Load();
        var menuScale = Math.Clamp(saved?.LauncherMenuScale ?? 1.0, 0.75, 1.50);
        var iconScale = Math.Clamp(saved?.LauncherIconScale ?? 1.0, 0.75, 2.00);
        ApplyMenuScale(menuScale);
        ApplyIconScale(iconScale);
    }

    private void ApplyMenuScale(double scale)
    {
        if (MenuScaleTransform is null) return;
        MenuScaleTransform.ScaleX = scale;
        MenuScaleTransform.ScaleY = scale;
        if (SettingsOverlayBorder is not null) SettingsOverlayBorder.LayoutTransform = MenuScaleTransform;
        if (LibraryOverlayBorder is not null) LibraryOverlayBorder.LayoutTransform = MenuScaleTransform;
        if (CreditsOverlayBorder is not null) CreditsOverlayBorder.LayoutTransform = MenuScaleTransform;
    }

    private void ApplyIconScale(double scale)
    {
        if (ControlIconsScaleTransform is null) return;
        ControlIconsScaleTransform.ScaleX = scale;
        ControlIconsScaleTransform.ScaleY = scale;
    }

    private void RefreshEnvironment()
    {
        _environment = GameLaunchService.DiscoverEnvironment();
        _selectedGameIndex = 0;

        if (_environment.Games.Count > 1 && !string.IsNullOrWhiteSpace(_environment.PreferredTitleId))
        {
            var preferredIdx = _environment.Games
                .ToList()
                .FindIndex(g => g.TitleId.Equals(_environment.PreferredTitleId, StringComparison.OrdinalIgnoreCase));
            if (preferredIdx >= 0) _selectedGameIndex = preferredIdx;
        }

        UpdateGameCard();
    }

    private InstalledGame? CurrentGame =>
        _environment is not null && _environment.Games.Count > 0 && _selectedGameIndex < _environment.Games.Count
            ? _environment.Games[_selectedGameIndex]
            : null;

    private void UpdateGameCard()
    {
        var game = CurrentGame;
        var hasSilentExe = !string.IsNullOrWhiteSpace(_environment?.SilentExecutable);
        var hasSettingsExe = !string.IsNullOrWhiteSpace(_environment?.SettingsExecutable);

        SwitchRegionButton.Visibility = _environment?.Games.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        EmulatorSettingsMenuButton.IsEnabled = true;
        OpenRawShadButton.IsEnabled = hasSettingsExe;

        var shadDir = _environment?.ShadPs4Directory;
        if (!string.IsNullOrWhiteSpace(shadDir) && ManagedEmulatorProfile.IsLlysixRb4(shadDir))
            ForkSubtitleText.Text = "SHADPS4-RB4 (LLYSIX FORK)  •  LAUNCHER";
        else if (!string.IsNullOrWhiteSpace(shadDir))
            ForkSubtitleText.Text = "SHADPS4  •  LAUNCHER";
        else
            ForkSubtitleText.Text = "SHADPS4 LAUNCHER";

        if (game is null)
        {
            EditionBadge.Background = new SolidColorBrush(Color.FromRgb(0x23, 0x28, 0x36));
            EditionBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x47, 0x52, 0x6A));
            EditionBadgeText.Text = "NOT INSTALLED";
            EditionBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x9D, 0xA7, 0xB8));

            SubtitleText.Text = "No Rock Band 4 installation detected yet.";
            ActiveRegionText.Text = "No Game Found";
            CardEditionText.Text = "—";
            CardVersionText.Text = "—";
            CardAddonsText.Text = "0";
            CardPlayTimeText.Text = "—";
            CardLastPlayedText.Text = "Never";
            PlayMenuButton.IsEnabled = false;

            SetStatusBanner(
                "SETUP REQUIRED",
                "Open Installer & Setup to configure shadPS4 and install Rock Band 4.",
                BannerTone.Error);
        }
        else
        {
            var isUsa = game.TitleId.Equals("CUSA02084", StringComparison.OrdinalIgnoreCase);
            ActiveRegionText.Text = $"{game.TitleId} • {(isUsa ? "USA" : "EU")}";

            if (game.DeluxeInstalled)
            {
                EditionBadge.Background = new SolidColorBrush(Color.FromArgb(0x26, 0xEF, 0x31, 0x5D));
                EditionBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x31, 0x5D));
                EditionBadgeText.Text = "DELUXE EDITION";
                EditionBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6E, 0x8E));
                CardEditionText.Text = "Deluxe";
                SubtitleText.Text = "Rock Band 4 Deluxe is ready to take the stage.";
            }
            else
            {
                EditionBadge.Background = new SolidColorBrush(Color.FromRgb(0x23, 0x28, 0x36));
                EditionBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x47, 0x52, 0x6A));
                EditionBadgeText.Text = "STANDARD EDITION";
                EditionBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0xD8, 0xE0, 0xEE));
                CardEditionText.Text = "Standard";
                SubtitleText.Text = "Ready to take the stage.";
            }

            CardVersionText.Text = string.IsNullOrWhiteSpace(game.Version) ? "Base" : $"v{game.Version}";
            CardAddonsText.Text = game.AddonCount.ToString();

            var playTime = GameLaunchService.GetPlayTimeInfo(_environment!.UserDirectory, game.TitleId);
            CardPlayTimeText.Text = playTime.TotalPlayTime.TotalMinutes >= 1
                ? $"{(int)playTime.TotalPlayTime.TotalHours}h {playTime.TotalPlayTime.Minutes:D2}m"
                : playTime.TotalPlayTime.TotalSeconds > 0
                    ? "< 1m"
                    : "0h 00m";
            CardLastPlayedText.Text = playTime.LastPlayed is null
                ? "Never"
                : playTime.LastPlayed.Value.Date == DateTime.Today
                    ? "Today"
                    : playTime.LastPlayed.Value.ToString("MMM d, yyyy");

            if (hasSilentExe)
            {
                PlayMenuButton.IsEnabled = true;
                var health = GameLaunchService.CheckPreLaunchHealth(_environment.UserDirectory);
                if (health.WarningMessage is not null)
                {
                    SetStatusBanner("SETUP WARNING", health.WarningMessage, BannerTone.Warning);
                }
                else
                {
                    var exeName = Path.GetFileName(_environment.SilentExecutable);
                    SetStatusBanner(
                        "READY TO LAUNCH SILENTLY",
                        $"Press PLAY to boot Rock Band 4 directly via {exeName}.",
                        BannerTone.Ready);
                }
            }
            else
            {
                PlayMenuButton.IsEnabled = false;
                SetStatusBanner(
                    "SHADPS4 NOT FOUND",
                    "Rock Band 4 was found, but shadPS4 is missing. Open Installer & Setup to link or download shadPS4.",
                    BannerTone.Error);
            }
        }

        OverlayShadPathText.Text = _environment?.SilentExecutable ?? "Not found";
        OverlayUserDirText.Text = _environment?.UserDirectory ?? "Not found";
        OverlayGameDirText.Text = game is null ? "Not found" : Path.Combine(game.GameLibrary, game.TitleId);
        RefreshSaveSummary();
    }

    private void RefreshSaveSummary()
    {
        var userDir = _environment?.UserDirectory;
        if (string.IsNullOrWhiteSpace(userDir) || !Directory.Exists(userDir))
        {
            SaveDataSummaryText.Text = "No active shadPS4 user directory found yet.";
            ExportSavesButton.IsEnabled = false;
            return;
        }

        var summary = SaveDataService.InspectSaves(userDir);
        if (summary.TitleFolderCount == 0)
        {
            SaveDataSummaryText.Text = "No Rock Band 4 saves found in this profile yet.";
            ExportSavesButton.IsEnabled = false;
        }
        else
        {
            SaveDataSummaryText.Text = $"{summary.FileCount} save file(s) across {string.Join(", ", summary.TitleIds)}.";
            ExportSavesButton.IsEnabled = true;
        }
    }

    private enum BannerTone { Ready, Warning, Error }

    private void SetStatusBanner(string title, string detail, BannerTone tone)
    {
        StatusTitleText.Text = title;
        StatusDetailText.Text = detail;
        switch (tone)
        {
            case BannerTone.Error:
                StatusBanner.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x15, 0x1B));
                StatusBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0xB8, 0x3B, 0x56));
                StatusTitleText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x93));
                break;
            case BannerTone.Warning:
                StatusBanner.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x20, 0x12));
                StatusBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0xC4, 0x86, 0x2C));
                StatusTitleText.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xB8, 0x5C));
                break;
            default:
                StatusBanner.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x27, 0x1C));
                StatusBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0x31, 0x8E, 0x52));
                StatusTitleText.Foreground = new SolidColorBrush(Color.FromRgb(0x43, 0xD1, 0x7A));
                break;
        }
    }

    private void SelectMenuIndex(int index)
    {
        _selectedIndex = Math.Clamp(index, 0, _menuButtons.Length - 1);
        for (var i = 0; i < _menuButtons.Length; i++)
        {
            _menuButtons[i].Tag = i == _selectedIndex ? "Selected" : null;
        }
    }

    private void MoveSelection(int delta)
    {
        var next = _selectedIndex;
        for (var step = 0; step < _menuButtons.Length; step++)
        {
            next = (next + delta + _menuButtons.Length) % _menuButtons.Length;
            if (_menuButtons[next].IsEnabled)
            {
                SelectMenuIndex(next);
                return;
            }
        }
    }

    private void MenuButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Button btn)
        {
            var idx = Array.IndexOf(_menuButtons, btn);
            if (idx >= 0 && btn.IsEnabled) SelectMenuIndex(idx);
        }
    }

    private void WindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        SetControlPromptMode(InputDeviceKind.Keyboard);
    }

    private void WindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        SetControlPromptMode(InputDeviceKind.Keyboard);
        if (_isLaunching) return;

        if (LibraryOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                LibraryOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            return;
        }

        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            return;
        }

        if (CreditsOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CreditsOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Up:
            case Key.W:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Down:
            case Key.S:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Left:
            case Key.Right:
                if (_environment?.Games.Count > 1)
                {
                    SwitchRegionClicked(sender, e);
                    e.Handled = true;
                }
                break;
            case Key.Enter:
            case Key.Space:
                ActivateSelectedMenuButton();
                e.Handled = true;
                break;
            case Key.Escape:
                CloseLauncher();
                e.Handled = true;
                break;
        }
    }

    private void ActivateSelectedMenuButton()
    {
        var current = _menuButtons[_selectedIndex];
        if (!current.IsEnabled) return;

        if (current == PlayMenuButton) PlayClicked(current, new RoutedEventArgs());
        else if (current == LibraryMenuButton) LibraryClicked(current, new RoutedEventArgs());
        else if (current == InstallerMenuButton) InstallerClicked(current, new RoutedEventArgs());
        else if (current == EmulatorSettingsMenuButton) EmulatorSettingsClicked(current, new RoutedEventArgs());
        else if (current == ExitMenuButton) ExitClicked(current, new RoutedEventArgs());
    }

    private async void PlayClicked(object sender, RoutedEventArgs e)
    {
        if (_isLaunching) return;
        var game = CurrentGame;
        var exe = _environment?.SilentExecutable;
        if (game is null || string.IsNullOrWhiteSpace(exe))
        {
            SetStatusBanner("CANNOT LAUNCH", "Install Rock Band 4 and configure shadPS4 first.", BannerTone.Error);
            return;
        }

        _isLaunching = true;
        PlayMenuButton.IsEnabled = false;
        SetStatusBanner("LAUNCHING ROCK BAND 4...", "Starting shadPS4 silently. The launcher will return when you exit the game.", BannerTone.Ready);

        try
        {
            using var process = GameLaunchService.LaunchGameSilently(exe, game);
            Hide();
            await process.WaitForExitAsync();
        }
        catch (Exception ex)
        {
            SetStatusBanner("LAUNCH FAILED", ex.Message, BannerTone.Error);
        }
        finally
        {
            _isLaunching = false;
            Show();
            WindowState = WindowState.Maximized;
            Activate();
            RefreshEnvironment();
        }
    }

    private async void LibraryClicked(object sender, RoutedEventArgs e)
    {
        RefreshEnvironment();
        ShowLibraryTab(SongsTabButton);
        LibraryOverlay.Visibility = Visibility.Visible;
        await LoadInstalledDlcAsync();
    }

    private void LibraryTabClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button tab) ShowLibraryTab(tab);
    }

    private void ShowLibraryTab(Button activeTab)
    {
        var primary = (Style)Application.Current.FindResource("PrimaryButton");
        var secondary = (Style)Application.Current.FindResource("SecondaryButton");

        SongsTabButton.Style = activeTab == SongsTabButton ? primary : secondary;
        PathsTabButton.Style = activeTab == PathsTabButton ? primary : secondary;

        SongsLibraryPanel.Visibility = activeTab == SongsTabButton ? Visibility.Visible : Visibility.Collapsed;
        PathsLibraryPanel.Visibility = activeTab == PathsTabButton ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshEnvironmentClicked(object sender, RoutedEventArgs e)
    {
        RefreshEnvironment();
        await LoadInstalledDlcAsync();
    }

    private async Task LoadInstalledDlcAsync()
    {
        var game = CurrentGame;
        var userDir = _environment?.UserDirectory;
        if (game is null || string.IsNullOrWhiteSpace(userDir))
        {
            _allDlcItems = [];
            LauncherProfileCombo.ItemsSource = Array.Empty<ContentProfileSummary>();
            ApplyProfileButton.IsEnabled = false;
            DlcCountText.Text = "INSTALLED SONGS & DLC (0)";
            InstalledDlcListBox.ItemsSource = _allDlcItems;
            return;
        }

        DlcCountText.Text = "SCANNING INSTALLED SONGS & DLC...";
        var addonDir = ShadPs4Locator.FindAddonDirectory(userDir);
        var (items, profiles) = await Task.Run(() =>
            (ContentProfileService.FindAll(addonDir, game.TitleId),
             ContentProfileService.List(addonDir, game.TitleId)));

        _allDlcItems = items
            .Select(item => new LibraryItemRow(
                item,
                item.Name,
                item.ContentId,
                item.IsCustomSong ? "Custom" : "DLC",
                item.IsCustomSong,
                item.IsEnabled ? "Enabled" : "Disabled",
                item.IsEnabled ? 1.0 : 0.52,
                item.IsCustomSong ? CustomBadgeBg : DlcBadgeBg,
                item.IsCustomSong ? CustomBadgeFg : DlcBadgeFg))
            .ToArray();

        LauncherProfileCombo.ItemsSource = profiles;
        if (profiles.Count > 0)
        {
            LauncherProfileCombo.SelectedIndex = 0;
            ApplyProfileButton.IsEnabled = true;
            LauncherProfileStatusText.Text = $"{profiles.Count} saved profile(s) available for {game.TitleId}.";
        }
        else
        {
            ApplyProfileButton.IsEnabled = false;
            LauncherProfileStatusText.Text = "No saved profiles yet (create profiles in Installer → Content).";
        }

        ApplyDlcFilter();
    }

    private async void ToggleDlcItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LibraryItemRow row }) return;
        await ToggleDlcRowAsync(row);
    }

    private async Task ToggleDlcRowAsync(LibraryItemRow row)
    {
        var game = CurrentGame;
        var userDir = _environment?.UserDirectory;
        if (game is null || string.IsNullOrWhiteSpace(userDir)) return;

        var addonDir = ShadPs4Locator.FindAddonDirectory(userDir);
        var targetEnabled = !row.SourceItem.IsEnabled;
        try
        {
            await Task.Run(() => ContentProfileService.SetEnabled(addonDir, game.TitleId, [row.SourceItem], targetEnabled));
            LauncherProfileStatusText.Text = $"{(targetEnabled ? "Enabled" : "Disabled")} \"{row.Name}\".";
            RefreshEnvironment();
            await LoadInstalledDlcAsync();
        }
        catch (Exception ex)
        {
            LauncherProfileStatusText.Text = "Toggle failed: " + ex.Message;
        }
    }

    private async void ApplyLauncherProfileClicked(object sender, RoutedEventArgs e)
    {
        var game = CurrentGame;
        var userDir = _environment?.UserDirectory;
        if (game is null || string.IsNullOrWhiteSpace(userDir)) return;
        if (LauncherProfileCombo.SelectedItem is not ContentProfileSummary profile) return;

        var addonDir = ShadPs4Locator.FindAddonDirectory(userDir);
        ApplyProfileButton.IsEnabled = false;
        try
        {
            var moved = await Task.Run(() => ContentProfileService.Apply(addonDir, game.TitleId, profile.Name));
            LauncherProfileStatusText.Text = $"Applied \"{profile.Name}\" ({moved} item(s) switched).";
            RefreshEnvironment();
            await LoadInstalledDlcAsync();
        }
        catch (Exception ex)
        {
            LauncherProfileStatusText.Text = "Profile switch failed: " + ex.Message;
        }
        finally
        {
            ApplyProfileButton.IsEnabled = LauncherProfileCombo.Items.Count > 0;
        }
    }

    private void DlcFilterClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        _dlcTypeFilter = btn.Content?.ToString() ?? "All";

        var primary = (Style)Application.Current.FindResource("PrimaryButton");
        var secondary = (Style)Application.Current.FindResource("SecondaryButton");
        FilterAllButton.Style = btn == FilterAllButton ? primary : secondary;
        FilterCustomButton.Style = btn == FilterCustomButton ? primary : secondary;
        FilterDlcButton.Style = btn == FilterDlcButton ? primary : secondary;

        ApplyDlcFilter();
    }

    private void DlcSearchChanged(object sender, TextChangedEventArgs e)
    {
        DlcSearchPlaceholder.Visibility = string.IsNullOrEmpty(DlcSearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyDlcFilter();
    }

    private void ApplyDlcFilter()
    {
        var query = DlcSearchBox.Text.Trim();
        var filtered = _allDlcItems
            .Where(item =>
                (_dlcTypeFilter == "All" ||
                 (_dlcTypeFilter == "Custom" && item.IsCustom) ||
                 (_dlcTypeFilter == "DLC" && !item.IsCustom)) &&
                (string.IsNullOrWhiteSpace(query) ||
                 item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 item.ContentId.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        DlcCountText.Text = filtered.Length == _allDlcItems.Count
            ? $"INSTALLED SONGS & DLC ({_allDlcItems.Count})"
            : $"INSTALLED SONGS & DLC ({filtered.Length} of {_allDlcItems.Count})";
        InstalledDlcListBox.ItemsSource = filtered;
    }

    private async void ImportSavesFolderClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select a shadPS4 user, savedata, or Title ID folder"
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunSaveImportAsync(dialog.FolderName);
    }

    private async void ImportSavesZipClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select an exported Rock Band 4 saves .zip",
            Filter = "Zip archives (*.zip)|*.zip|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunSaveImportAsync(dialog.FileName);
    }

    private async Task RunSaveImportAsync(string sourcePath)
    {
        var userDir = _environment?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory;
        SetSaveFeedback("Importing saves...", isError: false);
        try
        {
            var (files, titles) = await SaveDataService.ImportSavesAsync(sourcePath, userDir);
            RefreshSaveSummary();
            SetSaveFeedback(
                $"Imported {files} file(s) for {string.Join(", ", titles)}. Any previous saves were backed up.",
                isError: false);
        }
        catch (Exception ex)
        {
            SetSaveFeedback("Import failed: " + ex.Message, isError: true);
        }
    }

    private async void ExportSavesClicked(object sender, RoutedEventArgs e)
    {
        var userDir = _environment?.UserDirectory;
        if (string.IsNullOrWhiteSpace(userDir)) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Rock Band 4 saves",
            Filter = "Zip archive (*.zip)|*.zip",
            FileName = $"rb4-saves-{DateTime.Now:yyyy-MM-dd}.zip"
        };
        if (dialog.ShowDialog(this) != true) return;

        SetSaveFeedback("Exporting saves...", isError: false);
        try
        {
            var count = await SaveDataService.ExportSavesAsync(userDir, dialog.FileName);
            SetSaveFeedback($"Exported {count} save file(s) to {Path.GetFileName(dialog.FileName)}.", isError: false);
        }
        catch (Exception ex)
        {
            SetSaveFeedback("Export failed: " + ex.Message, isError: true);
        }
    }

    private void SetSaveFeedback(string message, bool isError)
    {
        SaveDataFeedbackText.Text = message;
        SaveDataFeedbackText.Foreground = new SolidColorBrush(isError
            ? Color.FromRgb(0xFF, 0x7A, 0x93)
            : Color.FromRgb(0x43, 0xD1, 0x7A));
        SaveDataFeedbackText.Visibility = Visibility.Visible;
    }

    private void CloseOverlayClicked(object sender, RoutedEventArgs e) => LibraryOverlay.Visibility = Visibility.Collapsed;

    private void CreditsClicked(object sender, RoutedEventArgs e) => CreditsOverlay.Visibility = Visibility.Visible;

    private void CloseCreditsClicked(object sender, RoutedEventArgs e) => CreditsOverlay.Visibility = Visibility.Collapsed;

    private void OpenCreditLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
        e.Handled = true;
    }

    private void InstallerClicked(object sender, RoutedEventArgs e)
    {
        if (_ownerInstaller is not null)
        {
            _returningToInstaller = true;
            _ownerInstaller.Show();
            _ownerInstaller.Activate();
            Close();
            return;
        }

        var installer = new MainWindow();
        Application.Current.MainWindow = installer;
        installer.Show();
        Close();
    }

    private void EmulatorSettingsClicked(object sender, RoutedEventArgs e)
    {
        RefreshEnvironment();
        LoadSettingsIntoOverlay();
        ShowSettingsTab(DisplayTabButton);
        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void LoadSettingsIntoOverlay()
    {
        var userDir = _environment?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory;
        var configPath = Path.Combine(userDir, "config.json");
        var settings = ShadPs4SettingsService.Load(userDir);

        SettingsConfigPathText.Text = settings.ConfigExists
            ? $"Editing {configPath}"
            : $"No config.json found yet — saving will create {configPath}";
        SettingsSaveFeedbackText.Text = string.Empty;
        ApplySettingsToControls(settings);

        var savedPrefs = PreferencesService.Load();
        var menuPct = (int)Math.Round(Math.Clamp(savedPrefs?.LauncherMenuScale ?? 1.0, 0.75, 1.50) * 100);
        var iconPct = (int)Math.Round(Math.Clamp(savedPrefs?.LauncherIconScale ?? 1.0, 0.75, 2.00) * 100);
        MenuScaleSlider.Value = menuPct;
        MenuScaleValueText.Text = $"{menuPct}%";
        IconScaleSlider.Value = iconPct;
        IconScaleValueText.Text = $"{iconPct}%";
        AutoCheckComponentsCheck.IsChecked = savedPrefs?.AutoCheckComponentUpdates != false;
        AutoCheckAppUpdatesCheck.IsChecked = savedPrefs?.AutoCheckForUpdates != false;

        if (_latestUpdateReport is not null)
            ApplyUpdateReport(_latestUpdateReport);
        else
            ApplyUpdateReport(new ComponentUpdateReport(
                null,
                ComponentUpdateService.InspectLocalEmulator(_environment?.ShadPs4Directory),
                ComponentUpdateService.InspectLocalRb4dx(_environment?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory, CurrentGame)));
    }

    private void ApplySettingsToControls(ShadPs4Settings settings)
    {
        SelectComboByTag(FullScreenModeCombo, settings.FullScreenMode);
        SelectComboByTag(ResolutionCombo, $"{settings.WindowWidth}x{settings.WindowHeight}", fallbackIndex: 0);
        SelectComboByTag(PresentModeCombo, settings.PresentMode);
        SelectComboByTag(VblankCombo, settings.VblankFrequency.ToString(), fallbackIndex: 0);
        FsrCheck.IsChecked = settings.FsrEnabled;
        ShowFpsCheck.IsChecked = settings.ShowFpsCounter;

        VolumeSlider.Value = settings.VolumeSlider;
        VolumeValueText.Text = $"{settings.VolumeSlider}%";
        SelectComboByTag(AudioBackendCombo, settings.AudioBackend.ToString(), fallbackIndex: 0);
        NeoModeCheck.IsChecked = settings.NeoMode;
        PipelineCacheCheck.IsChecked = settings.PipelineCacheEnabled;
        DiscordRpcCheck.IsChecked = settings.DiscordRpcEnabled;

        BackgroundInputCheck.IsChecked = settings.BackgroundControllerInput;
        SelectComboByTag(CursorStateCombo, settings.CursorState.ToString(), fallbackIndex: 1);
        MidiVelocitySlider.Value = settings.MidiDrumsMinVelocity;
        MidiVelocityValueText.Text = settings.MidiDrumsMinVelocity.ToString();
        MidiPulseSlider.Value = settings.MidiDrumsPulseMs;
        MidiPulseValueText.Text = $"{settings.MidiDrumsPulseMs} ms";
    }

    private ShadPs4Settings ReadSettingsFromControls()
    {
        var resTag = GetSelectedTag(ResolutionCombo, "1280x720");
        var parts = resTag.Split('x');
        var width = parts.Length == 2 && int.TryParse(parts[0], out var w) ? w : 1280;
        var height = parts.Length == 2 && int.TryParse(parts[1], out var h) ? h : 720;

        return new ShadPs4Settings(
            ConfigExists: true,
            FullScreenMode: GetSelectedTag(FullScreenModeCombo, "Windowed"),
            WindowWidth: width,
            WindowHeight: height,
            PresentMode: GetSelectedTag(PresentModeCombo, "Mailbox"),
            VblankFrequency: int.TryParse(GetSelectedTag(VblankCombo, "60"), out var vb) ? vb : 60,
            FsrEnabled: FsrCheck.IsChecked == true,
            ShowFpsCounter: ShowFpsCheck.IsChecked == true,
            VolumeSlider: (int)VolumeSlider.Value,
            AudioBackend: int.TryParse(GetSelectedTag(AudioBackendCombo, "0"), out var ab) ? ab : 0,
            NeoMode: NeoModeCheck.IsChecked == true,
            PipelineCacheEnabled: PipelineCacheCheck.IsChecked == true,
            DiscordRpcEnabled: DiscordRpcCheck.IsChecked == true,
            BackgroundControllerInput: BackgroundInputCheck.IsChecked == true,
            CursorState: int.TryParse(GetSelectedTag(CursorStateCombo, "1"), out var cs) ? cs : 1,
            MidiDrumsMinVelocity: (int)MidiVelocitySlider.Value,
            MidiDrumsPulseMs: (int)MidiPulseSlider.Value);
    }

    private void ApplyRecommendedClicked(object sender, RoutedEventArgs e)
    {
        var recommended = ShadPs4Settings.Rb4Recommended(ReadSettingsFromControls());
        ApplySettingsToControls(recommended);
        SettingsSaveFeedbackText.Text = "RB4 Recommended preset loaded — click Save & Apply to write config.json.";
        SettingsSaveFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0x9D, 0xA7, 0xB8));
    }

    private void SettingsTabClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button tab) ShowSettingsTab(tab);
    }

    private void ShowSettingsTab(Button activeTab)
    {
        var primary = (Style)Application.Current.FindResource("PrimaryButton");
        var secondary = (Style)Application.Current.FindResource("SecondaryButton");

        DisplayTabButton.Style = activeTab == DisplayTabButton ? primary : secondary;
        AudioSystemTabButton.Style = activeTab == AudioSystemTabButton ? primary : secondary;
        InputMidiTabButton.Style = activeTab == InputMidiTabButton ? primary : secondary;
        UpdatesTabButton.Style = activeTab == UpdatesTabButton ? primary : secondary;

        DisplaySettingsPanel.Visibility = activeTab == DisplayTabButton ? Visibility.Visible : Visibility.Collapsed;
        AudioSystemSettingsPanel.Visibility = activeTab == AudioSystemTabButton ? Visibility.Visible : Visibility.Collapsed;
        InputMidiSettingsPanel.Visibility = activeTab == InputMidiTabButton ? Visibility.Visible : Visibility.Collapsed;
        UpdatesSettingsPanel.Visibility = activeTab == UpdatesTabButton ? Visibility.Visible : Visibility.Collapsed;
        HighlightSettingsRow(-1);
    }

    private void VolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeValueText is not null)
            VolumeValueText.Text = $"{(int)e.NewValue}%";
    }

    private void MidiVelocitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MidiVelocityValueText is not null)
            MidiVelocityValueText.Text = ((int)e.NewValue).ToString();
    }

    private void MidiPulseSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MidiPulseValueText is not null)
            MidiPulseValueText.Text = $"{(int)e.NewValue} ms";
    }

    private void MenuScaleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || MenuScaleValueText is null) return;
        var pct = (int)e.NewValue;
        MenuScaleValueText.Text = $"{pct}%";
        ApplyMenuScale(pct / 100.0);
    }

    private void IconScaleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || IconScaleValueText is null) return;
        var pct = (int)e.NewValue;
        IconScaleValueText.Text = $"{pct}%";
        ApplyIconScale(pct / 100.0);
    }

    private void SaveSettingsClicked(object sender, RoutedEventArgs e)
    {
        var userDir = _environment?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory;
        var settings = ReadSettingsFromControls();

        try
        {
            ShadPs4SettingsService.Save(userDir, settings);
            if (!string.IsNullOrWhiteSpace(_environment?.ShadPs4Directory))
            {
                var emulatorUserDir = Path.Combine(_environment.ShadPs4Directory, "emulator", "user");
                if (Directory.Exists(emulatorUserDir) &&
                    !Path.GetFullPath(emulatorUserDir).Equals(Path.GetFullPath(userDir), StringComparison.OrdinalIgnoreCase))
                {
                    ShadPs4SettingsService.Save(emulatorUserDir, settings);
                }
            }
            SaveUiScalePreferences();
            SettingsSaveFeedbackText.Text = "Saved to config.json!";
            SettingsSaveFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0x43, 0xD1, 0x7A));
            SettingsConfigPathText.Text = $"Editing {Path.Combine(userDir, "config.json")}";
        }
        catch (Exception ex)
        {
            SettingsSaveFeedbackText.Text = "Save failed: " + ex.Message;
            SettingsSaveFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x93));
        }
    }

    private void SaveUiScalePreferences()
    {
        var existing = PreferencesService.Load() ?? new InstallerPreferences(null, null, null, null, null, null);
        PreferencesService.Save(existing with
        {
            AutoCheckForUpdates = AutoCheckAppUpdatesCheck.IsChecked == true,
            AutoCheckComponentUpdates = AutoCheckComponentsCheck.IsChecked == true,
            LauncherMenuScale = MenuScaleSlider.Value / 100.0,
            LauncherIconScale = IconScaleSlider.Value / 100.0
        });
    }

    private async void CheckUpdatesNowClicked(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingComponent) return;
        CheckUpdatesNowButton.IsEnabled = false;
        LauncherUpdateStatusText.Text = "Checking GitHub for App, shadPS4 fork, and RB4DX updates...";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var report = await ComponentUpdateService.CheckAllAsync(
                _environment?.ShadPs4Directory,
                _environment?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory,
                CurrentGame,
                checkApp: true,
                checkComponents: true,
                cts.Token);
            ApplyUpdateReport(report);
            LauncherUpdateStatusText.Text = report.HasAnyUpdate
                ? "Updates are available above."
                : "Everything checked is up to date.";
        }
        catch (Exception ex)
        {
            LauncherUpdateStatusText.Text = "Update check failed: " + ex.Message;
        }
        finally
        {
            CheckUpdatesNowButton.IsEnabled = true;
        }
    }

    private async void UpdateEmulatorClicked(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingComponent) return;
        _isUpdatingComponent = true;
        SetUpdateActionState(busy: true, "Preparing shadPS4 update...");

        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                LauncherUpdateProgressBar.Value = p.Percent;
                LauncherUpdateStatusText.Text = p.Message;
            });
            var result = await ComponentUpdateService.UpdateEmulatorAsync(
                _environment?.ShadPs4Directory,
                _latestUpdateReport?.Emulator.LatestRelease,
                progress,
                CancellationToken.None);

            var existing = PreferencesService.Load() ?? new InstallerPreferences(null, null, null, null, null, null);
            PreferencesService.Save(existing with
            {
                ShadPs4Directory = result.Directory,
                Rb4EmulatorReleaseTag = ManagedEmulatorProfile.IsLlysixRb4(result.Directory) ? result.Version : existing.Rb4EmulatorReleaseTag
            });

            RefreshEnvironment();
            await CheckForUpdatesPassiveAsync();
            LauncherUpdateStatusText.Text = $"shadPS4 updated to {result.Version}.";
        }
        catch (Exception ex)
        {
            LauncherUpdateStatusText.Text = "shadPS4 update failed: " + ex.Message;
        }
        finally
        {
            _isUpdatingComponent = false;
            SetUpdateActionState(busy: false, null);
        }
    }

    private async void RollbackEmulatorClicked(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingComponent || string.IsNullOrWhiteSpace(_environment?.ShadPs4Directory)) return;
        _isUpdatingComponent = true;
        SetUpdateActionState(busy: true, "Rolling back shadPS4 to previous build...");

        try
        {
            var result = await Task.Run(() => ComponentUpdateService.RollbackEmulator(_environment.ShadPs4Directory, CancellationToken.None));
            RefreshEnvironment();
            await CheckForUpdatesPassiveAsync();
            LauncherUpdateStatusText.Text = $"Rolled back shadPS4 to {result.RestoredVersion}.";
        }
        catch (Exception ex)
        {
            LauncherUpdateStatusText.Text = "Rollback failed: " + ex.Message;
        }
        finally
        {
            _isUpdatingComponent = false;
            SetUpdateActionState(busy: false, null);
        }
    }

    private async void UpdateRb4dxClicked(object sender, RoutedEventArgs e)
    {
        var game = CurrentGame;
        var userDir = _environment?.UserDirectory;
        if (_isUpdatingComponent || game is null || string.IsNullOrWhiteSpace(userDir)) return;

        _isUpdatingComponent = true;
        SetUpdateActionState(busy: true, "Downloading latest RB4 Deluxe...");

        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                LauncherUpdateProgressBar.Value = p.Percent;
                LauncherUpdateStatusText.Text = p.Message;
            });
            var isLlysix = !string.IsNullOrWhiteSpace(_environment?.ShadPs4Directory) &&
                           ManagedEmulatorProfile.IsLlysixRb4(_environment.ShadPs4Directory);
            var gameDir = Path.Combine(game.GameLibrary, game.TitleId);

            await ComponentUpdateService.UpdateRb4dxAsync(
                userDir,
                gameDir,
                game.TitleId,
                isLlysix,
                _latestUpdateReport?.Rb4dx.LatestCommit,
                _latestUpdateReport?.Rb4dx.LatestDate,
                progress,
                CancellationToken.None);

            RefreshEnvironment();
            await CheckForUpdatesPassiveAsync();
            LauncherUpdateStatusText.Text = "RB4 Deluxe updated (previous files saved for rollback).";
        }
        catch (Exception ex)
        {
            LauncherUpdateStatusText.Text = "RB4DX update failed: " + ex.Message;
        }
        finally
        {
            _isUpdatingComponent = false;
            SetUpdateActionState(busy: false, null);
        }
    }

    private async void RollbackRb4dxClicked(object sender, RoutedEventArgs e)
    {
        var game = CurrentGame;
        var userDir = _environment?.UserDirectory;
        if (_isUpdatingComponent || game is null || string.IsNullOrWhiteSpace(userDir)) return;

        _isUpdatingComponent = true;
        SetUpdateActionState(busy: true, "Rolling back RB4 Deluxe...");

        try
        {
            var isLlysix = !string.IsNullOrWhiteSpace(_environment?.ShadPs4Directory) &&
                           ManagedEmulatorProfile.IsLlysixRb4(_environment.ShadPs4Directory);
            var gameDir = Path.Combine(game.GameLibrary, game.TitleId);
            var restored = await Task.Run(() => ComponentUpdateService.RollbackRb4dx(userDir, gameDir, game.TitleId, isLlysix));
            RefreshEnvironment();
            await CheckForUpdatesPassiveAsync();
            LauncherUpdateStatusText.Text = restored is null
                ? "Rolled back RB4 Deluxe to previous snapshot."
                : $"Rolled back RB4 Deluxe to {restored}.";
        }
        catch (Exception ex)
        {
            LauncherUpdateStatusText.Text = "RB4DX rollback failed: " + ex.Message;
        }
        finally
        {
            _isUpdatingComponent = false;
            SetUpdateActionState(busy: false, null);
        }
    }

    private void SetUpdateActionState(bool busy, string? statusText)
    {
        CheckUpdatesNowButton.IsEnabled = !busy;
        UpdateEmulatorButton.IsEnabled = !busy;
        RollbackEmulatorButton.IsEnabled = !busy && _latestUpdateReport?.Emulator.RollbackAvailable == true;
        UpdateRb4dxButton.IsEnabled = !busy && CurrentGame is not null;
        RollbackRb4dxButton.IsEnabled = !busy && _latestUpdateReport?.Rb4dx.RollbackAvailable == true;
        LauncherUpdateProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!busy) LauncherUpdateProgressBar.Value = 0;
        if (!string.IsNullOrWhiteSpace(statusText))
            LauncherUpdateStatusText.Text = statusText;
    }

    private void CloseSettingsClicked(object sender, RoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;

    private void OpenRawShadClicked(object sender, RoutedEventArgs e)
    {
        var exe = _environment?.SettingsExecutable;
        if (string.IsNullOrWhiteSpace(exe)) return;

        try
        {
            GameLaunchService.LaunchSettings(exe);
        }
        catch (Exception ex)
        {
            SettingsSaveFeedbackText.Text = "Could not open shadPS4: " + ex.Message;
            SettingsSaveFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x93));
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag, int fallbackIndex = 0)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = Math.Clamp(fallbackIndex, 0, Math.Max(0, combo.Items.Count - 1));
    }

    private static string GetSelectedTag(ComboBox combo, string fallback) =>
        combo.SelectedItem is ComboBoxItem item && item.Tag is not null
            ? item.Tag.ToString()!
            : fallback;

    private void SwitchRegionClicked(object sender, RoutedEventArgs e)
    {
        if (_environment is null || _environment.Games.Count <= 1) return;
        _selectedGameIndex = (_selectedGameIndex + 1) % _environment.Games.Count;
        UpdateGameCard();
    }

    private void PinShortcutClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = DesktopShortcutService.CreateFullscreenLauncherShortcut();
            ShortcutFeedbackText.Text = $"Saved shortcut to {Path.GetFileName(path)}";
            ShortcutFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0x43, 0xD1, 0x7A));
        }
        catch (Exception ex)
        {
            ShortcutFeedbackText.Text = ex.Message;
            ShortcutFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x93));
        }
    }

    private void ExitClicked(object sender, RoutedEventArgs e) => CloseLauncher();

    private void CloseLauncher()
    {
        Close();
    }

    private void PollGamepad(object? sender, EventArgs e)
    {
        if (_isLaunching || !IsActive || Visibility != Visibility.Visible)
            return;

        var action = _gamepad.PollPressed(out var deviceKind);
        if (action == GamepadAction.None) return;

        SetControlPromptMode(deviceKind);

        if (LibraryOverlay.Visibility == Visibility.Visible)
        {
            if ((action & GamepadAction.Back) != 0)
            {
                LibraryOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            if ((action & (GamepadAction.Left | GamepadAction.Right)) != 0)
            {
                ShowLibraryTab(SongsLibraryPanel.Visibility == Visibility.Visible ? PathsTabButton : SongsTabButton);
                return;
            }
            if (SongsLibraryPanel.Visibility == Visibility.Visible && InstalledDlcListBox.Items.Count > 0)
            {
                if ((action & GamepadAction.Up) != 0) MoveListSelection(-1);
                if ((action & GamepadAction.Down) != 0) MoveListSelection(1);
                if ((action & GamepadAction.Confirm) != 0 && InstalledDlcListBox.SelectedItem is LibraryItemRow selectedRow)
                    _ = ToggleDlcRowAsync(selectedRow);
            }
            return;
        }

        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            if ((action & GamepadAction.Back) != 0)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
                HighlightSettingsRow(-1);
                return;
            }
            if ((action & GamepadAction.Left) != 0) CycleSettingsTab(-1);
            if ((action & GamepadAction.Right) != 0) CycleSettingsTab(1);
            if ((action & GamepadAction.Up) != 0) MoveSettingsRow(-1);
            if ((action & GamepadAction.Down) != 0) MoveSettingsRow(1);
            if ((action & GamepadAction.Confirm) != 0) ActivateFocusedSettingsRow();
            return;
        }

        if (CreditsOverlay.Visibility == Visibility.Visible)
        {
            if ((action & GamepadAction.Back) != 0)
            {
                CreditsOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            if ((action & GamepadAction.Up) != 0) CreditsScrollViewer.ScrollToVerticalOffset(Math.Max(0, CreditsScrollViewer.VerticalOffset - 80));
            if ((action & GamepadAction.Down) != 0) CreditsScrollViewer.ScrollToVerticalOffset(CreditsScrollViewer.VerticalOffset + 80);
            return;
        }

        if ((action & GamepadAction.Up) != 0) MoveSelection(-1);
        if ((action & GamepadAction.Down) != 0) MoveSelection(1);
        if ((action & (GamepadAction.Left | GamepadAction.Right)) != 0 && _environment?.Games.Count > 1)
            SwitchRegionClicked(this, new RoutedEventArgs());
        if ((action & GamepadAction.Confirm) != 0) ActivateSelectedMenuButton();
        if ((action & GamepadAction.Back) != 0) CloseLauncher();
    }

    private void CycleSettingsTab(int delta)
    {
        Button[] tabs = [DisplayTabButton, AudioSystemTabButton, InputMidiTabButton, UpdatesTabButton];
        var current = DisplaySettingsPanel.Visibility == Visibility.Visible ? 0
            : AudioSystemSettingsPanel.Visibility == Visibility.Visible ? 1
            : InputMidiSettingsPanel.Visibility == Visibility.Visible ? 2 : 3;
        var next = (current + delta + tabs.Length) % tabs.Length;
        ShowSettingsTab(tabs[next]);
    }

    private void MoveListSelection(int delta)
    {
        var count = InstalledDlcListBox.Items.Count;
        if (count == 0) return;
        var current = InstalledDlcListBox.SelectedIndex < 0 ? 0 : InstalledDlcListBox.SelectedIndex;
        var next = Math.Clamp(current + delta, 0, count - 1);
        InstalledDlcListBox.SelectedIndex = next;
        InstalledDlcListBox.ScrollIntoView(InstalledDlcListBox.SelectedItem);
    }

    private StackPanel ActiveSettingsPanel =>
        DisplaySettingsPanel.Visibility == Visibility.Visible ? DisplaySettingsPanel
        : AudioSystemSettingsPanel.Visibility == Visibility.Visible ? AudioSystemSettingsPanel
        : InputMidiSettingsPanel.Visibility == Visibility.Visible ? InputMidiSettingsPanel
        : UpdatesSettingsPanel;

    private void MoveSettingsRow(int delta)
    {
        var rows = ActiveSettingsPanel.Children.OfType<Border>().ToList();
        if (rows.Count == 0) return;
        var next = _settingsRowIndex < 0
            ? (delta > 0 ? 0 : rows.Count - 1)
            : (_settingsRowIndex + delta + rows.Count) % rows.Count;
        HighlightSettingsRow(next);
        rows[next].BringIntoView();
    }

    private void HighlightSettingsRow(int index)
    {
        foreach (var panel in new[] { DisplaySettingsPanel, AudioSystemSettingsPanel, InputMidiSettingsPanel })
        {
            foreach (var border in panel.Children.OfType<Border>())
            {
                border.BorderBrush = Brushes.Transparent;
                border.BorderThickness = new Thickness(0);
            }
        }

        _settingsRowIndex = index;
        var rows = ActiveSettingsPanel.Children.OfType<Border>().ToList();
        if (index >= 0 && index < rows.Count)
        {
            rows[index].BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x31, 0x5D));
            rows[index].BorderThickness = new Thickness(1);
        }
    }

    private void ActivateFocusedSettingsRow()
    {
        var rows = ActiveSettingsPanel.Children.OfType<Border>().ToList();
        if (_settingsRowIndex < 0 || _settingsRowIndex >= rows.Count) return;

        var row = rows[_settingsRowIndex];
        var checkBox = FindDescendant<CheckBox>(row);
        if (checkBox is not null)
        {
            checkBox.IsChecked = !(checkBox.IsChecked == true);
            return;
        }

        var combo = FindDescendant<ComboBox>(row);
        if (combo is not null && combo.Items.Count > 0)
        {
            combo.SelectedIndex = (combo.SelectedIndex + 1) % combo.Items.Count;
            return;
        }

        var slider = FindDescendant<Slider>(row);
        if (slider is not null)
        {
            var step = slider.TickFrequency > 0 ? slider.TickFrequency : 5;
            var next = slider.Value + step;
            slider.Value = next > slider.Maximum ? slider.Minimum : next;
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void SetControlPromptMode(InputDeviceKind device)
    {
        if (_currentInputDevice == device) return;
        _currentInputDevice = device;

        switch (device)
        {
            case InputDeviceKind.PlayStation:
                NavControlIcon.Source = LoadControlIcon("playstation_dpad_vertical.png");
                SelectControlIcon.Source = LoadControlIcon("playstation_button_color_cross.png");
                SwitchControlIcon.Source = LoadControlIcon("playstation_dpad_horizontal.png");
                BackControlIcon.Source = LoadControlIcon("playstation_button_color_circle.png");
                break;
            case InputDeviceKind.Xbox:
                NavControlIcon.Source = LoadControlIcon("xbox_dpad_vertical.png");
                SelectControlIcon.Source = LoadControlIcon("xbox_button_color_a.png");
                SwitchControlIcon.Source = LoadControlIcon("xbox_dpad_horizontal.png");
                BackControlIcon.Source = LoadControlIcon("xbox_button_color_b.png");
                break;
            default:
                NavControlIcon.Source = LoadControlIcon("keyboard_arrows_vertical.png");
                SelectControlIcon.Source = LoadControlIcon("keyboard_enter.png");
                SwitchControlIcon.Source = LoadControlIcon("keyboard_arrows_horizontal.png");
                BackControlIcon.Source = LoadControlIcon("keyboard_escape.png");
                break;
        }
    }

    private static BitmapImage LoadControlIcon(string fileName)
        => new(new Uri($"pack://application:,,,/Assets/controls/{fileName}", UriKind.Absolute));

    protected override void OnClosed(EventArgs e)
    {
        _gamepadTimer.Stop();
        base.OnClosed(e);
        if (!_returningToInstaller && _ownerInstaller is not null)
        {
            _ownerInstaller.Close();
            Application.Current.Shutdown();
        }
    }
}
