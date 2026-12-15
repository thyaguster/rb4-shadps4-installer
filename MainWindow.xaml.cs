using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Text.Json;
using Microsoft.Win32;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

namespace RB4ShadPS4Installer;

public partial class MainWindow : Window
{
    private readonly InstallerService _installer = new();
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _downloadCancellation;
    private string? _lastAutoAddonDirectory;
    private InstalledGame? _detectedGame;
    private bool _settingsVisible;
    private bool _creditsVisible;
    private bool _installedContentVisible;
    private bool _healthVisible;
    private bool _isFirstRun;
    private bool _showUpdatePanel;
    private bool _showDeluxePanel;
    private InstallationLog? _installationLog;
    private string? _lastErrorDetails;
    private BackupInfo? _latestBackup;
    private IReadOnlyList<BackupInfo> _olderBackups = [];
    private AppRelease? _latestAppRelease;
    private bool _checkingForAppUpdates;
    private bool _downloadingAppUpdate;
    private IReadOnlyList<InstalledContentItem> _installedContent = [];
    private CancellationTokenSource? _contentSongScan;
    private InstallationHealthReport? _healthReport;
    private Task<InstallationHealthReport?>? _healthCheckTask;
    private CancellationTokenSource? _healthCheckCancellation;
    private int _lastSkippedContentCount;
    private PendingInstallationRecovery? _pendingRecovery;
    private string? _rb4EmulatorReleaseTag;
    private string? _officialEmulatorReleaseTag;
    private bool _initializing = true;
    private bool _updatingReleaseChoices;

    public MainWindow()
    {
        InitializeComponent();
        AppVersionText.Text = $"VERSION {GetType().Assembly.GetName().Version?.ToString(3)}{(AppUpdateService.IsAlpha ? " • ALPHA" : "")}";
        var saved = PreferencesService.Load();
        _isFirstRun = saved is null;
        ShadPs4InstallText.Text = PathUtility.Normalize(saved?.ShadPs4Directory ?? OfficialDownloads.DefaultShadPs4Directory);
        ShadPs4PathSourceText.Text = !string.IsNullOrWhiteSpace(saved?.ShadPs4Directory)
            ? "Remembered from this installer's saved settings."
            : "Using the installer-managed default folder.";
        var managedRb4Profile = ManagedEmulatorProfile.IsLlysixRb4(ShadPs4InstallText.Text);
        if (managedRb4Profile)
            ShadPs4PathSourceText.Text = "Installer-managed LlysiX RB4 build with an isolated portable user profile.";
        var savedUserDirectory = saved?.UserDirectory ?? ShadPs4Locator.DefaultUserDirectory;
        if (managedRb4Profile)
        {
            try
            {
                var portableUser = ManagedEmulatorProfile.GetPortableUserDirectory(ShadPs4InstallText.Text);
                if (Directory.Exists(portableUser)) savedUserDirectory = portableUser;
            }
            catch (FileNotFoundException) { }
        }
        UserDirectoryText.Text = PathUtility.Normalize(savedUserDirectory);
        if (managedRb4Profile && File.Exists(Path.Combine(savedUserDirectory, "config.json"))) SetAutoAddonDirectory();
        else if (!string.IsNullOrWhiteSpace(saved?.AddonDirectory)) AddonDirectoryText.Text = PathUtility.Normalize(saved.AddonDirectory);
        else SetAutoAddonDirectory();
        PackageExtractorText.Text = PathUtility.Normalize(saved?.PackageExtractor ?? PackageExtractor.FindBundled() ?? string.Empty);
        UpdatePackageExtractorSetupVisibility();
        UpdateShadPs4SetupVisibility();
        if (string.IsNullOrWhiteSpace(DeluxeSourceText.Text))
            DeluxeSourceText.Text = PathUtility.Normalize(OfficialDownloads.FindLatestDownloadedDeluxe() ?? string.Empty);
        LauncherShortcutCheck.IsChecked = saved?.MaintainLauncherShortcut == true;
        GameShortcutCheck.IsChecked = saved?.MaintainGameShortcut == true;
        AutoCheckForUpdatesCheck.IsChecked = saved?.AutoCheckForUpdates != false;
        AutoCheckComponentUpdatesCheck.IsChecked = saved?.AutoCheckComponentUpdates != false;
        _rb4EmulatorReleaseTag = saved?.Rb4EmulatorReleaseTag;
        _officialEmulatorReleaseTag = saved?.OfficialEmulatorReleaseTag;
        InitializeEmulatorReleaseSelectors();
        var appEdition = AppUpdateService.CurrentEdition == AppEdition.Portable ? "Portable" : "Installed";
        AppUpdateCurrentText.Text = $"Current version {AppUpdateService.CurrentVersion.ToString(3)}  •  {appEdition} edition";
        GameLibraryText.Text = PathUtility.Normalize(saved?.GameLibrary ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "shadPS4 Games"));
        EuTitleRadio.IsChecked = saved?.TitleId == "CUSA02901";
        UsaTitleRadio.IsChecked = saved?.TitleId != "CUSA02901";
        RefreshLibraries();
        RefreshFirmwareModulesStatus();
        if (_isFirstRun) ShowFirstRun();
        else
        {
            HealthButton.Visibility = Visibility.Visible;
            ShowWorkflow(true);
            TryDetectInstalledGame(showNotFound: false);
            UpdateSettingsVisibility();
        }
        RefreshInstallationRecovery();
        _initializing = false;
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        await EnsureManagedRb4ProfileAsync();
        if (!_isFirstRun && AutoCheckForUpdatesCheck.IsChecked == true)
            await CheckForAppUpdatesAsync(showCurrentStatus: false, promptForUpdate: true);
        if (!_isFirstRun && AutoCheckComponentUpdatesCheck.IsChecked == true)
            await CheckComponentsPassiveAsync();
        else if (!_isFirstRun)
            ApplyMainComponentReport(await ComponentUpdateService.CheckAllAsync(
                ShadPs4InstallText.Text.Trim(),
                UserDirectoryText.Text.Trim(),
                _detectedGame,
                checkApp: false,
                checkComponents: false,
                CancellationToken.None));
    }

    private void RefreshInstallationRecovery()
    {
        if (InstallationRecoveryPanel is null) return;
        _pendingRecovery = InstallationRecoveryService.FindPending(PathUtility.Normalize(UserDirectoryText.Text));
        InstallationRecoveryPanel.Visibility = _pendingRecovery is null ? Visibility.Collapsed : Visibility.Visible;
        if (_pendingRecovery is null) return;
        var request = _pendingRecovery.Journal.Request;
        InstallationRecoveryStatusText.Text =
            $"{request.TitleId} • {_pendingRecovery.Journal.Stage} • {_pendingRecovery.ChangedFileCount:N0} tracked file change(s). " +
            "Resume first restores the known pre-install state, then reruns the saved request.";
    }

    private async void ResumeInterruptedInstall(object sender, RoutedEventArgs e)
    {
        var recovery = _pendingRecovery;
        if (recovery is null) return;
        var confirmation = new ConfirmationWindow(
            "Resume interrupted installation",
            "Restore the safe checkpoint and retry the saved installation?",
            "The installer will first roll back every tracked file change, clean abandoned staging files, and then rerun the original request from its source files.",
            "Resume safely") { Owner = this };
        if (confirmation.ShowDialog() != true) return;
        if (!EnsureShadPs4Closed("resume an interrupted installation")) return;
        try
        {
            ShowStatus("Restoring the pre-install checkpoint before resuming", false);
            await Task.Run(() => InstallationRecoveryService.Rollback(recovery));
            _pendingRecovery = null;
            RefreshInstallationRecovery();
            var validation = _installer.Validate(recovery.Journal.Request);
            if (!validation.IsValid)
                throw new InvalidOperationException("The saved sources are no longer ready:\n• " + string.Join("\n• ", validation.Errors));
            await ExecuteInstallAsync(recovery.Journal.Request,
                Path.Combine(recovery.Journal.Request.GameLibrary, recovery.Journal.Request.TitleId));
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            ShowStatus("Could not resume the interrupted installation: " + ex.Message, true);
        }
        finally { RefreshInstallationRecovery(); }
    }

    private async void RollbackInterruptedInstall(object sender, RoutedEventArgs e)
    {
        var recovery = _pendingRecovery;
        if (recovery is null) return;
        var confirmation = new ConfirmationWindow(
            "Roll back interrupted installation",
            "Restore the files from before the interrupted installation?",
            $"{recovery.ChangedFileCount:N0} tracked file change(s) will be reversed. Abandoned staging and recovery data will then be removed.",
            "Roll back") { Owner = this };
        if (confirmation.ShowDialog() != true) return;
        if (!EnsureShadPs4Closed("roll back an interrupted installation")) return;
        try
        {
            await Task.Run(() => InstallationRecoveryService.Rollback(recovery));
            ShowStatus("Interrupted installation rolled back successfully.", false, success: true);
            TryDetectInstalledGame(showNotFound: false);
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            ShowStatus("Could not roll back the interrupted installation: " + ex.Message, true);
        }
        finally { RefreshInstallationRecovery(); }
    }

    private async void CleanRecoveryStaging(object sender, RoutedEventArgs e)
    {
        var recovery = _pendingRecovery;
        if (recovery is null) return;
        try
        {
            await Task.Run(() => InstallationRecoveryService.CleanStaging(recovery));
            ShowStatus("Abandoned extraction staging was cleaned. Resume and rollback remain available.", false, success: true);
        }
        catch (Exception ex)
        {
            ShowStatus("Could not clean the interrupted installation staging folder: " + ex.Message, true);
        }
        finally { RefreshInstallationRecovery(); }
    }

    private async Task EnsureManagedRb4ProfileAsync()
    {
        if (!ManagedEmulatorProfile.IsLlysixRb4(ShadPs4InstallText.Text)) return;
        try
        {
            var previousUser = PathUtility.Normalize(UserDirectoryText.Text);
            var result = await ManagedEmulatorProfile.PreparePortableUserAsync(
                ShadPs4InstallText.Text, previousUser, null, CancellationToken.None);
            UserDirectoryText.Text = result.UserDirectory;
            SetAutoAddonDirectory();
            SavePreferences();
            if (result.Migrated)
                ShowStatus("Your managed LlysiX build now uses an isolated portable profile. Existing settings, saves, and RB4DX data were copied safely.", false, success: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            ShowStatus("Could not prepare the isolated LlysiX profile: " + ex.Message, true);
        }
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || DeluxeSourcePanel is null) return;
        DeluxeSourcePanel.Visibility = DeluxeModeRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UpdateSettingsVisibility();
    }

    private void ShowFirstRun()
    {
        FirstRunPanel.Visibility = Visibility.Visible;
        SavedPathActionsPanel.Visibility = Visibility.Collapsed;
        SettingsButton.Visibility = Visibility.Collapsed;
        CreditsButton.Visibility = Visibility.Collapsed;
        HealthButton.Visibility = Visibility.Collapsed;
        ShowWorkflow(false);
        _settingsVisible = true;
        UpdateSettingsVisibility();
    }

    private void ShowWorkflow(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        EditionPanel.Visibility = visibility;
        GameFilesPanel.Visibility = visibility;
        DeluxeMaintenancePanel.Visibility = Visibility.Collapsed;
        BackupCheck.Visibility = visibility;
        InstallButton.Visibility = visibility;
    }

    private void FinishFirstRun(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UserDirectoryText.Text) || string.IsNullOrWhiteSpace(GameLibraryText.Text))
        {
            ShowStatus("Choose a shadPS4 user folder and game library before continuing.", true);
            return;
        }
        SavePreferences();
        _isFirstRun = false;
        _settingsVisible = false;
        FirstRunPanel.Visibility = Visibility.Collapsed;
        SavedPathActionsPanel.Visibility = Visibility.Visible;
        SettingsButton.Visibility = Visibility.Visible;
        CreditsButton.Visibility = Visibility.Visible;
        HealthButton.Visibility = Visibility.Visible;
        ShowWorkflow(true);
        TryDetectInstalledGame(showNotFound: false);
        UpdateSettingsVisibility();
    }

    private void ToggleSettings(object sender, RoutedEventArgs e)
    {
        if (_healthVisible) _healthCheckCancellation?.Cancel();
        _creditsVisible = false;
        _installedContentVisible = false;
        _healthVisible = false;
        _settingsVisible = !_settingsVisible;
        if (!_settingsVisible) SavePreferences();
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_settingsVisible) SettingsBanner.BringIntoView();
            else MainScrollViewer.ScrollToTop();
        }));
    }

    private void ToggleCredits(object sender, RoutedEventArgs e)
    {
        if (_healthVisible) _healthCheckCancellation?.Cancel();
        _settingsVisible = false;
        _installedContentVisible = false;
        _healthVisible = false;
        _creditsVisible = !_creditsVisible;
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(MainScrollViewer.ScrollToTop));
    }

    private void ToggleInstalledContent(object sender, RoutedEventArgs e)
    {
        if (_healthVisible) _healthCheckCancellation?.Cancel();
        _settingsVisible = false;
        _creditsVisible = false;
        _healthVisible = false;
        _installedContentVisible = !_installedContentVisible;
        if (_installedContentVisible)
        {
            ContentModeRadio.IsChecked = true;
            _showUpdatePanel = false;
            RefreshInstalledContent();
        }
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(MainScrollViewer.ScrollToTop));
    }

    private void ToggleHealth(object sender, RoutedEventArgs e)
    {
        _settingsVisible = false;
        _creditsVisible = false;
        _installedContentVisible = false;
        _healthVisible = !_healthVisible;
        if (_healthVisible) _ = RunHealthCheckAsync();
        else _healthCheckCancellation?.Cancel();
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(MainScrollViewer.ScrollToTop));
    }

    private async void RunHealthCheck(object sender, RoutedEventArgs e) => await RunHealthCheckAsync();

    private Task<InstallationHealthReport?> RunHealthCheckAsync()
    {
        if (_healthCheckTask is not null) return _healthCheckTask;
        var applicationDirectory = PathUtility.Normalize(ShadPs4InstallText.Text);
        var userDirectory = PathUtility.Normalize(UserDirectoryText.Text);
        var gameLibrary = EmptyToNull(PathUtility.Normalize(GameLibraryText.Text));
        var addonDirectory = PathUtility.Normalize(AddonDirectoryText.Text);
        var titleId = EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084";
        _healthCheckCancellation = new CancellationTokenSource();
        _healthCheckTask = RunHealthCheckCoreAsync(
            applicationDirectory, userDirectory, gameLibrary, addonDirectory, titleId, _healthCheckCancellation);
        return _healthCheckTask;
    }

    private async Task<InstallationHealthReport?> RunHealthCheckCoreAsync(
        string applicationDirectory,
        string userDirectory,
        string? gameLibrary,
        string addonDirectory,
        string titleId,
        CancellationTokenSource cancellation)
    {
        RunHealthCheckButton.IsEnabled = false;
        RunHealthCheckButton.Content = "Checking…";
        CancelHealthCheckButton.IsEnabled = true;
        CancelHealthCheckButton.Content = "Cancel";
        CancelHealthCheckButton.Visibility = Visibility.Visible;
        HealthSummaryText.Text = "Checking the current RB4, shadPS4, and installed-content setup…";
        HealthCountsText.Text = "Scan in progress";
        HealthResultsList.ItemsSource = null;
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (!cancellation.IsCancellationRequested) HealthSummaryText.Text = message;
            });
            var report = await Task.Run(() => InstallationHealthService.Run(
                applicationDirectory, userDirectory, gameLibrary, addonDirectory, titleId, progress, cancellation.Token),
                cancellation.Token);
            _healthReport = report;
            ApplyHealthReport(report);
            return report;
        }
        catch (OperationCanceledException)
        {
            if (_healthReport is not null)
            {
                ApplyHealthReport(_healthReport);
                HealthSummaryText.Text = "Scan cancelled. Showing the previous completed results.";
            }
            else
            {
                HealthSummaryText.Text = "Setup health scan cancelled. Run it again whenever you are ready.";
                HealthCountsText.Text = "Not checked";
                HealthResultsList.ItemsSource = null;
            }
            ShowStatus("Setup health scan cancelled.", false);
            return null;
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            HealthSummaryText.Text = "Setup health could not complete: " + ex.Message;
            HealthCountsText.Text = "Scan failed";
            ShowStatus("Setup health failed: " + ex.Message, true);
            return null;
        }
        finally
        {
            RunHealthCheckButton.Content = "Run again";
            RunHealthCheckButton.IsEnabled = true;
            CancelHealthCheckButton.Visibility = Visibility.Collapsed;
            CancelHealthCheckButton.Content = "Cancel";
            CancelHealthCheckButton.IsEnabled = true;
            cancellation.Dispose();
            if (ReferenceEquals(_healthCheckCancellation, cancellation)) _healthCheckCancellation = null;
            _healthCheckTask = null;
        }
    }

    private void CancelHealthCheck(object sender, RoutedEventArgs e)
    {
        if (_healthCheckCancellation is null) return;
        CancelHealthCheckButton.Content = "Cancelling…";
        CancelHealthCheckButton.IsEnabled = false;
        _healthCheckCancellation.Cancel();
    }

    private void ApplyHealthReport(InstallationHealthReport report)
    {
        HealthResultsList.ItemsSource = report.Results;
        HealthCountsText.Text = $"{report.Passed} passed  •  {report.Warnings} warning(s)  •  {report.Errors} error(s)";
        if (report.Errors > 0)
        {
            HealthSummaryText.Text = "The setup needs attention before it is ready for reliable RB4 play.";
            HealthSummaryPanel.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 20, 28));
            HealthSummaryPanel.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 91, 114));
        }
        else if (report.Warnings > 0)
        {
            HealthSummaryText.Text = "The core setup is available, with a few recommended items to review.";
            HealthSummaryPanel.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(38, 27, 18));
            HealthSummaryPanel.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(169, 106, 42));
        }
        else
        {
            HealthSummaryText.Text = "Rock Band 4, RB4DX, and the selected shadPS4 profile passed every check.";
            HealthSummaryPanel.Background = (System.Windows.Media.Brush)FindResource("SuccessPanelBrush");
            HealthSummaryPanel.BorderBrush = (System.Windows.Media.Brush)FindResource("SuccessBorderBrush");
        }
    }

    private async void CopyHealthReport(object sender, RoutedEventArgs e)
    {
        var report = _healthCheckTask is not null
            ? await _healthCheckTask
            : _healthReport ?? await RunHealthCheckAsync();
        if (report is null) return;
        Clipboard.SetText(InstallationHealthService.Format(report));
        ShowStatus("Setup health report copied. It may contain local folder paths.", false, success: true);
    }

    private void OpenHealthLog(object sender, RoutedEventArgs e)
    {
        var log = Path.Combine(PathUtility.Normalize(UserDirectoryText.Text), "log", "shad_log.txt");
        if (File.Exists(log)) Process.Start(new ProcessStartInfo(log) { UseShellExecute = true });
        else ShowStatus("No shadPS4 launch log exists in the selected user profile yet.", true);
    }

    private async void ExportSupportBundle(object sender, RoutedEventArgs e)
    {
        var report = _healthCheckTask is not null
            ? await _healthCheckTask
            : _healthReport ?? await RunHealthCheckAsync();
        if (report is null) return;
        var confirmation = MessageBox.Show(
            "The ZIP will contain the health report and recent shadPS4/installer logs. Local paths and your Windows user name are redacted, and keys, saves, firmware, game files, PKGs, and configuration files are excluded.\n\nReview the text files before sharing. Continue?",
            "Create support bundle", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (confirmation != MessageBoxResult.Yes) return;

        var dialog = new SaveFileDialog
        {
            Title = "Save the redacted support bundle",
            Filter = "ZIP archive (*.zip)|*.zip",
            FileName = $"RB4ShadPS4-Support-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            AddExtension = true,
            DefaultExt = ".zip"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            SupportBundleService.Create(
                dialog.FileName,
                report,
                PathUtility.Normalize(ShadPs4InstallText.Text),
                PathUtility.Normalize(UserDirectoryText.Text),
                EmptyToNull(PathUtility.Normalize(GameLibraryText.Text)),
                PathUtility.Normalize(AddonDirectoryText.Text),
                EmptyToNull(PathUtility.Normalize(PackageExtractorText.Text)));
            ShowStatus("Redacted support bundle saved. Review its text files before sharing.", false, success: true);
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{dialog.FileName}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStatus("Could not create the support bundle: " + ex.Message, true);
        }
    }

    private void OpenHealthSettings(object sender, RoutedEventArgs e)
    {
        _healthVisible = false;
        _settingsVisible = true;
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(() => SettingsBanner.BringIntoView()));
    }

    private void UpdateSettingsVisibility()
    {
        if (LocationsPanel is null || ExtractorPanel is null) return;
        var settingsView = !_isFirstRun && _settingsVisible;
        var creditsView = !_isFirstRun && _creditsVisible;
        var installedContentView = !_isFirstRun && _installedContentVisible;
        var healthView = !_isFirstRun && _healthVisible;
        var show = _isFirstRun || settingsView;
        LocationsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        FirmwareModulesPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ExtractorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ShortcutPanel.Visibility = settingsView ? Visibility.Visible : Visibility.Collapsed;
        AppUpdatePanel.Visibility = settingsView ? Visibility.Visible : Visibility.Collapsed;
        BackupPanel.Visibility = settingsView ? Visibility.Visible : Visibility.Collapsed;
        SaveGamesPanel.Visibility = settingsView ? Visibility.Visible : Visibility.Collapsed;
        SettingsBanner.Visibility = settingsView ? Visibility.Visible : Visibility.Collapsed;
        CreditsPanel.Visibility = creditsView ? Visibility.Visible : Visibility.Collapsed;
        InstalledContentPanel.Visibility = installedContentView ? Visibility.Visible : Visibility.Collapsed;
        HealthPanel.Visibility = healthView ? Visibility.Visible : Visibility.Collapsed;
        RefreshEmulatorRollbackStatus();
        SettingsButton.Content = settingsView ? "←  Back to installer" : "⚙  Settings";
        SettingsButton.Style = (Style)FindResource(settingsView ? "PrimaryButton" : "SecondaryButton");
        CreditsButton.Content = creditsView ? "←  Back to installer" : "♥  Credits";
        CreditsButton.Style = (Style)FindResource(creditsView ? "PrimaryButton" : "SecondaryButton");
        InstalledContentButton.Content = installedContentView
            ? "←  Back to installer"
            : _detectedGame is null ? "♫  Content" : $"♫  Content ({_detectedGame.AddonCount:N0})";
        InstalledContentButton.Style = (Style)FindResource(installedContentView ? "PrimaryButton" : "SecondaryButton");
        HealthButton.Content = healthView ? "←  BACK TO INSTALLER" : "✓  SETUP HEALTH";
        HealthButton.Style = (Style)FindResource(healthView ? "PrimaryButton" : "SecondaryButton");
        if (settingsView)
        {
            RefreshLatestBackup();
            RefreshSaveGamesSummary();
        }
        if (installedContentView)
        {
            var importsUnlocked = _detectedGame is not null;
            AddonPanel.Visibility = importsUnlocked ? Visibility.Visible : Visibility.Collapsed;
            ContentRequirementPanel.Visibility = importsUnlocked && !_detectedGame!.DeluxeInstalled ? Visibility.Visible : Visibility.Collapsed;
        }

        if (settingsView || creditsView || installedContentView || healthView)
        {
            ShowWorkflow(false);
            DetectedInstallPanel.Visibility = Visibility.Collapsed;
        }
        else if (!_isFirstRun)
        {
            ShowWorkflow(true);
            var hasDetectedGame = _detectedGame is not null;
            var contentMode = ContentModeRadio.IsChecked == true;
            var deluxeMode = DeluxeModeRadio.IsChecked == true;

            DetectedInstallPanel.Visibility = hasDetectedGame ? Visibility.Visible : Visibility.Collapsed;
            StandardModeRadio.Visibility = hasDetectedGame ? Visibility.Collapsed : Visibility.Visible;
            ContentModeRadio.Visibility = hasDetectedGame ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(DeluxeModeRadio, hasDetectedGame ? 0 : 1);
            Grid.SetColumnSpan(DeluxeModeRadio, hasDetectedGame ? 1 : 2);
            Grid.SetColumn(ContentModeRadio, hasDetectedGame ? 1 : 2);
            Grid.SetColumnSpan(ContentModeRadio, hasDetectedGame ? 2 : 1);
            DeluxeModeTitle.Text = hasDetectedGame
                ? (_detectedGame!.DeluxeInstalled ? "Updates & Maintenance" : "Install RB4 Deluxe")
                : "RB4 Deluxe";
            DeluxeModeDescription.Text = hasDetectedGame
                ? (_detectedGame!.DeluxeInstalled ? "Check or update RB4 Deluxe and shadPS4" : "Add Deluxe to the detected base game")
                : "Install or repair the Deluxe mod";

            BaseSourcePanel.Visibility = hasDetectedGame || contentMode ? Visibility.Collapsed : Visibility.Visible;
            RegionPanel.Visibility = hasDetectedGame ? Visibility.Collapsed : Visibility.Visible;
            ShowGameUpdateButton.Visibility = hasDetectedGame && contentMode ? Visibility.Visible : Visibility.Collapsed;
            ShowDeluxeUpdateButton.Visibility = hasDetectedGame && deluxeMode && _detectedGame!.DeluxeInstalled
                ? Visibility.Visible : Visibility.Collapsed;
            GameFilesTitle.Text = deluxeMode ? "RB4 Deluxe files" : contentMode ? "Game update" : "Game files";
            var hideGameUpdateFields = hasDetectedGame && contentMode && !_showUpdatePanel;
            var hideInstalledDeluxeFields = hasDetectedGame && deluxeMode && _detectedGame!.DeluxeInstalled && !_showDeluxePanel;
            GameFilesPanel.Visibility = hideGameUpdateFields || hideInstalledDeluxeFields
                ? Visibility.Collapsed : Visibility.Visible;
            DeluxeMaintenancePanel.Visibility = hideInstalledDeluxeFields ? Visibility.Visible : Visibility.Collapsed;
            BackupCheck.Visibility = hideGameUpdateFields || hideInstalledDeluxeFields
                ? Visibility.Collapsed : Visibility.Visible;
            InstallButton.Visibility = hideGameUpdateFields ? Visibility.Collapsed : Visibility.Visible;
            InstallButton.IsEnabled = !hideInstalledDeluxeFields;
        }
    }

    private async void CheckForAppUpdates(object sender, RoutedEventArgs e) =>
        await CheckForAppUpdatesAsync(showCurrentStatus: true, promptForUpdate: true);

    private async Task CheckForAppUpdatesAsync(bool showCurrentStatus, bool promptForUpdate)
    {
        if (_checkingForAppUpdates || _downloadingAppUpdate) return;
        _checkingForAppUpdates = true;
        CheckForUpdatesButton.IsEnabled = false;
        CheckForUpdatesButton.Content = "Checking…";
        try
        {
            var release = await AppUpdateService.CheckAsync(CancellationToken.None);
            _latestAppRelease = release;
            if (AppUpdateService.IsNewer(release))
            {
                AppUpdateTitleText.Text = $"{release.Name} is available";
                AppUpdateReleaseNotesText.Text = FormatReleaseNotes(release.Notes);
                InstallAppUpdateButton.Content = AppUpdateService.CurrentEdition == AppEdition.Portable
                    ? "Download & restart"
                    : "Download & install";
                AppUpdateAvailablePanel.Visibility = Visibility.Visible;
                ShowStatus($"Application update {release.Tag} is available.", false, success: true);
                if (promptForUpdate)
                {
                    var prompt = new AppUpdateWindow(
                        release, AppUpdateService.CurrentEdition, FormatReleaseNotes(release.Notes)) { Owner = this };
                    var accepted = prompt.ShowDialog() == true;
                    if (prompt.DisableAutomaticChecks)
                    {
                        AutoCheckForUpdatesCheck.IsChecked = false;
                        SavePreferences();
                    }
                    if (accepted) await DownloadAndInstallAppUpdateAsync();
                }
            }
            else
            {
                AppUpdateAvailablePanel.Visibility = Visibility.Collapsed;
                if (showCurrentStatus)
                    ShowStatus($"RB4 shadPS4 Installer {AppUpdateService.CurrentVersion.ToString(3)} is up to date.", false, success: true);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or TaskCanceledException)
        {
            if (showCurrentStatus) ShowStatus("Could not check for application updates: " + ex.Message, true);
        }
        finally
        {
            _checkingForAppUpdates = false;
            CheckForUpdatesButton.IsEnabled = true;
            CheckForUpdatesButton.Content = "Check for updates";
        }
    }

    private async void InstallAppUpdate(object sender, RoutedEventArgs e)
        => await DownloadAndInstallAppUpdateAsync();

    private async Task DownloadAndInstallAppUpdateAsync()
    {
        if (_latestAppRelease is null || _downloadingAppUpdate) return;
        var cancellation = BeginDownloadOperation();
        if (cancellation is null) return;
        _downloadingAppUpdate = true;
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });
        try
        {
            var update = await AppUpdateService.DownloadAsync(
                _latestAppRelease, AppUpdateService.CurrentEdition, progress, cancellation.Token);
            SavePreferences();
            ShowStatus(AppUpdateService.CurrentEdition == AppEdition.Portable
                ? "Update verified. Restarting into the new portable version…"
                : "Update verified. Opening the Windows installer…", false, success: true);
            AppUpdateService.Launch(update);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Application update download cancelled. A later attempt can resume the retained partial download.", false);
        }
        catch (Exception ex)
        {
            ShowStatus("Application update failed: " + ex.Message, true);
        }
        finally
        {
            _downloadingAppUpdate = false;
            EndDownloadOperation(cancellation);
        }
    }

    private void OpenAppUpdateRelease(object sender, RoutedEventArgs e)
    {
        if (_latestAppRelease is null) return;
        Process.Start(new ProcessStartInfo(_latestAppRelease.PageUrl) { UseShellExecute = true });
    }

    private void AutoCheckForUpdatesChanged(object sender, RoutedEventArgs e) => SavePreferences();

    private static string FormatReleaseNotes(string notes)
    {
        var lines = notes.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimStart('#').Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("![", StringComparison.Ordinal))
            .Select(line => line.Replace("**", string.Empty).Replace("`", string.Empty))
            .Take(8);
        var text = string.Join(Environment.NewLine, lines);
        return text.Length <= 900 ? text : text[..897] + "…";
    }

    private void DetectInstalledGame(object sender, RoutedEventArgs e) => TryDetectInstalledGame(showNotFound: true);

    private bool TryDetectInstalledGame(bool showNotFound)
    {
        var games = ShadPs4Locator.FindInstalledGames(UserDirectoryText.Text.Trim(), EmptyToNull(GameLibraryText.Text));
        var preferredTitle = EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084";
        var detected = games.FirstOrDefault(game => game.TitleId == preferredTitle) ?? games.FirstOrDefault();
        if (detected is null)
        {
            _detectedGame = null;
            AddonPanelTitle.Text = "Add DLC & custom songs";
            InstalledContentButton.Visibility = Visibility.Collapsed;
            _installedContentVisible = false;
            DetectedInstallPathText.Text = string.Empty;
            DetectedInstallPanel.Visibility = Visibility.Collapsed;
            UpdateSettingsVisibility();
            if (showNotFound) ShowStatus("No installed USA or EU Rock Band 4 game was found in the configured libraries.", true);
            return false;
        }

        _detectedGame = detected;
        if (string.Equals(DeluxeMaintenanceRb4dxText.Text, "no game detected", StringComparison.Ordinal))
        {
            DeluxeMaintenanceRb4dxText.Text = detected.DeluxeInstalled
                ? "installed (checking latest…)"
                : "not installed";
        }
        _showUpdatePanel = false;
        _showDeluxePanel = false;
        GameLibraryText.Text = detected.GameLibrary;
        EuTitleRadio.IsChecked = detected.TitleId == "CUSA02901";
        UsaTitleRadio.IsChecked = detected.TitleId == "CUSA02084";
        DetectedInstallTitle.Text = detected.DeluxeInstalled
            ? "Existing Rock Band 4 Deluxe installation detected"
            : "Existing Rock Band 4 installation detected";
        var versionText = string.IsNullOrWhiteSpace(detected.Version) ? "Version unavailable" : $"Game v{detected.Version}";
        var deluxeText = detected.DeluxeInstalled ? "RB4DX installed" : "Standard RB4";
        var addonText = detected.AddonCount == 1 ? "1 add-on installed" : $"{detected.AddonCount:N0} add-ons installed";
        DetectedInstallText.Text = detected.DeluxeInstalled
            ? $"{detected.TitleId}  •  {versionText}  •  {deluxeText}  •  {addonText}"
            : $"{detected.TitleId}  •  {versionText}  •  {addonText}";
        DetectedInstallPathText.Text = Path.Combine(detected.GameLibrary, detected.TitleId);
        AddonPanelTitle.Text = "Add DLC & custom songs";
        InstalledContentButton.Content = $"♫  Content ({detected.AddonCount:N0})";
        InstalledContentButton.Visibility = Visibility.Visible;
        DeluxeModeRadio.IsChecked = true;
        DetectedInstallPanel.Visibility = Visibility.Visible;
        _settingsVisible = false;
        UpdateSettingsVisibility();
        SavePreferences();
        return true;
    }

    private void ChangeDetectedPaths(object sender, RoutedEventArgs e)
    {
        _settingsVisible = true;
        UpdateSettingsVisibility();
    }

    private void ShowGameUpdate(object sender, RoutedEventArgs e)
    {
        _showUpdatePanel = true;
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(() => GameFilesPanel.BringIntoView()));
    }

    private void ShowDeluxeUpdate(object sender, RoutedEventArgs e)
    {
        _showDeluxePanel = true;
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(() => GameFilesPanel.BringIntoView()));
    }

    private void ChooseDeluxeForContent(object sender, RoutedEventArgs e)
    {
        _installedContentVisible = false;
        DeluxeModeRadio.IsChecked = true;
        _showDeluxePanel = true;
        UpdateSettingsVisibility();
        Dispatcher.BeginInvoke(new Action(() => GameFilesPanel.BringIntoView()));
    }

    private void RefreshInstalledContent(object sender, RoutedEventArgs e) => RefreshInstalledContent();

    private void RefreshInstalledContent()
    {
        var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var addonDirectory = PathUtility.Normalize(AddonDirectoryText.Text);
        var expandedPacks = _installedContent.Where(i => i.SongDetails?.IsExpanded == true).Select(i => i.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _installedContent = ContentProfileService.FindAll(addonDirectory, titleId);
        ContentFilters.Refresh(_installedContent);
        var active = _installedContent.Where(item => item.IsEnabled).ToArray();
        var customCount = active.Count(item => item.IsCustomSong);
        var unclassifiedCount = active.Length - customCount;
        var disabledCount = _installedContent.Count - active.Length;
        var breakdown = customCount > 0 && unclassifiedCount > 0
            ? $"{customCount:N0} recognized custom item{(customCount == 1 ? string.Empty : "s")} and {unclassifiedCount:N0} DLC/unclassified item{(unclassifiedCount == 1 ? string.Empty : "s")}"
            : customCount > 0
                ? $"{customCount:N0} recognized custom item{(customCount == 1 ? string.Empty : "s")}"
                : $"{unclassifiedCount:N0} DLC/unclassified item{(unclassifiedCount == 1 ? string.Empty : "s")}";
        InstalledContentSummaryText.Text = $"{breakdown} enabled for {titleId}; {disabledCount:N0} disabled. Source labels use package titles or your own labels; unknown origins stay unclassified.";
        ExportContentCatalogButton.IsEnabled = _installedContent.Count > 0;
        RefreshContentProfiles();
        UpdateInstalledSetlistAction();
        ApplyInstalledContentFilter();
        RefreshQueuedContentStatus();
        LoadInstalledSongDetails(_installedContent, PathUtility.Normalize(UserDirectoryText.Text), titleId, expandedPacks);
    }

    private async void LoadInstalledSongDetails(IReadOnlyList<InstalledContentItem> items, string user, string title, IReadOnlySet<string> expandedPacks)
    {
        _contentSongScan?.Cancel();
        var scan = new CancellationTokenSource(); _contentSongScan = scan;
        try
        {
            var enriched = await Task.Run(() => ContentSongLibraryService.Load(items, user, title, scan.Token));
            if (scan.IsCancellationRequested || !ReferenceEquals(_installedContent, items)) return;
            foreach (var item in enriched) if (expandedPacks.Contains(item.ContentId) && item.SongDetails is not null) item.SongDetails.IsExpanded = true;
            var selected = InstalledContentList.SelectedItems.Cast<InstalledContentItem>().Select(i => i.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _installedContent = enriched; UpdateInstalledSetlistAction(); ApplyInstalledContentFilter();
            foreach (var item in InstalledContentList.Items.OfType<InstalledContentItem>().Where(i => selected.Contains(i.ContentId))) InstalledContentList.SelectedItems.Add(item);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { if (ReferenceEquals(_installedContent, items)) ShowStatus("Could not read pack song details: " + ex.Message, true); }
        finally { if (ReferenceEquals(_contentSongScan, scan)) _contentSongScan = null; scan.Dispose(); }
    }

    private void RefreshContentProfiles()
    {
        if (ContentProfileActiveText is null) return;
        var title = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        try { ContentProfileActiveText.Text = "Active: " + ContentProfileService.State(PathUtility.Normalize(AddonDirectoryText.Text), title, _installedContent).Display; }
        catch (Exception ex) { ContentProfileActiveText.Text = "Profiles unavailable: " + ex.Message; }
    }

    private void ManageContentProfiles(object sender, RoutedEventArgs e)
    {
        var title = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var manager = new ContentProfileManagerWindow(PathUtility.Normalize(AddonDirectoryText.Text), title) { Owner = this };
        manager.ShowDialog();
        if (manager.Changed) { TryDetectInstalledGame(showNotFound: false); RefreshInstalledContent(); }
    }

    private async void ExportInstalledContentCatalog(object sender, RoutedEventArgs e)
    {
        if (_installedContent.Count == 0) return;
        var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var dialog = new SaveFileDialog
        {
            Title = "Export installed RB4 content catalog",
            Filter = "CSV spreadsheet (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"RB4-installed-content-{titleId}-{DateTime.Now:yyyyMMdd}.csv"
        };
        if (dialog.ShowDialog() != true) return;

        ExportContentCatalogButton.IsEnabled = false;
        InstallProgressBar.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });
        try
        {
            await InstalledContentCatalogService.ExportCsvAsync(
                dialog.FileName, titleId, _installedContent, progress, CancellationToken.None);
            InstallProgressBar.Value = 100;
            ShowStatus($"Exported {_installedContent.Count:N0} installed content item(s) to {dialog.FileName}.", false, success: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        {
            _lastErrorDetails = ex.ToString();
            ShowStatus("Could not export the installed-content catalog: " + ex.Message, true);
        }
        finally
        {
            InstallProgressBar.Visibility = Visibility.Collapsed;
            ExportContentCatalogButton.IsEnabled = _installedContent.Count > 0;
        }
    }

    private async void AuditInstalledContent(object sender, RoutedEventArgs e)
    {
        var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var addonDirectory = PathUtility.Normalize(AddonDirectoryText.Text);
        AuditContentLibraryButton.IsEnabled = false;
        InstallProgressBar.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });
        try
        {
            var report = await Task.Run(() =>
                ContentAuditService.Audit(addonDirectory, titleId, progress, CancellationToken.None));
            InstallProgressBar.Value = 100;
            var dialog = new ContentAuditWindow(report) { Owner = this };
            dialog.ShowDialog();
            ShowStatus(report.Passed ? "Content audit completed with no issues." : report.Summary,
                report.ErrorCount > 0, success: report.Passed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        {
            _lastErrorDetails = ex.ToString();
            ShowStatus("Could not audit the installed-content library: " + ex.Message, true);
        }
        finally
        {
            InstallProgressBar.Visibility = Visibility.Collapsed;
            AuditContentLibraryButton.IsEnabled = true;
        }
    }

    private void FilterInstalledContent(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized || InstalledContentList is null) return;
        ApplyInstalledContentFilter();
    }

    private void ApplyInstalledContentFilter()
    {
        var query = InstalledContentFilterText?.Text.Trim() ?? string.Empty;
        IReadOnlyList<InstalledContentItem> filtered = _installedContent.Where(item =>
            ContentFilters.Matches(item) && ContentLibraryService.MatchesQuery(item, query)).ToArray();
        foreach (var item in filtered) item.SongDetails?.ApplySearch(query);
        InstalledContentList.ItemsSource = filtered;
        NoInstalledContentText.Text = _installedContent.Count == 0
            ? "No installed DLC or custom-song folders were found for this game."
            : "No installed content matches that filter.";
        NoInstalledContentText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenInstalledContentFolderButton.IsEnabled = false;
        DeleteInstalledContentButton.IsEnabled = false;
        DisableInstalledContentButton.IsEnabled = false;
        EnableInstalledContentButton.IsEnabled = false;
        DeleteInstalledContentButton.Content = "Move selected to Recycle Bin";
    }

    private void InstalledContentSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateInstalledContentSelection();

    private void ContentFiltersChanged(object? sender, EventArgs e)
    {
        if (IsInitialized && InstalledContentList is not null) ApplyInstalledContentFilter();
    }

    private void OrganiseInstalledContent(object sender, RoutedEventArgs e)
    {
        var selected = InstalledContentList.SelectedItems.Cast<InstalledContentItem>().ToArray();
        if (selected.Length == 0) { ShowStatus("Select one or more installed packages to organise.", false); return; }
        var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var dialog = new ContentOrganisationWindow(PathUtility.Normalize(AddonDirectoryText.Text), titleId, _installedContent, selected) { Owner = this };
        if (dialog.ShowDialog() == true) RefreshInstalledContent();
    }

    private void UpdateInstalledContentSelection()
    {
        var selected = InstalledContentList.SelectedItems.Cast<InstalledContentItem>().ToArray();
        OpenInstalledContentFolderButton.IsEnabled = selected.Length == 1;
        DeleteInstalledContentButton.IsEnabled = selected.Length > 0 && selected.All(i => !i.IsLinked);
        DisableInstalledContentButton.IsEnabled = selected.Any(item => item.IsEnabled);
        EnableInstalledContentButton.IsEnabled = selected.Any(item => !item.IsEnabled);
        DeleteInstalledContentButton.Content = selected.Length > 1
            ? $"Move {selected.Length:N0} selected to Recycle Bin"
            : "Move selected to Recycle Bin";
    }

    private void DisableInstalledContent(object sender, RoutedEventArgs e) => SetSelectedContentEnabled(false);

    private void EnableInstalledContent(object sender, RoutedEventArgs e) => SetSelectedContentEnabled(true);

    private void SetSelectedContentEnabled(bool enabled)
    {
        var selected = InstalledContentList.SelectedItems.Cast<InstalledContentItem>()
            .Where(item => item.IsEnabled != enabled).ToArray();
        if (selected.Length == 0 || !EnsureShadPs4Closed(enabled ? "enable installed content" : "disable installed content")) return;
        try
        {
            var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
            var moved = ContentProfileService.SetEnabled(PathUtility.Normalize(AddonDirectoryText.Text), titleId, selected, enabled);
            TryDetectInstalledGame(showNotFound: false);
            RefreshInstalledContent();
            ShowStatus($"{(enabled ? "Enabled" : "Disabled")} {moved:N0} content item(s). Restart shadPS4 before playing.", false, success: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowStatus($"Could not {(enabled ? "enable" : "disable")} the selected content: {ex.Message}", true);
        }
    }

    private void OpenInstalledContentFolder(object sender, RoutedEventArgs e)
    {
        if (InstalledContentList.SelectedItem is not InstalledContentItem item || !Directory.Exists(item.Folder)) return;
        Process.Start(new ProcessStartInfo(item.Folder) { UseShellExecute = true });
    }

    private void DeleteInstalledContent(object sender, RoutedEventArgs e)
    {
        var selected = InstalledContentList.SelectedItems.Cast<InstalledContentItem>().ToArray();
        if (selected.Length == 0) return;
        if (selected.Any(i => i.IsLinked)) { ShowStatus("Use Linked folders → Remove links. Original folders will not be deleted.", true); return; }
        var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var contentRoot = Path.GetFullPath(Path.Combine(PathUtility.Normalize(AddonDirectoryText.Text), titleId))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var disabledRoot = Path.GetFullPath(ContentProfileService.DisabledRoot(PathUtility.Normalize(AddonDirectoryText.Text), titleId))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var invalid = selected.FirstOrDefault(item =>
        {
            var folder = Path.GetFullPath(item.Folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(folder);
            return string.Equals(folder, contentRoot, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(folder, disabledRoot, StringComparison.OrdinalIgnoreCase) ||
                   (!string.Equals(parent, contentRoot, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(parent, disabledRoot, StringComparison.OrdinalIgnoreCase));
        });
        if (invalid is not null)
        {
            ShowStatus("The selected content folder is outside the configured RB4 add-on directory and was not removed.", true);
            return;
        }

        var preview = string.Join("\n", selected.Take(5).Select(item => "• " + item.Name));
        if (selected.Length > 5) preview += $"\n• …and {selected.Length - 5:N0} more";
        var confirmation = new ConfirmationWindow(
            "Remove installed content",
            $"Move {selected.Length:N0} installed item{(selected.Length == 1 ? string.Empty : "s")} to the Recycle Bin?",
            preview + "\n\nRock Band 4 will no longer load the selected content. You can restore it from the Windows Recycle Bin until it is emptied.",
            "Move to Recycle Bin") { Owner = this };
        if (confirmation.ShowDialog() != true) return;
        if (!EnsureShadPs4Closed("remove installed content")) return;

        var removed = 0;
        try
        {
            foreach (var item in selected)
            {
                if (!Directory.Exists(item.Folder)) continue;
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                    item.Folder,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                    Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
                removed++;
            }
            TryDetectInstalledGame(showNotFound: false);
            RefreshInstalledContent();
            ShowStatus($"Moved {removed:N0} installed content item{(removed == 1 ? string.Empty : "s")} to the Recycle Bin. Restart shadPS4 before playing.", false, success: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            TryDetectInstalledGame(showNotFound: false);
            RefreshInstalledContent();
            ShowStatus($"Removed {removed:N0} item(s), then stopped: {ex.Message}", true);
        }
    }

    private void OpenAddonDirectory(object sender, RoutedEventArgs e)
    {
        var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var root = Path.Combine(PathUtility.Normalize(AddonDirectoryText.Text), titleId);
        if (!Directory.Exists(root)) root = PathUtility.Normalize(AddonDirectoryText.Text);
        if (Directory.Exists(root)) Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
    }

    private void InstallQueuedContent(object sender, RoutedEventArgs e)
    {
        var queued = AddonSourcesList.Items.Cast<AddonQueueItem>().ToArray();
        var selected = queued.Where(item => item.IsSelected && !item.WrongRegion).ToArray();
        if (selected.Length == 0)
        {
            ShowStatus(queued.Any(item => item.WrongRegion)
                ? "No valid items selected to install. Add or select items matching your RB4 region."
                : "Select at least one valid queued item to install.", true);
            return;
        }
        if (ReplaceInstalledContentCheck.IsChecked != true && selected.All(item => item.IsInstalled))
        {
            ShowStatus("Every selected item is already installed. Uncheck it or enable deliberate reinstall.", true);
            return;
        }
        ContentModeRadio.IsChecked = true;
        StartInstall(sender, e);
    }

    private void UserDirectoryChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        RefreshLibraries();
        RefreshFirmwareModulesStatus();
        if (string.IsNullOrWhiteSpace(AddonDirectoryText.Text) ||
            string.Equals(AddonDirectoryText.Text, _lastAutoAddonDirectory, StringComparison.OrdinalIgnoreCase))
            SetAutoAddonDirectory();
    }

    private void SetAutoAddonDirectory()
    {
        _lastAutoAddonDirectory = ShadPs4Locator.FindAddonDirectory(UserDirectoryText.Text.Trim());
        AddonDirectoryText.Text = _lastAutoAddonDirectory;
    }

    private void RefreshLibraries()
    {
        var current = GameLibraryText.Text;
        var libraries = ShadPs4Locator.FindGameLibraries(UserDirectoryText.Text.Trim());
        if (!string.IsNullOrWhiteSpace(current)) GameLibraryText.Text = current;
        else if (libraries.Count > 0) GameLibraryText.Text = libraries[0];
    }

    private static string? PickFolder(string title, string? initial = null)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial)) dialog.InitialDirectory = initial;
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private void BrowseUserDirectory(object sender, RoutedEventArgs e)
    {
        var value = PickFolder("Choose the shadPS4 user folder", UserDirectoryText.Text);
        if (value is not null) UserDirectoryText.Text = value;
    }

    private void RefreshFirmwareModulesStatus()
    {
        if (FirmwareModulesStatusText is null) return;
        var userDirectory = PathUtility.Normalize(UserDirectoryText.Text);
        var status = FirmwareModuleService.GetStatus(ShadPs4Locator.FindSysModulesDirectory(userDirectory));
        var customModulePath = !Path.GetFullPath(status.Directory).Equals(
            Path.GetFullPath(Path.Combine(userDirectory, "sys_modules")), StringComparison.OrdinalIgnoreCase)
            ? "  •  custom path" : string.Empty;
        var additional = status.AdditionalInstalled > 0
            ? $"  •  {status.AdditionalInstalled:N0} additional .sprx file{(status.AdditionalInstalled == 1 ? string.Empty : "s")}"
            : string.Empty;
        FirmwareModulesStatusText.Text = status.SupportedInstalled == 0
            ? $"No supported modules installed  •  0 of {status.SupportedTotal}{additional}{customModulePath}"
            : $"{status.SupportedInstalled:N0} of {status.SupportedTotal:N0} supported modules installed{additional}{customModulePath}";
        FirmwareModulesStatusText.Foreground = status.SupportedInstalled > 0
            ? (System.Windows.Media.Brush)FindResource("SuccessBrush")
            : (System.Windows.Media.Brush)FindResource("MutedTextBrush");
        FirmwareModulesStatusText.ToolTip = status.MissingSupported.Count == 0
            ? "All currently recognized shadPS4 modules are present.\n" + status.Directory
            : "Active directory: " + status.Directory + "\n\nMissing recognized modules:\n" + string.Join("\n", status.MissingSupported);
        var fonts = FirmwareFontService.GetStatus(ShadPs4Locator.FindFontsDirectory(userDirectory));
        var customFontPath = !Path.GetFullPath(fonts.Directory).Equals(
            Path.GetFullPath(Path.Combine(userDirectory, "fonts")), StringComparison.OrdinalIgnoreCase)
            ? "  •  custom path" : string.Empty;
        FirmwareFontsStatusText.Text = fonts.TotalFiles == 0
            ? "No dumped system fonts installed" + customFontPath
            : $"font: {fonts.FontFiles:N0} file(s)  •  font2: {fonts.Font2Files:N0} file(s){customFontPath}";
        FirmwareFontsStatusText.Foreground = fonts.Complete
            ? (System.Windows.Media.Brush)FindResource("SuccessBrush")
            : (System.Windows.Media.Brush)FindResource("MutedTextBrush");
        FirmwareFontsStatusText.ToolTip = "Active directory: " + fonts.Directory;
    }

    private void ImportFirmwareModules(object sender, RoutedEventArgs e)
    {
        var source = PickFolder("Choose your decrypted PS4 /system/common/lib dump");
        if (source is null) return;
        var importable = FirmwareModuleService.FindImportable(source);
        if (importable.Count == 0)
        {
            ShowStatus("No valid ELF .sprx firmware modules were found in that folder or its subfolders.", true);
            return;
        }

        var userDirectory = PathUtility.Normalize(UserDirectoryText.Text);
        var destination = ShadPs4Locator.FindSysModulesDirectory(userDirectory);
        var confirmation = new ConfirmationWindow(
            "Import firmware modules",
            $"Import {importable.Count:N0} dumped module{(importable.Count == 1 ? string.Empty : "s")}?",
            "Only continue with firmware files dumped from a PlayStation 4 you own. " +
            "Valid .sprx files will be copied to:\n\n" + destination +
            "\n\nExisting files with the same names will be replaced. Other files will not be removed.",
            "Import my dump") { Owner = this };
        if (confirmation.ShowDialog() != true) return;
        if (!EnsureShadPs4Closed("import firmware modules")) return;

        try
        {
            var result = FirmwareModuleService.Import(source, destination);
            RefreshFirmwareModulesStatus();
            var extra = result.Additional > 0 ? $" and {result.Additional:N0} additional module(s)" : string.Empty;
            var skipped = result.SkippedInvalid > 0 ? $" Skipped {result.SkippedInvalid:N0} invalid or encrypted file(s)." : string.Empty;
            ShowStatus($"Imported {result.Recognized:N0} recognized module(s){extra}.{skipped}", false, success: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus("Could not import the firmware modules: " + ex.Message, true);
        }
    }

    private void OpenFirmwareModulesFolder(object sender, RoutedEventArgs e)
    {
        var directory = ShadPs4Locator.FindSysModulesDirectory(PathUtility.Normalize(UserDirectoryText.Text));
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus("Could not open the firmware modules folder: " + ex.Message, true);
        }
    }

    private void OpenFirmwareGuide(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(FirmwareModuleService.OfficialGuideUrl) { UseShellExecute = true });

    private void ImportFirmwareFonts(object sender, RoutedEventArgs e)
    {
        var source = PickFolder("Choose your dumped PS4 font/font2 folder or their parent folder");
        if (source is null) return;
        var preview = FirmwareFontService.Inspect(source);
        if (preview.TotalFiles == 0)
        {
            ShowStatus("No populated font or font2 folder was found. Select the folder itself or a parent containing it.", true);
            return;
        }

        var userDirectory = PathUtility.Normalize(UserDirectoryText.Text);
        var destination = ShadPs4Locator.FindFontsDirectory(userDirectory);
        var found = new List<string>();
        if (preview.FontFiles > 0) found.Add($"font ({preview.FontFiles:N0} files)");
        if (preview.Font2Files > 0) found.Add($"font2 ({preview.Font2Files:N0} files)");
        var confirmation = new ConfirmationWindow(
            "Import PS4 system fonts",
            "Import " + string.Join(" and ", found) + "?",
            "Only continue with font folders dumped from a PlayStation 4 you own. Files will be merged into:\n\n" + destination +
            "\n\nExisting files with the same relative names will be replaced. Other font files will not be removed.",
            "Import my dump") { Owner = this };
        if (confirmation.ShowDialog() != true) return;
        if (!EnsureShadPs4Closed("import PS4 system fonts")) return;

        try
        {
            var result = FirmwareFontService.Import(source, destination);
            RefreshFirmwareModulesStatus();
            ShowStatus($"Imported {result.ImportedFontFiles:N0} font file(s) and {result.ImportedFont2Files:N0} font2 file(s).", false, success: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStatus("Could not import the PS4 system fonts: " + ex.Message, true);
        }
    }

    private void OpenFirmwareFontsFolder(object sender, RoutedEventArgs e)
    {
        var directory = ShadPs4Locator.FindFontsDirectory(PathUtility.Normalize(UserDirectoryText.Text));
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus("Could not open the system fonts folder: " + ex.Message, true);
        }
    }

    private void OpenFirmwareFontGuide(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(FirmwareFontService.OfficialGuideUrl) { UseShellExecute = true });

    private void BrowseShadPs4Install(object sender, RoutedEventArgs e)
    {
        var value = PickFolder("Choose the shadPS4 application folder", ShadPs4InstallText.Text);
        if (value is not null)
        {
            ShadPs4InstallText.Text = value;
            ShadPs4PathSourceText.Text = "Custom application folder selected manually.";
            RefreshEmulatorRollbackStatus();
        }
    }

    private void SelectExistingShadPs4(object sender, RoutedEventArgs e)
    {
        var selected = PickFolder("Select your existing shadPS4 application folder", ShadPs4InstallText.Text);
        if (selected is null) return;
        var applicationDirectory = ShadPs4Locator.FindLauncherDirectory(selected);
        if (applicationDirectory is null)
        {
            ShowStatus("That folder does not contain shadPS4QtLauncher.exe or shadPS4.exe.", true);
            return;
        }

        ShadPs4InstallText.Text = applicationDirectory;
        ShadPs4PathSourceText.Text = "Existing shadPS4 installation selected. This choice will be remembered.";
        UserDirectoryText.Text = ShadPs4Locator.InferUserDirectory(applicationDirectory);
        _lastAutoAddonDirectory = ShadPs4Locator.FindAddonDirectory(UserDirectoryText.Text.Trim());
        AddonDirectoryText.Text = _lastAutoAddonDirectory;
        var libraries = ShadPs4Locator.FindGameLibraries(UserDirectoryText.Text.Trim());
        if (libraries.Count > 0) GameLibraryText.Text = libraries[0];
        RefreshEmulatorRollbackStatus();
        ShowStatus("Existing shadPS4 installation detected. Its configured paths were filled in below.", false, success: true);
    }

    private void UseManagedShadPs4(object sender, RoutedEventArgs e)
    {
        ShadPs4InstallText.Text = OfficialDownloads.DefaultShadPs4Directory;
        ShadPs4PathSourceText.Text = "Using the installer-managed default folder.";
        SavePreferences();
        RefreshEmulatorRollbackStatus();
        ShowStatus("The managed shadPS4 folder is now selected. Existing files were not changed.", false, success: true);
    }

    private void ResetSavedPaths(object sender, RoutedEventArgs e)
    {
        ShadPs4InstallText.Text = OfficialDownloads.DefaultShadPs4Directory;
        ShadPs4PathSourceText.Text = "Using the installer-managed default folder.";
        UserDirectoryText.Text = ShadPs4Locator.DefaultUserDirectory;
        GameLibraryText.Text = PathUtility.Normalize(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "shadPS4 Games"));
        SetAutoAddonDirectory();
        PackageExtractorText.Text = PackageExtractor.FindBundled() ?? string.Empty;
        _detectedGame = null;
        _showUpdatePanel = false;
        _showDeluxePanel = false;
        StandardModeRadio.IsChecked = true;
        SavePreferences();
        UpdateSettingsVisibility();
        ShowStatus("Saved paths were reset. No emulator, game, or add-on files were deleted.", false, success: true);
    }

    private void BrowseGameLibrary(object sender, RoutedEventArgs e)
    {
        var value = PickFolder("Choose the shadPS4 game library", GameLibraryText.Text);
        if (value is not null) GameLibraryText.Text = value;
    }

    private void BrowseAddonDirectory(object sender, RoutedEventArgs e)
    {
        var value = PickFolder("Choose where extracted DLC and custom songs are installed", AddonDirectoryText.Text);
        if (value is null) return;
        var library = PathUtility.Normalize(GameLibraryText.Text);
        if (!string.IsNullOrWhiteSpace(library) &&
            string.Equals(PathUtility.Normalize(value), library, StringComparison.OrdinalIgnoreCase))
        {
            value = Path.Combine(value, "DLC");
            ShowStatus("Used a \\DLC subfolder so DLC stays separate from the base game folder.", false);
        }
        AddonDirectoryText.Text = value;
    }

    private void BrowseBaseSource(object sender, RoutedEventArgs e) => SetFolder(BaseSourceText, "Choose the extracted RB4 base-game folder");
    private void BrowsePatchSource(object sender, RoutedEventArgs e) => SetFolder(PatchSourceText, "Choose the extracted RB4 2.21 update folder");
    private void BrowseDeluxeFolder(object sender, RoutedEventArgs e) => SetFolder(DeluxeSourceText, "Choose the extracted RB4 Deluxe folder");

    private static void SetFolder(TextBox target, string title)
    {
        var value = PickFolder(title, target.Text);
        if (value is not null) target.Text = value;
    }

    private void BrowseDeluxeZip(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose the RB4 Deluxe ZIP", Filter = "ZIP archives (*.zip)|*.zip|All files (*.*)|*.*" };
        if (dialog.ShowDialog() == true) DeluxeSourceText.Text = dialog.FileName;
    }

    private void BrowseBasePackage(object sender, RoutedEventArgs e) => SetPackage(BaseSourceText, "Choose the RB4 base-game PKG");
    private void BrowsePatchPackage(object sender, RoutedEventArgs e) => SetPackage(PatchSourceText, "Choose the RB4 2.21 update PKG");

    private static void SetPackage(TextBox target, string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "PlayStation 4 packages (*.pkg)|*.pkg|All files (*.*)|*.*" };
        if (dialog.ShowDialog() == true) target.Text = dialog.FileName;
    }

    private void BrowsePackageExtractor(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose pkg_extractor.exe",
            Filter = "Package extractor (pkg_extractor.exe)|pkg_extractor.exe|Executables (*.exe)|*.exe"
        };
        if (dialog.ShowDialog() == true) PackageExtractorText.Text = dialog.FileName;
    }

    private void PackageExtractorTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdatePackageExtractorSetupVisibility();
    }

    private void UpdatePackageExtractorSetupVisibility()
    {
        if (PackageExtractorSetupPanel is null) return;
        var path = PathUtility.Normalize(PackageExtractorText.Text);
        PackageExtractorSetupPanel.Visibility = !string.IsNullOrWhiteSpace(path) && File.Exists(path)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ShadPs4InstallTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateShadPs4SetupVisibility();
    }

    private void UpdateShadPs4SetupVisibility()
    {
        if (ShadPs4SetupPanel is null) return;
        var path = PathUtility.Normalize(ShadPs4InstallText.Text);
        ShadPs4SetupPanel.Visibility = !string.IsNullOrWhiteSpace(path) && HasShadPs4Launcher(path)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void AddAddonPackages(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose DLC or custom-song PKGs",
            Filter = "PlayStation 4 packages (*.pkg)|*.pkg|All files (*.*)|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog() != true) return;
        var added = QueueAddonSources(dialog.FileNames);
        ShowStatus($"Added {added} DLC/custom-song PKG{(added == 1 ? string.Empty : "s")} to the queue.", false, success: added > 0);
    }

    private void InstalledSongSelectionChanged(object sender, RoutedEventArgs e) => UpdateInstalledSetlistAction();
    private void UpdateInstalledSetlistAction()
    {
        if (InstalledSetlistsButton is null) return;
        var count = LibrarySetlistSelectionService.Selected(_installedContent).Length;
        InstalledSetlistsButton.Content = count == 0 ? "In-game setlists…" : $"Add to setlist… ({count})";
        InstalledSetlistsButton.ToolTip = count == 0 ? "Expand a package and check songs to add them." : $"Add {count} selected songs, including selections hidden by filters.";
    }

    private void SetlistsClicked(object sender, RoutedEventArgs e)
    {
        if (_detectedGame is not { } game) { ShowStatus("Select an installed RB4 game first.", true); return; }
        new SetlistManagerWindow(game, PathUtility.Normalize(UserDirectoryText.Text), PathUtility.Normalize(AddonDirectoryText.Text), incomingSongs: LibrarySetlistSelectionService.Selected(_installedContent)) { Owner = this }.ShowDialog();
        RefreshInstalledContent();
    }

    private void LinkedFoldersClicked(object sender, RoutedEventArgs e)
    {
        if (_detectedGame is not { } game) { ShowStatus("Select an installed RB4 game first.", true); return; }
        try
        {
            var dialog = new LinkedContentWindow(PathUtility.Normalize(AddonDirectoryText.Text), game.TitleId,
                GameLaunchService.FindSilentExecutable(PathUtility.Normalize(ShadPs4InstallText.Text))) { Owner = this };
            dialog.ShowDialog();
            if (dialog.Changed) RefreshInstalledContent();
        }
        catch (Exception ex) { ShowStatus(ex.Message, true); }
    }

    private void ImportConvertedSongs(object sender, RoutedEventArgs e)
    {
        var game = _detectedGame;
        if (game is null) { ShowStatus("Select an installed RB4 game first.", true); return; }
        var dialog = new SongImportWindow(game, PathUtility.Normalize(UserDirectoryText.Text), PathUtility.Normalize(AddonDirectoryText.Text)) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Imported) { TryDetectInstalledGame(showNotFound: false); RefreshInstalledContent(); }
    }

    private void AddAddonPackageFolder(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder("Choose a folder containing DLC or custom-song PKGs");
        if (folder is null) return;
        try
        {
            var packages = AddonPackageScanner.FindPackages(folder);
            var added = QueueAddonSources(packages);
            ShowStatus(packages.Count == 0
                ? "No .pkg files were found in that folder or its subfolders."
                : $"Found {packages.Count} PKG{(packages.Count == 1 ? string.Empty : "s")}; added {added} new item{(added == 1 ? string.Empty : "s")} to the queue.",
                packages.Count == 0, success: packages.Count > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus("Could not scan that PKG folder: " + ex.Message, true);
        }
    }

    private void AddAddonFolder(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder("Choose an extracted DLC or custom-song folder");
        if (folder is not null) QueueAddonSources([folder]);
    }

    private int QueueAddonSources(IEnumerable<string> sources)
    {
        var added = 0;
        foreach (var source in sources)
        {
            var normalized = PathUtility.Normalize(source);
            if (AddonSourcesList.Items.Cast<AddonQueueItem>().Any(item =>
                    string.Equals(item.Source, normalized, StringComparison.OrdinalIgnoreCase))) continue;
            var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
            AddonSourcesList.Items.Add(AddonContentInspector.Inspect(normalized, titleId, _installedContent));
            added++;
        }
        UpdateQueuedContentSummary();
        return added;
    }

    private void RemoveAddonSources(object sender, RoutedEventArgs e)
    {
        foreach (var item in AddonSourcesList.SelectedItems.Cast<AddonQueueItem>().ToArray())
            AddonSourcesList.Items.Remove(item);
        UpdateQueuedContentSummary();
    }

    private void RefreshQueuedContentStatus()
    {
        if (AddonSourcesList is null) return;
        var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
        var previous = AddonSourcesList.Items.Cast<AddonQueueItem>().ToArray();
        AddonSourcesList.Items.Clear();
        foreach (var oldItem in previous)
        {
            var inspected = AddonContentInspector.Inspect(oldItem.Source, titleId, _installedContent);
            if (!inspected.WrongRegion)
                inspected.IsSelected = oldItem.WrongRegion ? true : oldItem.IsSelected;
            AddonSourcesList.Items.Add(inspected);
        }
        UpdateQueuedContentSummary();
    }

    private void QueuedItemSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || QueuedContentStatusText is null) return;
        UpdateQueuedContentSummary();
    }

    private void ReplaceInstalledContentChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || QueuedContentStatusText is null) return;
        UpdateQueuedContentSummary();
    }

    private void UpdateQueuedContentSummary()
    {
        if (QueuedContentStatusText is null) return;
        var items = AddonSourcesList.Items.Cast<AddonQueueItem>().ToArray();
        var wrongRegion = items.Count(item => item.WrongRegion);
        var installed = items.Count(item => item.IsInstalled);
        var selectedToInstall = items.Count(item =>
            item.IsSelected && !item.WrongRegion && (ReplaceInstalledContentCheck.IsChecked == true || !item.IsInstalled));
        if (installed == 0 && ReplaceInstalledContentCheck.IsChecked == true)
            ReplaceInstalledContentCheck.IsChecked = false;
        ReplaceInstalledContentCheck.Visibility = installed > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Length == 0)
            QueuedContentStatusText.Text = "Drop content here or use the buttons below.";
        else if (wrongRegion > 0)
            QueuedContentStatusText.Text = selectedToInstall > 0
                ? $"{selectedToInstall:N0} valid item(s) selected to install; {wrongRegion:N0} wrong-region item(s) unchecked and skipped."
                : $"{wrongRegion:N0} wrong-region item(s) highlighted in red; no valid items selected to install.";
        else if (installed == 0)
            QueuedContentStatusText.Text = $"{selectedToInstall:N0} of {items.Length:N0} item(s) selected to install; no installed duplicates detected.";
        else if (ReplaceInstalledContentCheck.IsChecked == true)
            QueuedContentStatusText.Text = $"{selectedToInstall:N0} item(s) selected ({installed:N0} installed item(s) will be deliberately reinstalled).";
        else
            QueuedContentStatusText.Text = $"{selectedToInstall:N0} item(s) selected; {installed:N0} installed duplicate(s) will be skipped. Enable reinstall only to repair or replace them.";
    }

    private void RefreshBackups(object sender, RoutedEventArgs e) => RefreshLatestBackup();

    private void RefreshLatestBackup()
    {
        if (BackupsList is null) return;
        var backups = BackupService.FindAll(PathUtility.Normalize(UserDirectoryText.Text));
        _olderBackups = BackupService.FindCleanupCandidates(backups);
        BackupsList.ItemsSource = backups;
        BackupsList.SelectedIndex = backups.Count > 0 ? 0 : -1;
        NoBackupsText.Visibility = backups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var storedBytes = backups.Sum(backup => backup.StoredBytes);
        BackupSummaryText.Text = backups.Count == 0
            ? "No retained backup storage is currently in use."
            : $"{backups.Count:N0} backup(s) use {BackupService.FormatBytes(storedBytes)}. Cleanup keeps the newest backup for each game region.";
        CleanupBackupsButton.IsEnabled = _olderBackups.Count > 0;
        UpdateBackupSelection();
    }

    private void BackupSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateBackupSelection();

    private void UpdateBackupSelection()
    {
        _latestBackup = BackupsList?.SelectedItem as BackupInfo;
        var selected = _latestBackup is not null;
        RestoreLatestBackupButton.IsEnabled = selected;
        OpenBackupFolderButton.IsEnabled = selected;
        VerifyBackupButton.IsEnabled = selected;
        DeleteBackupButton.IsEnabled = selected;
    }

    private async void VerifySelectedBackup(object sender, RoutedEventArgs e)
    {
        if (_latestBackup is null) return;
        var backup = _latestBackup;
        VerifyBackupButton.IsEnabled = false;
        RestoreLatestBackupButton.IsEnabled = false;
        InstallProgressBar.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });
        try
        {
            var result = await BackupService.ValidateAsync(backup, progress, CancellationToken.None);
            ShowStatus(result.Message, !result.IsValid, success: result.IsValid && result.IsCryptographicallyVerified);
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            ShowStatus("Backup verification failed: " + ex.Message, true);
        }
        finally
        {
            InstallProgressBar.Visibility = Visibility.Collapsed;
            UpdateBackupSelection();
        }
    }

    private void OpenBackupFolder(object sender, RoutedEventArgs e)
    {
        if (_latestBackup is null || !Directory.Exists(_latestBackup.Root)) return;
        Process.Start(new ProcessStartInfo(_latestBackup.Root) { UseShellExecute = true });
    }

    private void DeleteSelectedBackup(object sender, RoutedEventArgs e)
    {
        if (_latestBackup is null) return;
        var backup = _latestBackup;
        var confirmation = new ConfirmationWindow(
            "Delete recovery backup",
            "Delete this backup?",
            $"{backup.DisplayTitle}\n{backup.Manifest.Files.Count:N0} affected file(s)\n\nThis removes only the retained backup. It does not change the current Rock Band 4 installation.",
            "Delete backup") { Owner = this };
        if (confirmation.ShowDialog() != true) return;

        try
        {
            BackupService.Delete(backup, PathUtility.Normalize(UserDirectoryText.Text));
            ShowStatus("Recovery backup deleted. The current game installation was not changed.", false, success: true);
        }
        catch (Exception ex)
        {
            ShowStatus("Could not delete the recovery backup: " + ex.Message, true);
        }
        RefreshLatestBackup();
    }

    private void CleanupOlderBackups(object sender, RoutedEventArgs e)
    {
        if (_olderBackups.Count == 0) return;
        var candidates = _olderBackups.ToArray();
        var size = candidates.Sum(backup => backup.StoredBytes);
        var confirmation = new ConfirmationWindow(
            "Clean up recovery backups",
            "Delete older recovery backups?",
            $"This permanently deletes {candidates.Length:N0} older backup(s) using {BackupService.FormatBytes(size)}.\n\nThe newest backup for each game region will be kept. The current Rock Band 4 installation is not changed.",
            "Delete older backups") { Owner = this };
        if (confirmation.ShowDialog() != true) return;

        var deleted = 0;
        try
        {
            var userDirectory = PathUtility.Normalize(UserDirectoryText.Text);
            foreach (var backup in candidates)
            {
                BackupService.Delete(backup, userDirectory);
                deleted++;
            }
            ShowStatus($"Deleted {deleted:N0} older backup(s) and reclaimed approximately {BackupService.FormatBytes(size)}.", false, success: true);
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            ShowStatus($"Cleanup stopped after deleting {deleted:N0} backup(s): {ex.Message}", true);
        }
        RefreshLatestBackup();
    }

    private async void RestoreLatestBackup(object sender, RoutedEventArgs e)
    {
        if (_latestBackup is null) return;
        if (!EnsureShadPs4Closed("restore an installation backup")) return;
        var confirmation = new RestoreBackupWindow(_latestBackup) { Owner = this };
        if (confirmation.ShowDialog() != true) return;

        RestoreLatestBackupButton.IsEnabled = false;
        OpenBackupFolderButton.IsEnabled = false;
        VerifyBackupButton.IsEnabled = false;
        InstallProgressBar.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });

        try
        {
            await BackupService.RestoreAsync(_latestBackup,
                [GameLibraryText.Text, UserDirectoryText.Text, AddonDirectoryText.Text],
                progress, CancellationToken.None);
            InstallProgressBar.Value = 100;
            ShowStatus("Backup restored successfully. Restart shadPS4 so it can rescan the restored files.", false, success: true);
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            CopyErrorButton.Visibility = Visibility.Visible;
            StatusActionsPanel.Visibility = Visibility.Visible;
            ShowStatus("Backup restore failed: " + ex.Message, true);
        }
        finally
        {
            InstallProgressBar.Visibility = Visibility.Collapsed;
            RefreshLatestBackup();
        }
    }

    private void SourceDragOver(object sender, DragEventArgs e)
    {
        var kind = (sender as FrameworkElement)?.Tag as string;
        var paths = GetDroppedPaths(e);
        e.Effects = paths.Length == 1 && IsAllowedSource(paths[0], kind)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropSource(object sender, DragEventArgs e)
    {
        if (sender is not TextBox target) return;
        var paths = GetDroppedPaths(e);
        var kind = target.Tag as string;
        if (paths.Length != 1 || !IsAllowedSource(paths[0], kind))
        {
            var expected = kind == "zip" ? "one ZIP file or extracted folder" : "one PKG file or extracted folder";
            ShowStatus($"Drop {expected} into this field.", true);
            return;
        }

        target.Text = paths[0];
        ShowStatus($"Selected {Path.GetFileName(paths[0].TrimEnd(Path.DirectorySeparatorChar))}.", false, success: true);
    }

    private void AddonDragOver(object sender, DragEventArgs e)
    {
        var paths = GetDroppedPaths(e);
        e.Effects = paths.Length > 0 && paths.All(IsAllowedAddon)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropAddons(object sender, DragEventArgs e)
    {
        var paths = GetDroppedPaths(e);
        if (paths.Length == 0 || paths.Any(path => !IsAllowedAddon(path)))
        {
            ShowStatus("Drop only DLC/custom-song PKGs or extracted folders into the content list.", true);
            return;
        }

        var added = QueueAddonSources(paths);
        ShowStatus(added == 0 ? "Those content sources are already in the queue." : $"Added {added} content source{(added == 1 ? string.Empty : "s")} to the queue.", false, success: added > 0);
    }

    private static string[] GetDroppedPaths(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop)
            ? (string[])e.Data.GetData(DataFormats.FileDrop)
            : [];

    private static bool IsAllowedSource(string path, string? kind) =>
        Directory.Exists(path) || File.Exists(path) && string.Equals(
            Path.GetExtension(path), kind == "zip" ? ".zip" : ".pkg", StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowedAddon(string path) =>
        Directory.Exists(path) || File.Exists(path) &&
        string.Equals(Path.GetExtension(path), ".pkg", StringComparison.OrdinalIgnoreCase);

    private async void DownloadPackageExtractor(object sender, RoutedEventArgs e)
    {
        var cancellation = BeginDownloadOperation();
        if (cancellation is null) return;
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });
        try
        {
            PackageExtractorText.Text = await PackageExtractor.DownloadOfficialAsync(progress, cancellation.Token);
            InstallProgressBar.Value = 100;
            ShowStatus("Official pkg_extractor 1.1 downloaded and SHA-256 verified.", false);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Package-extractor download cancelled. Temporary files were cleaned up.", false);
        }
        catch (Exception ex)
        {
            ShowStatus("Could not download the package extractor: " + ex.Message, true);
        }
        finally
        {
            EndDownloadOperation(cancellation);
        }
    }

    private async void DownloadShadPs4(object sender, RoutedEventArgs e)
    {
        await DownloadManagedShadPs4Async(rb4Compatible: false);
    }

    private async void DownloadRb4ShadPs4(object sender, RoutedEventArgs e)
    {
        await DownloadManagedShadPs4Async(rb4Compatible: true);
    }

    private void InitializeEmulatorReleaseSelectors()
    {
        var automaticRb4 = new EmulatorReleaseSelection(_rb4EmulatorReleaseTag is null
            ? "Latest automatically (recommended)" : $"Pinned {_rb4EmulatorReleaseTag} • Load releases to install", null, _rb4EmulatorReleaseTag);
        var automaticOfficial = new EmulatorReleaseSelection(_officialEmulatorReleaseTag is null
            ? "Latest automatically" : $"Pinned {_officialEmulatorReleaseTag} • Load releases to install", null, _officialEmulatorReleaseTag);
        Rb4EmulatorReleaseCombo.ItemsSource = new[] { automaticRb4 };
        OfficialEmulatorReleaseCombo.ItemsSource = new[] { automaticOfficial };
        Rb4EmulatorReleaseCombo.SelectedIndex = 0;
        OfficialEmulatorReleaseCombo.SelectedIndex = 0;
        UpdateEmulatorDownloadButtons();
    }

    private async void RefreshEmulatorReleases(object sender, RoutedEventArgs e)
    {
        var cancellation = BeginDownloadOperation("Cancel release lookup");
        if (cancellation is null) return;
        RefreshEmulatorReleasesButton.IsEnabled = false;
        try
        {
            ShowStatus("Loading LlysiX and official shadPS4 releases from GitHub", false);
            var rb4Task = OfficialDownloads.GetReleaseOptionsAsync(EmulatorReleaseChannel.LlysixRb4, cancellation.Token);
            var officialTask = OfficialDownloads.GetReleaseOptionsAsync(EmulatorReleaseChannel.Official, cancellation.Token);
            await Task.WhenAll(rb4Task, officialTask);
            _updatingReleaseChoices = true;
            try
            {
                SetReleaseChoices(Rb4EmulatorReleaseCombo, rb4Task.Result, _rb4EmulatorReleaseTag, "Latest automatically (recommended)");
                SetReleaseChoices(OfficialEmulatorReleaseCombo, officialTask.Result, _officialEmulatorReleaseTag, "Latest automatically");
            }
            finally { _updatingReleaseChoices = false; }
            UpdateEmulatorDownloadButtons();
            ShowStatus($"Loaded {rb4Task.Result.Count:N0} LlysiX and {officialTask.Result.Count:N0} official emulator release(s). Select Latest automatically or pin an exact tag.", false, success: true);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Emulator release lookup cancelled.", false);
        }
        catch (Exception ex)
        {
            ShowStatus("Could not load emulator releases: " + ex.Message, true);
        }
        finally
        {
            RefreshEmulatorReleasesButton.IsEnabled = true;
            EndDownloadOperation(cancellation);
        }
    }

    private static void SetReleaseChoices(ComboBox combo, IReadOnlyList<EmulatorReleaseOption> releases, string? selectedTag, string automaticLabel)
    {
        var choices = new[] { new EmulatorReleaseSelection(automaticLabel, null) }
            .Concat(releases.Select(release => new EmulatorReleaseSelection(release.Display, release))).ToList();
        if (selectedTag is not null && !choices.Any(choice => choice.SelectedTag?.Equals(selectedTag, StringComparison.OrdinalIgnoreCase) == true))
            choices.Add(new EmulatorReleaseSelection($"Pinned {selectedTag} • unavailable in release list", null, selectedTag));
        combo.ItemsSource = choices;
        combo.SelectedItem = choices.FirstOrDefault(choice => choice.SelectedTag?.Equals(selectedTag, StringComparison.OrdinalIgnoreCase) == true) ?? choices[0];
    }

    private void EmulatorReleaseSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _updatingReleaseChoices || !IsInitialized) return;
        _rb4EmulatorReleaseTag = (Rb4EmulatorReleaseCombo.SelectedItem as EmulatorReleaseSelection)?.SelectedTag;
        _officialEmulatorReleaseTag = (OfficialEmulatorReleaseCombo.SelectedItem as EmulatorReleaseSelection)?.SelectedTag;
        UpdateEmulatorDownloadButtons();
        SavePreferences();
    }

    private void UpdateEmulatorDownloadButtons()
    {
        if (DownloadRb4ShadPs4Button is null) return;
        UpdateChannelButton(
            DownloadRb4ShadPs4Button,
            Rb4EmulatorReleaseCombo,
            _rb4EmulatorReleaseTag,
            ManagedEmulatorChannel.LlysixRb4,
            OfficialDownloads.Rb4ShadPs4Directory);
        SetupDownloadRb4ShadPs4Button.IsEnabled = _downloadCancellation is null &&
            (_rb4EmulatorReleaseTag is null || (Rb4EmulatorReleaseCombo.SelectedItem as EmulatorReleaseSelection)?.Option is not null);
        UpdateChannelButton(
            DownloadShadPs4Button,
            OfficialEmulatorReleaseCombo,
            _officialEmulatorReleaseTag,
            ManagedEmulatorChannel.Official,
            OfficialDownloads.DefaultShadPs4Directory);
    }

    private void UpdateChannelButton(
        Button button,
        ComboBox combo,
        string? pinnedTag,
        ManagedEmulatorChannel channel,
        string managedRoot)
    {
        var selectedOption = (combo.SelectedItem as EmulatorReleaseSelection)?.Option;
        var canDownload = _downloadCancellation is null && (pinnedTag is null || selectedOption is not null);
        var installedTag = ComponentUpdateService.ReadInstalledEmulatorTag(managedRoot, channel);

        if (selectedOption is not null)
        {
            var sameAsInstalled = !string.IsNullOrWhiteSpace(installedTag) &&
                string.Equals(installedTag, selectedOption.Tag, StringComparison.OrdinalIgnoreCase);
            button.Content = sameAsInstalled ? "Up to date" : string.IsNullOrWhiteSpace(installedTag) ? "Install selected" : "Switch / Install";
            button.IsEnabled = canDownload && !sameAsInstalled;
            return;
        }

        var reportMatch = _componentReport?.Emulator.Channel == channel ? _componentReport.Emulator : null;
        if (reportMatch?.LatestRelease is not null && !string.IsNullOrWhiteSpace(installedTag))
        {
            var isLatest = string.Equals(installedTag, reportMatch.LatestRelease.Tag, StringComparison.OrdinalIgnoreCase);
            button.Content = isLatest ? "Up to date" : "Update";
            button.IsEnabled = canDownload && !isLatest;
            return;
        }

        button.Content = string.IsNullOrWhiteSpace(installedTag) ? "Install selected" : "Check / Update";
        button.IsEnabled = canDownload;
    }

    private EmulatorReleaseOption? SelectedEmulatorRelease(bool rb4Compatible) =>
        ((rb4Compatible ? Rb4EmulatorReleaseCombo : OfficialEmulatorReleaseCombo).SelectedItem as EmulatorReleaseSelection)?.Option;

    private EmulatorRollbackStatus GetEmulatorRollbackStatus() => EmulatorRollbackService.Inspect(
        PathUtility.Normalize(ShadPs4InstallText.Text),
        OfficialDownloads.DefaultShadPs4Directory,
        OfficialDownloads.Rb4ShadPs4Directory);

    private void RefreshEmulatorRollbackStatus()
    {
        if (EmulatorRollbackPanel is null) return;
        var status = GetEmulatorRollbackStatus();
        EmulatorRollbackPanel.Visibility = status.IsManaged ? Visibility.Visible : Visibility.Collapsed;
        if (!status.IsManaged) return;

        var channel = status.Channel == ManagedEmulatorChannel.LlysixRb4 ? "LlysiX RB4" : "official shadPS4";
        var safety = status.Channel == ManagedEmulatorChannel.LlysixRb4
            ? "The newest RB4 portable profile stays active when builds are swapped."
            : "The replaced build stays available so the restore can be undone.";
        EmulatorRollbackStatusText.Text = status.Available
            ? $"{channel}: current {status.CurrentVersion}; previous {status.PreviousVersion}. {safety}"
            : $"No previous {channel} build is available yet. The next successful managed update will preserve one here.";
        RestorePreviousEmulatorButton.IsEnabled = status.Available && _downloadCancellation is null && _cancellation is null;
    }

    private async void RestorePreviousEmulator(object sender, RoutedEventArgs e)
    {
        var status = GetEmulatorRollbackStatus();
        if (!status.Available)
        {
            RefreshEmulatorRollbackStatus();
            ShowStatus("No valid previous managed emulator build is available.", true);
            return;
        }

        var channel = status.Channel == ManagedEmulatorChannel.LlysixRb4 ? "LlysiX RB4" : "official shadPS4";
        var profileNote = status.Channel == ManagedEmulatorChannel.LlysixRb4
            ? "\n\nYour newest portable user profile, settings, and saves will stay active."
            : string.Empty;
        var confirmation = new ConfirmationWindow(
            "Restore previous emulator",
            $"Restore the previous {channel} build?",
            $"Current: {status.CurrentVersion}\nRestore: {status.PreviousVersion}{profileNote}\n\nThe current build will be retained, so this action can be undone by restoring again.",
            "Restore previous build") { Owner = this };
        if (confirmation.ShowDialog() != true) return;
        if (!EnsureShadPs4Closed("restore the previous managed shadPS4 build")) return;

        var cancellation = BeginDownloadOperation("Cancel rollback");
        if (cancellation is null) return;
        try
        {
            InstallProgressBar.Value = 20;
            ShowStatus("Validating the current and previous emulator builds", false);
            var result = await Task.Run(() => EmulatorRollbackService.Restore(
                ShadPs4InstallText.Text,
                OfficialDownloads.DefaultShadPs4Directory,
                OfficialDownloads.Rb4ShadPs4Directory,
                cancellation.Token), cancellation.Token);
            ShadPs4InstallText.Text = result.ApplicationDirectory;
            if (result.Channel == ManagedEmulatorChannel.LlysixRb4)
            {
                UserDirectoryText.Text = ManagedEmulatorProfile.GetPortableUserDirectory(result.ApplicationDirectory);
                SetAutoAddonDirectory();
            }
            ShadPs4PathSourceText.Text = result.Channel == ManagedEmulatorChannel.LlysixRb4
                ? "Restored installer-managed LlysiX RB4 build with its newest isolated portable profile."
                : "Restored the previous installer-managed official shadPS4 build.";
            InstallProgressBar.Value = 100;
            SavePreferences();
            RefreshDesktopShortcuts(showSuccess: false);
            TryDetectInstalledGame(showNotFound: false);
            ShowStatus($"Restored {channel} {result.RestoredVersion}. {result.RetainedVersion} remains available as the rollback build.", false, success: true);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Emulator rollback cancelled before any folders were changed.", false);
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            ShowStatus("Could not restore the previous emulator build: " + ex.Message, true);
        }
        finally
        {
            EndDownloadOperation(cancellation);
            RefreshEmulatorRollbackStatus();
        }
    }

    private async Task DownloadManagedShadPs4Async(bool rb4Compatible)
    {
        if (!EnsureShadPs4Closed("update the managed shadPS4 application")) return;
        var cancellation = BeginDownloadOperation();
        if (cancellation is null) return;
        var previousUserDirectory = PathUtility.Normalize(UserDirectoryText.Text);
        var destination = rb4Compatible
            ? OfficialDownloads.Rb4ShadPs4Directory
            : OfficialDownloads.DefaultShadPs4Directory;
        ShadPs4InstallText.Text = destination;
        ShadPs4PathSourceText.Text = rb4Compatible
            ? "Using the separate managed folder for the tested RB4-compatible build."
            : "Using the managed folder for the latest official shadPS4 release.";
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });
        try
        {
            Rb4ShadPs4DownloadResult? rb4Result = null;
            if (rb4Compatible)
            {
                rb4Result = await OfficialDownloads.DownloadRb4ShadPs4Async(destination, SelectedEmulatorRelease(true), progress, cancellation.Token);
                ShadPs4InstallText.Text = rb4Result.Directory;
                var profile = await ManagedEmulatorProfile.PreparePortableUserAsync(
                    rb4Result.Directory, previousUserDirectory, progress, cancellation.Token);
                UserDirectoryText.Text = profile.UserDirectory;
                SetAutoAddonDirectory();
            }
            else
            {
                ShadPs4InstallText.Text = await OfficialDownloads.DownloadShadPs4Async(destination, SelectedEmulatorRelease(false), progress, cancellation.Token);
                if (_isFirstRun)
                {
                    UserDirectoryText.Text = ShadPs4Locator.InferUserDirectory(ShadPs4InstallText.Text);
                    SetAutoAddonDirectory();
                }
            }
            SavePreferences();
            TryDetectInstalledGame(showNotFound: false);
            RefreshDesktopShortcuts(showSuccess: false);
            _ = CheckComponentsPassiveAsync();
            var selectedVersion = SelectedEmulatorRelease(rb4Compatible)?.Tag;
            var message = !rb4Compatible
                ? $"Official shadPS4 {(selectedVersion ?? "latest")} downloaded and extracted successfully."
                : rb4Result!.Downloaded
                    ? $"RB4-compatible shadPS4 {rb4Result.Version} downloaded, SHA-256 verified, and installed successfully."
                    : $"RB4-compatible shadPS4 is already up to date ({rb4Result.Version}).";
            if (rb4Compatible)
                message += " It uses an isolated portable user profile beside the LlysiX launcher.";
            if (rb4Result?.UsedPinnedFallback == true)
                message += " The pinned known-good release was used because the latest release could not be verified.";
            RefreshEmulatorRollbackStatus();
            ShowStatus(message, false, success: true);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("shadPS4 download cancelled. Temporary files were cleaned up.", false);
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not download {(rb4Compatible ? "the RB4-compatible" : "official")} shadPS4 build: {ex.Message}", true);
        }
        finally
        {
            EndDownloadOperation(cancellation);
        }
    }

    private async void DownloadDeluxe(object sender, RoutedEventArgs e)
    {
        var cancellation = BeginDownloadOperation();
        if (cancellation is null) return;
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
        });
        try
        {
            DeluxeSourceText.Text = await OfficialDownloads.DownloadDeluxeAsync(progress, cancellation.Token);
            ShowStatus("Official RB4 Deluxe downloaded, extracted, and selected.", false, success: true);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("RB4 Deluxe download cancelled. Temporary files were cleaned up.", false);
        }
        catch (Exception ex)
        {
            ShowStatus("Could not download RB4 Deluxe: " + ex.Message, true);
        }
        finally
        {
            EndDownloadOperation(cancellation);
        }
    }

    private InstallRequest BuildRequest()
    {
        var titleId = EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084";
        var mode = ContentModeRadio.IsChecked == true
            ? InstallMode.Content
            : DeluxeModeRadio.IsChecked == true ? InstallMode.Deluxe : InstallMode.Standard;
        var contentUnlocked = _detectedGame is not null;
        var queuedContent = AddonSourcesList.Items.Cast<AddonQueueItem>().ToArray();
        var canInstallQueuedContent = mode == InstallMode.Content && contentUnlocked;
        _lastSkippedContentCount = !canInstallQueuedContent || ReplaceInstalledContentCheck.IsChecked == true
            ? 0 : queuedContent.Count(item => item.IsSelected && !item.WrongRegion && item.IsInstalled);
        return new InstallRequest(
            mode,
            PathUtility.Normalize(UserDirectoryText.Text),
            PathUtility.Normalize(GameLibraryText.Text),
            mode == InstallMode.Content ? null : EmptyToNull(PathUtility.Normalize(BaseSourceText.Text)),
            EmptyToNull(PathUtility.Normalize(PatchSourceText.Text)),
            mode == InstallMode.Deluxe ? EmptyToNull(PathUtility.Normalize(DeluxeSourceText.Text)) : null,
            EmptyToNull(PathUtility.Normalize(PackageExtractorText.Text)),
            PathUtility.Normalize(AddonDirectoryText.Text),
            !canInstallQueuedContent
                ? []
                : queuedContent
                    .Where(item => item.IsSelected && !item.WrongRegion && (ReplaceInstalledContentCheck.IsChecked == true || !item.IsInstalled))
                    .Select(item => PathUtility.Normalize(item.Source)).ToArray(),
            titleId,
            (_installedContentVisible ? ContentBackupCheck.IsChecked : BackupCheck.IsChecked) == true,
            ManagedEmulatorProfile.Detect(ShadPs4InstallText.Text),
            ReplaceInstalledContentCheck.IsChecked == true);
    }

    private void ShowCompatibilityReport(object sender, RoutedEventArgs e)
    {
        var request = BuildRequest();
        var report = CompatibilityReportService.Analyze(request, _installedContent, _detectedGame?.DeluxeInstalled == true);
        if (report.Items.Count == 0)
        {
            ShowStatus("Queue a game, update, Deluxe, DLC, or custom-song source before opening the compatibility report.", true);
            return;
        }
        new CompatibilityReportWindow(report) { Owner = this }.ShowDialog();
    }

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async void StartInstall(object sender, RoutedEventArgs e)
    {
        if (!EnsureShadPs4Closed("change Rock Band 4 files")) return;
        if (NormalizePathFields())
        {
            SavePreferences();
            ShowStatus("One or more malformed paths were repaired. Review the corrected paths, then click Review & Install again.", true);
            return;
        }
        SavePreferences();
        var request = BuildRequest();
        var validation = _installer.Validate(request);
        if (!validation.IsValid)
        {
            ShowStatus("Please fix the following:\n• " + string.Join("\n• ", validation.Errors), true);
            return;
        }

        var disk = GetDiskSpaceEstimate(request);
        if (disk is { } space && space.Free < space.Required)
        {
            ShowStatus($"Not enough free space on the game-library drive. {FormatBytes(space.Free)} is available, but approximately {FormatBytes(space.Required)} is required.", true);
            return;
        }

        var actionName = request.Mode switch
        {
            InstallMode.Deluxe => "RB4 Deluxe",
            InstallMode.Content => "additional RB4 content",
            _ => "standard RB4"
        };
        var gameFolder = Path.Combine(request.GameLibrary, request.TitleId);
        var updateFolder = request.PatchSource is null
            ? null : Path.Combine(request.GameLibrary, request.TitleId + "-patch");
        var addonFolder = request.AddonSources.Count == 0
            ? null : Path.Combine(request.AddonDirectory, request.TitleId);
        var preflight = BuildPreflightSummary(request);
        var review = new ReviewWindow(actionName, request.TitleId, gameFolder, updateFolder,
            addonFolder, request.AddonSources.Count, validation.Warnings, preflight) { Owner = this };
        if (review.ShowDialog() != true) return;

        await ExecuteInstallAsync(request, gameFolder);
    }

    private async Task ExecuteInstallAsync(InstallRequest request, string gameFolder)
    {
        _installationLog?.Dispose();
        _installationLog = null;
        _lastErrorDetails = null;
        CopyErrorButton.Visibility = Visibility.Collapsed;
        try
        {
            _installationLog = new InstallationLog(request);
            StatusActionsPanel.Visibility = Visibility.Visible;
            OpenLogButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            StatusActionsPanel.Visibility = Visibility.Collapsed;
            Debug.WriteLine("Could not create installation log: " + ex);
        }

        SetInstalling(true);
        _cancellation = new CancellationTokenSource();
        var completed = false;
        var outcome = new InstallOutcome(0, 0);
        var progress = new Progress<InstallProgress>(value =>
        {
            InstallProgressBar.Value = value.Percent;
            ShowStatus(value.Message, false);
            _installationLog?.Write($"{value.Percent:0.0}%  {value.Message}");
        });

        try
        {
            outcome = await _installer.InstallAsync(request, progress, _cancellation.Token);
            _installationLog?.Write("Installation completed successfully.");
            ShowStatus("Installation complete. Restart shadPS4 so it can rescan the installed content.", false, success: true);
            completed = true;
        }
        catch (OperationCanceledException)
        {
            _installationLog?.Write("Installation cancelled by the user.");
            ShowStatus("Installation cancelled. File changes were rolled back and the previous installation was restored.", true);
        }
        catch (Exception ex)
        {
            _lastErrorDetails = ex.ToString();
            _installationLog?.Write(ex);
            StatusActionsPanel.Visibility = Visibility.Visible;
            CopyErrorButton.Visibility = Visibility.Visible;
            ShowStatus("Installation failed: " + ex.Message, true);
        }
        finally
        {
            _cancellation?.Dispose();
            _cancellation = null;
            SetInstalling(false);
            RefreshInstallationRecovery();
        }

        if (completed)
        {
            string details;
            if (request.Mode == InstallMode.Content)
            {
                var installed = new List<string>();
                if (request.PatchSource is not null) installed.Add("the selected update");
                if (outcome.InstalledContentCount > 0) installed.Add($"{outcome.InstalledContentCount} additional-content item(s)");
                var skipped = _lastSkippedContentCount + outcome.SkippedExistingContentCount;
                details = installed.Count > 0 ? "Installed successfully: " + string.Join(" and ", installed) + "." : "No new content needed to be installed.";
                if (skipped > 0) details += $" {skipped:N0} already-installed item(s) were skipped.";
            }
            else details = request.AddonSources.Count > 0
                    ? $"Rock Band 4 and {request.AddonSources.Count} additional-content item(s) were installed successfully."
                    : "Rock Band 4 was installed successfully.";
            var completion = new CompletionWindow(details, gameFolder) { Owner = this };
            completion.ShowDialog();
            TryDetectInstalledGame(showNotFound: false);
            if (_installedContentVisible) RefreshInstalledContent();
            RefreshDesktopShortcuts(showSuccess: false);
            _ = CheckComponentsPassiveAsync();
        }
    }

    private CancellationTokenSource? BeginDownloadOperation(string cancelLabel = "Cancel download")
    {
        if (_downloadCancellation is not null || _cancellation is not null)
        {
            ShowStatus("Another install or download operation is already active.", true);
            return null;
        }

        _downloadCancellation = new CancellationTokenSource();
        DownloadShadPs4Button.IsEnabled = false;
        DownloadRb4ShadPs4Button.IsEnabled = false;
        SetupDownloadRb4ShadPs4Button.IsEnabled = false;
        DownloadDeluxeButton.IsEnabled = false;
        DownloadExtractorButton.IsEnabled = false;
        SetupDownloadExtractorButton.IsEnabled = false;
        CheckForUpdatesButton.IsEnabled = false;
        InstallAppUpdateButton.IsEnabled = false;
        InstallButton.IsEnabled = false;
        InstallQueuedContentButton.IsEnabled = false;
        RestorePreviousEmulatorButton.IsEnabled = false;
        CancelButton.Content = cancelLabel;
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        InstallProgressBar.Visibility = Visibility.Visible;
        return _downloadCancellation;
    }

    private void EndDownloadOperation(CancellationTokenSource cancellation)
    {
        if (!ReferenceEquals(_downloadCancellation, cancellation)) return;
        cancellation.Dispose();
        _downloadCancellation = null;
        UpdateEmulatorDownloadButtons();
        DownloadDeluxeButton.IsEnabled = true;
        DownloadExtractorButton.IsEnabled = true;
        SetupDownloadExtractorButton.IsEnabled = true;
        CheckForUpdatesButton.IsEnabled = !_checkingForAppUpdates;
        InstallAppUpdateButton.IsEnabled = _latestAppRelease is not null;
        InstallButton.IsEnabled = true;
        InstallQueuedContentButton.IsEnabled = true;
        CancelButton.Content = "Cancel";
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Collapsed;
        InstallProgressBar.Visibility = Visibility.Collapsed;
        RefreshEmulatorRollbackStatus();
    }

    private void CancelInstall(object sender, RoutedEventArgs e)
    {
        CancelButton.Content = "Cancelling…";
        CancelButton.IsEnabled = false;
        if (_downloadCancellation is not null) _downloadCancellation.Cancel();
        else _cancellation?.Cancel();
    }

    private void OpenInstallLog(object sender, RoutedEventArgs e)
    {
        if (_installationLog is null || !File.Exists(_installationLog.Path)) return;
        Process.Start(new ProcessStartInfo(_installationLog.Path) { UseShellExecute = true });
    }

    private void CopyErrorDetails(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastErrorDetails)) return;
        Clipboard.SetText(_lastErrorDetails);
        ShowStatus("Error details copied. The complete installation log is also available.", false, success: true);
    }

    private void SetInstalling(bool installing)
    {
        InstallButton.IsEnabled = true;
        InstallButton.Visibility = installing || _installedContentVisible ? Visibility.Collapsed : Visibility.Visible;
        InstallQueuedContentButton.IsEnabled = !installing;
        HealthButton.IsEnabled = !installing;
        SettingsButton.IsEnabled = !installing;
        CreditsButton.IsEnabled = !installing;
        CancelButton.Visibility = installing ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Content = "Cancel";
        CancelButton.IsEnabled = true;
        InstallProgressBar.Visibility = installing ? Visibility.Visible : Visibility.Collapsed;
        if (installing) InstallProgressBar.Value = 0;
        else UpdateSettingsVisibility();
    }

    private void ShowStatus(string message, bool error, bool success = false)
    {
        StatusPanel.Visibility = Visibility.Visible;
        if (success)
        {
            StatusPanel.Background = (System.Windows.Media.Brush)FindResource("SuccessPanelBrush");
            StatusPanel.BorderBrush = (System.Windows.Media.Brush)FindResource("SuccessBorderBrush");
        }
        else if (error)
        {
            StatusPanel.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(39, 20, 25));
            StatusPanel.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(152, 47, 67));
        }
        else
        {
            StatusPanel.Background = (System.Windows.Media.Brush)FindResource("PanelBrush");
            StatusPanel.BorderBrush = (System.Windows.Media.Brush)FindResource("PanelBorderBrush");
        }
        StatusText.Text = message;
    }

    private void OpenLink(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private void CreateDesktopShortcuts(object sender, RoutedEventArgs e)
    {
        SavePreferences();
        RefreshDesktopShortcuts(showSuccess: true);
    }

    private void OpenDesktopFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(DesktopShortcutService.DesktopDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowStatus("Could not open the Desktop folder: " + ex.Message, true);
        }
    }

    private void RefreshDesktopShortcuts(bool showSuccess)
    {
        var createLauncher = LauncherShortcutCheck.IsChecked == true;
        var createGame = GameShortcutCheck.IsChecked == true;
        if (!createLauncher && !createGame)
        {
            if (showSuccess) ShowStatus("Select at least one desktop shortcut to create.", true);
            return;
        }

        var created = new List<string>();
        var errors = new List<string>();
        var launcher = ShadPs4Locator.FindLauncherExecutable(ShadPs4InstallText.Text.Trim());
        if (launcher is null)
        {
            errors.Add("Select or download a valid shadPS4 application first");
        }
        else
        {
            if (createLauncher)
            {
                try
                {
                    DesktopShortcutService.CreateLauncherShortcut(launcher);
                    created.Add("RB4 shadPS4");
                }
                catch (Exception ex) { errors.Add("Launcher shortcut: " + ex.Message); }
            }

            if (createGame)
            {
                var preferredTitle = EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084";
                var game = _detectedGame ?? ShadPs4Locator
                    .FindInstalledGames(UserDirectoryText.Text.Trim(), EmptyToNull(GameLibraryText.Text))
                    .FirstOrDefault(value => value.TitleId == preferredTitle);
                if (game is null)
                {
                    errors.Add("Install or detect Rock Band 4 before creating its direct-launch shortcut");
                }
                else
                {
                    try
                    {
                        DesktopShortcutService.CreateGameShortcut(
                            launcher, Path.Combine(game.GameLibrary, game.TitleId));
                        created.Add("Rock Band 4 direct launch");
                    }
                    catch (Exception ex) { errors.Add("Game shortcut: " + ex.Message); }
                }
            }
        }

        if (!showSuccess) return;
        if (errors.Count > 0)
        {
            var prefix = created.Count > 0 ? $"Created {string.Join(" and ", created)}, but:\n\n" : string.Empty;
            ShowStatus(prefix + "• " + string.Join("\n• ", errors), true);
        }
        else
        {
            ShowStatus($"Created or refreshed {string.Join(" and ", created)} on the Desktop.", false, success: true);
        }
    }

    private void SavePreferences()
    {
        if (_initializing) return;
        try
        {
            NormalizePathFields();
            var previous = PreferencesService.Load();
            PreferencesService.Save(new InstallerPreferences(
                EmptyToNull(ShadPs4InstallText.Text),
                EmptyToNull(UserDirectoryText.Text),
                EmptyToNull(GameLibraryText.Text),
                EmptyToNull(AddonDirectoryText.Text),
                EmptyToNull(PackageExtractorText.Text),
                EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084",
                LauncherShortcutCheck.IsChecked == true,
                GameShortcutCheck.IsChecked == true,
                AutoCheckForUpdatesCheck.IsChecked == true,
                _rb4EmulatorReleaseTag,
                _officialEmulatorReleaseTag,
                previous?.LauncherMenuScale ?? 1.0,
                previous?.LauncherIconScale ?? 1.0,
                AutoCheckComponentUpdatesCheck.IsChecked == true));
            if (ManagedEmulatorProfile.IsLlysixRb4(ShadPs4InstallText.Text))
                ShadPs4ManagedConfig.SetPaths(
                    UserDirectoryText.Text,
                    EmptyToNull(GameLibraryText.Text),
                    EmptyToNull(AddonDirectoryText.Text));
        }
        catch (Exception ex)
        {
            ShowStatus("Could not save installer settings: " + ex.Message, true);
        }
    }

    private bool NormalizePathFields()
    {
        var changed = false;
        foreach (var textBox in new[]
        {
            ShadPs4InstallText, UserDirectoryText, GameLibraryText, AddonDirectoryText,
            PackageExtractorText, BaseSourceText, PatchSourceText, DeluxeSourceText
        })
        {
            var normalized = PathUtility.Normalize(textBox.Text);
            if (string.Equals(textBox.Text, normalized, StringComparison.Ordinal)) continue;
            textBox.Text = normalized;
            changed = true;
        }

        for (var index = 0; index < AddonSourcesList.Items.Count; index++)
        {
            if (AddonSourcesList.Items[index] is not AddonQueueItem item) continue;
            var original = item.Source;
            var normalized = PathUtility.Normalize(original);
            if (string.Equals(original, normalized, StringComparison.Ordinal)) continue;
            var titleId = _detectedGame?.TitleId ?? (EuTitleRadio.IsChecked == true ? "CUSA02901" : "CUSA02084");
            var inspected = AddonContentInspector.Inspect(normalized, titleId, _installedContent);
            if (!inspected.WrongRegion)
                inspected.IsSelected = item.WrongRegion ? true : item.IsSelected;
            AddonSourcesList.Items[index] = inspected;
            changed = true;
        }
        return changed;
    }

    private IReadOnlyList<string> BuildPreflightSummary(InstallRequest request)
    {
        var results = new List<string>();
        var launcherFound = HasShadPs4Launcher(ShadPs4InstallText.Text);
        results.Add(launcherFound ? "✓ shadPS4 application found" : "! shadPS4 application not found; game files can still be prepared");
        results.Add(request.EmulatorProfile == ShadPs4Profile.LlysixRb4
            ? "✓ LlysiX RB4 profile: isolated user data and root GoldHEN layout"
            : "✓ Standard shadPS4 profile: existing user-data layout preserved");
        if (_lastSkippedContentCount > 0)
            results.Add($"✓ {_lastSkippedContentCount:N0} already-installed content item(s) will be skipped");

        var gameVersion = _detectedGame?.Version is { Length: > 0 } version ? $" v{version}" : string.Empty;
        results.Add(_detectedGame is null
            ? $"✓ Target region: {request.TitleId} (new installation)"
            : $"✓ Installed game detected: {_detectedGame.TitleId}{gameVersion}; {_detectedGame.AddonCount:N0} add-on(s)");

        var packageCount = new[] { request.BaseGameSource, request.PatchSource }
            .Where(PackageExtractor.IsPackage).Count() + request.AddonSources.Count(PackageExtractor.IsPackage);
        results.Add(packageCount == 0
            ? "✓ PKG extractor not required for the selected sources"
            : $"✓ PKG extractor ready for {packageCount} package{(packageCount == 1 ? string.Empty : "s")}");

        var sourceCount = new[] { request.BaseGameSource, request.PatchSource, request.DeluxeSource }
            .Count(source => !string.IsNullOrWhiteSpace(source)) + request.AddonSources.Count;
        results.Add($"✓ {sourceCount} installation source{(sourceCount == 1 ? string.Empty : "s")} validated for {request.TitleId}");

        var disk = GetDiskSpaceEstimate(request);
        if (disk is { } space)
        {
            results.Add(space.Free >= space.Required
                ? $"✓ Disk space: {FormatBytes(space.Free)} free ({FormatBytes(space.Required)} estimated minimum)"
                : $"! Low disk space: {FormatBytes(space.Free)} free; approximately {FormatBytes(space.Required)} may be required");
        }
        else
        {
            results.Add("! Available disk space could not be determined");
        }
        return results;
    }

    private static bool HasShadPs4Launcher(string directory)
    {
        if (!Directory.Exists(directory)) return false;
        try
        {
            return File.Exists(Path.Combine(directory, "shadPS4QtLauncher.exe")) ||
                   File.Exists(Path.Combine(directory, "shadPS4.exe")) ||
                   Directory.EnumerateFiles(directory, "shadPS4*.exe", SearchOption.AllDirectories).Any();
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private bool EnsureShadPs4Closed(string action)
    {
        var running = ShadPs4ProcessGuard.FindRunning();
        if (running.Count == 0) return true;
        ShowStatus($"Close {string.Join(" and ", running)} before trying to {action}, then try again.", true);
        return false;
    }

    private static (long Free, long Required)? GetDiskSpaceEstimate(InstallRequest request)
    {
        try
        {
            var root = Path.GetPathRoot(request.GameLibrary);
            if (string.IsNullOrWhiteSpace(root)) return null;
            var free = new DriveInfo(root).AvailableFreeSpace;
            var fileSources = new[] { request.BaseGameSource, request.PatchSource, request.DeluxeSource }
                .Concat(request.AddonSources)
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .ToArray();
            var pkgBytes = fileSources
                .Where(PackageExtractor.IsPackage)
                .Sum(path => new FileInfo(path!).Length);
            var archiveBytes = fileSources
                .Where(path => !PackageExtractor.IsPackage(path))
                .Sum(path => new FileInfo(path!).Length);
            // Unpacked PKGs occupy both staging and destination simultaneously on GameLibrary, plus container overhead.
            var peakBytes = (long)(pkgBytes * 3.2) + (long)(archiveBytes * 2.2);
            var required = Math.Max(512L * 1024 * 1024, peakBytes);
            return (free, required);
        }
        catch (Exception) { return null; }
    }

    private static string FormatBytes(long bytes) => $"{bytes / 1024d / 1024d / 1024d:0.0} GB";

    private void RefreshSaveGamesSummary()
    {
        var userDir = UserDirectoryText.Text.Trim();
        if (string.IsNullOrWhiteSpace(userDir) || !Directory.Exists(userDir))
        {
            SaveGamesSummaryText.Text = "Select an existing shadPS4 user folder to inspect or back up Rock Band 4 saves.";
            ExportSavesMainButton.IsEnabled = false;
            return;
        }

        var summary = SaveDataService.InspectSaves(userDir);
        if (summary.TitleFolderCount == 0)
        {
            SaveGamesSummaryText.Text = "No Rock Band 4 saves found in this user folder yet. Import from another shadPS4 folder or .zip.";
            ExportSavesMainButton.IsEnabled = false;
        }
        else
        {
            SaveGamesSummaryText.Text = $"{summary.FileCount:N0} save file(s) found for {string.Join(", ", summary.TitleIds)}.";
            ExportSavesMainButton.IsEnabled = true;
        }
    }

    private async void ImportSaveFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select a shadPS4 user, savedata, or Title ID folder"
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunMainSaveImportAsync(dialog.FolderName);
    }

    private async void ImportSaveZip(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select an exported Rock Band 4 saves .zip",
            Filter = "Zip archives (*.zip)|*.zip|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunMainSaveImportAsync(dialog.FileName);
    }

    private async Task RunMainSaveImportAsync(string sourcePath)
    {
        var userDir = UserDirectoryText.Text.Trim();
        if (string.IsNullOrWhiteSpace(userDir))
            userDir = ShadPs4Locator.DefaultUserDirectory;

        try
        {
            var (files, titles) = await SaveDataService.ImportSavesAsync(sourcePath, userDir);
            RefreshSaveGamesSummary();
            ShowStatus($"Imported {files:N0} save file(s) for {string.Join(", ", titles)}. Any previous saves were backed up.", error: false);
        }
        catch (Exception ex)
        {
            ShowStatus("Save import failed: " + ex.Message, true);
        }
    }

    private async void ExportSaveZip(object sender, RoutedEventArgs e)
    {
        var userDir = UserDirectoryText.Text.Trim();
        if (string.IsNullOrWhiteSpace(userDir) || !Directory.Exists(userDir))
        {
            ShowStatus("Select a valid shadPS4 user folder first.", true);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Rock Band 4 saves",
            Filter = "Zip archive (*.zip)|*.zip",
            FileName = $"rb4-saves-{DateTime.Now:yyyy-MM-dd}.zip"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var count = await SaveDataService.ExportSavesAsync(userDir, dialog.FileName);
            ShowStatus($"Exported {count:N0} save file(s) to {Path.GetFileName(dialog.FileName)}.", error: false);
        }
        catch (Exception ex)
        {
            ShowStatus("Save export failed: " + ex.Message, true);
        }
    }

    private ComponentUpdateReport? _componentReport;

    private async Task CheckComponentsPassiveAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var report = await ComponentUpdateService.CheckAllAsync(
                ShadPs4InstallText.Text.Trim(),
                UserDirectoryText.Text.Trim(),
                _detectedGame,
                checkApp: false,
                checkComponents: true,
                cts.Token);
            ApplyMainComponentReport(report, showCheckSummaryBanner: true);

            var updates = new List<string>();
            if (report.Emulator.UpdateAvailable) updates.Add($"shadPS4 ({report.Emulator.LatestRelease?.Tag})");
            if (report.Rb4dx.UpdateAvailable) updates.Add($"RB4DX ({report.Rb4dx.LatestCommit})");
            if (updates.Count > 0)
                ShowStatus($"Updates available: {string.Join(", ", updates)}.", error: false);
        }
        catch { }
    }

    private async void CheckComponentsClicked(object sender, RoutedEventArgs e)
    {
        CheckComponentsButton.IsEnabled = false;
        CheckMaintenanceUpdatesButton.IsEnabled = false;
        ComponentUpdatesSummaryText.Text = "Checking GitHub for shadPS4 fork and RB4 Deluxe updates...";
        DeluxeMaintenanceForkText.Text = "Checking GitHub...";
        DeluxeMaintenanceRb4dxText.Text = "Checking GitHub...";
        MaintenanceUpdateBanner.Visibility = Visibility.Collapsed;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var report = await ComponentUpdateService.CheckAllAsync(
                ShadPs4InstallText.Text.Trim(),
                UserDirectoryText.Text.Trim(),
                _detectedGame,
                checkApp: false,
                checkComponents: true,
                cts.Token);
            ApplyMainComponentReport(report, showCheckSummaryBanner: true);
        }
        catch (Exception ex)
        {
            ComponentUpdatesSummaryText.Text = "Check failed: " + ex.Message;
            DeluxeMaintenanceForkText.Text = "Check failed";
            DeluxeMaintenanceRb4dxText.Text = "Check failed";
            SetMaintenanceBanner("Could not check for updates: " + ex.Message, isWarning: true);
        }
        finally
        {
            CheckComponentsButton.IsEnabled = true;
            CheckMaintenanceUpdatesButton.IsEnabled = true;
        }
    }

    private void ApplyMainComponentReport(ComponentUpdateReport report, bool showCheckSummaryBanner = false)
    {
        _componentReport = report;
        var emuLatest = report.Emulator.LatestRelease?.Tag
            ?? (report.Emulator.Error is not null ? "check failed" : "not checked yet");
        var emuText = report.Emulator.Channel == ManagedEmulatorChannel.None
            ? "not configured"
            : report.Emulator.UpdateAvailable
                ? $"{report.Emulator.InstalledTag ?? "installed"} → {emuLatest} (update available)"
                : $"{report.Emulator.InstalledTag ?? "untracked"} (latest: {emuLatest})";

        var dxLatest = report.Rb4dx.LatestCommit
            ?? (report.Rb4dx.Error is not null ? "check failed" : "not checked yet");
        var dxInstalledLabel = !report.Rb4dx.DeluxeInstalled
            ? "not installed"
            : !string.IsNullOrWhiteSpace(report.Rb4dx.InstalledCommit)
                ? report.Rb4dx.InstalledCommit
                : report.Rb4dx.InstalledDate is not null
                    ? $"installed ({report.Rb4dx.InstalledDate.Value.ToLocalTime():MMM d, yyyy})"
                    : "installed";
        var dxText = _detectedGame is null
            ? "no game detected"
            : report.Rb4dx.UpdateAvailable
                ? $"{dxInstalledLabel} → {dxLatest} (update available)"
                : $"{dxInstalledLabel} (latest: {dxLatest})";

        ComponentUpdatesSummaryText.Text = $"shadPS4: {emuText}  •  RB4DX: {dxText}";
        DeluxeMaintenanceForkText.Text = emuText;
        DeluxeMaintenanceRb4dxText.Text = dxText;
        var emuChecked = report.Emulator.LatestRelease is not null;
        var emuCanUpdate = emuChecked && (report.Emulator.UpdateAvailable || string.IsNullOrWhiteSpace(report.Emulator.InstalledTag));
        var dxChecked = !string.IsNullOrWhiteSpace(report.Rb4dx.LatestCommit);
        var dxCanUpdate = _detectedGame is not null && dxChecked && (report.Rb4dx.UpdateAvailable || !report.Rb4dx.DeluxeInstalled || report.Rb4dx.InstalledCommit is null);

        UpdateForkMaintenanceButton.IsEnabled = report.Emulator.Channel != ManagedEmulatorChannel.None && emuCanUpdate;
        UpdateRb4dxMaintenanceButton.IsEnabled = dxCanUpdate;
        UpdateRb4dxMainButton.IsEnabled = dxCanUpdate;
        RollbackRb4dxMainButton.IsEnabled = _detectedGame is not null && report.Rb4dx.RollbackAvailable;
        UpdateEmulatorDownloadButtons();

        if (!showCheckSummaryBanner) return;

        var errors = new[] { report.Emulator.Error, report.Rb4dx.Error }.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray();
        var updates = new List<string>();
        if (report.Emulator.UpdateAvailable) updates.Add($"shadPS4 fork ({report.Emulator.LatestRelease?.Tag})");
        if (report.Rb4dx.UpdateAvailable) updates.Add($"RB4 Deluxe ({report.Rb4dx.LatestCommit})");

        if (updates.Count > 0)
            SetMaintenanceBanner($"Updates available: {string.Join(" and ", updates)}.", isWarning: false, isUpdateAvailable: true);
        else if (errors.Length > 0)
            SetMaintenanceBanner($"Update check had an issue: {errors[0]}", isWarning: true);
        else
            SetMaintenanceBanner("Up to date — your shadPS4 fork and RB4 Deluxe match the latest available builds.", isWarning: false);
    }

    private void SetMaintenanceBanner(string message, bool isWarning, bool isUpdateAvailable = false)
    {
        MaintenanceUpdateBannerText.Text = message;
        if (isWarning)
        {
            MaintenanceUpdateBanner.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x1B, 0x15));
            MaintenanceUpdateBanner.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC4, 0x7A, 0x2C));
            MaintenanceUpdateBannerText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xB8, 0x5C));
        }
        else if (isUpdateAvailable)
        {
            MaintenanceUpdateBanner.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x12, 0x20, 0x33));
            MaintenanceUpdateBanner.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x82, 0xF6));
            MaintenanceUpdateBannerText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8C, 0xC2, 0xFF));
        }
        else
        {
            MaintenanceUpdateBanner.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x14, 0x27, 0x1C));
            MaintenanceUpdateBanner.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x31, 0x8E, 0x52));
            MaintenanceUpdateBannerText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x43, 0xD1, 0x7A));
        }
        MaintenanceUpdateBanner.Visibility = Visibility.Visible;
    }

    private async void UpdateEmulatorMainClicked(object sender, RoutedEventArgs e)
    {
        UpdateForkMaintenanceButton.IsEnabled = false;
        try
        {
            var progress = new Progress<InstallProgress>(p => ShowStatus($"{p.Message} ({p.Percent:0}%)", error: false));
            var result = await ComponentUpdateService.UpdateEmulatorAsync(
                ShadPs4InstallText.Text.Trim(),
                _componentReport?.Emulator.LatestRelease,
                progress,
                CancellationToken.None);

            ShadPs4InstallText.Text = PathUtility.Normalize(result.Directory);
            if (ManagedEmulatorProfile.IsLlysixRb4(result.Directory))
            {
                UserDirectoryText.Text = PathUtility.Normalize(ManagedEmulatorProfile.GetPortableUserDirectory(result.Directory));
                SetAutoAddonDirectory();
            }
            SavePreferences();
            RefreshEmulatorRollbackStatus();
            await CheckComponentsPassiveAsync();
            ShowStatus($"shadPS4 updated to {result.Version}.", error: false);
        }
        catch (Exception ex)
        {
            ShowStatus("shadPS4 update failed: " + ex.Message, true);
        }
        finally
        {
            UpdateForkMaintenanceButton.IsEnabled = true;
        }
    }

    private async void UpdateRb4dxMainClicked(object sender, RoutedEventArgs e)
    {
        if (_detectedGame is null) return;
        var userDir = UserDirectoryText.Text.Trim();
        var gameDir = Path.Combine(_detectedGame.GameLibrary, _detectedGame.TitleId);
        var isLlysix = ManagedEmulatorProfile.IsLlysixRb4(ShadPs4InstallText.Text.Trim());

        UpdateRb4dxMainButton.IsEnabled = false;
        RollbackRb4dxMainButton.IsEnabled = false;
        try
        {
            var progress = new Progress<InstallProgress>(p => ShowStatus($"{p.Message} ({p.Percent:0}%)", error: false));
            await ComponentUpdateService.UpdateRb4dxAsync(
                userDir,
                gameDir,
                _detectedGame.TitleId,
                isLlysix,
                _componentReport?.Rb4dx.LatestCommit,
                _componentReport?.Rb4dx.LatestDate,
                progress,
                CancellationToken.None);
            TryDetectInstalledGame(showNotFound: false);
            await CheckComponentsPassiveAsync();
            ShowStatus("RB4 Deluxe updated (previous files saved for rollback).", error: false);
        }
        catch (Exception ex)
        {
            ShowStatus("RB4DX update failed: " + ex.Message, true);
        }
        finally
        {
            UpdateRb4dxMainButton.IsEnabled = _detectedGame is not null;
            RollbackRb4dxMainButton.IsEnabled = _detectedGame is not null && _componentReport?.Rb4dx.RollbackAvailable == true;
        }
    }

    private async void RollbackRb4dxMainClicked(object sender, RoutedEventArgs e)
    {
        if (_detectedGame is null) return;
        var userDir = UserDirectoryText.Text.Trim();
        var gameDir = Path.Combine(_detectedGame.GameLibrary, _detectedGame.TitleId);
        var isLlysix = ManagedEmulatorProfile.IsLlysixRb4(ShadPs4InstallText.Text.Trim());

        try
        {
            var restored = await Task.Run(() => ComponentUpdateService.RollbackRb4dx(userDir, gameDir, _detectedGame.TitleId, isLlysix));
            TryDetectInstalledGame(showNotFound: false);
            await CheckComponentsPassiveAsync();
            ShowStatus(restored is null ? "Rolled back RB4 Deluxe to previous snapshot." : $"Rolled back RB4 Deluxe to {restored}.", error: false);
        }
        catch (Exception ex)
        {
            ShowStatus("RB4DX rollback failed: " + ex.Message, true);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _installationLog?.Dispose();
        try { SavePreferences(); } catch { }
        base.OnClosed(e);
    }
}
