using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using AstroDay.Models;
using AstroDay.Services;
using Application = System.Windows.Application;

namespace AstroDay;

public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private NotifyIcon? _trayIcon;
    private System.Threading.Timer? _dailyTimer;
    private volatile bool _todayAvailable;
    private System.Threading.Timer? _favoriteTimer;
    private readonly SemaphoreSlim _rotationGate = new(1, 1);
    private readonly SemaphoreSlim _dailyCheckGate = new(1, 1);
    private readonly UpdateService _updates = new();
    private MainWindow? _mainWindow;
    private LibraryService? _library;
    private ApodService? _apod;
    private AppSettings _settings = new();
    private bool _exiting;
    private bool _ownsMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            ErrorReporter.Log(args.Exception, "UI dispatcher");
            _trayIcon?.ShowBalloonTip(5000, "AstroDay recovered from an error", args.Exception.Message, ToolTipIcon.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
                ErrorReporter.Log(exception, "AppDomain");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ErrorReporter.Log(args.Exception, "Unobserved task");
            args.SetObserved();
        };

        try
        {
            _instanceMutex = new Mutex(true, "AstroDay.SingleInstance", out var isFirstInstance);
            if (!isFirstInstance)
            {
                _instanceMutex.Dispose();
                _instanceMutex = null;
                Shutdown();
                return;
            }
            _ownsMutex = true;

            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroDay");
            Directory.CreateDirectory(appData);
            _settings = await SettingsService.LoadAsync(Path.Combine(appData, "settings.json"));
            if (_settings.CurrentWallpaperPath is not null && _settings.LastWallpaperChangedUtc is null)
            {
                _settings.LastWallpaperChangedUtc = DateTime.UtcNow;
                await SettingsService.SaveAsync(Path.Combine(appData, "settings.json"), _settings);
            }
            ThemeService.Apply(_settings.ThemeName);
            var configureOnly = e.Args.Contains("--configure-only", StringComparer.OrdinalIgnoreCase);
            var libraryArgument = GetArgumentValue(e.Args, "--library");
            if (configureOnly)
            {
                if (string.IsNullOrWhiteSpace(libraryArgument))
                    throw new ArgumentException("The installer did not provide a library folder.");
                using var configuredLibrary = new LibraryService(_settings.LibraryDirectory, Path.Combine(appData, "settings.json"), _settings);
                await configuredLibrary.SetLibraryDirectoryAsync(libraryArgument);
                await SettingsService.SaveAsync(Path.Combine(appData, "settings.json"), _settings);
                SettingsService.RememberLibraryDirectory(_settings.LibraryDirectory);
                Shutdown();
                return;
            }
            SettingsService.RememberLibraryDirectory(_settings.LibraryDirectory);
            try
            {
                _settings.RunAtStartup |= StartupService.IsEnabled();
                StartupService.SetEnabled(_settings.RunAtStartup);
            }
            catch (Exception exception)
            {
                _settings.RunAtStartup = false;
                ErrorReporter.Log(exception, "Updating sign-in startup registration");
            }
            _library = new LibraryService(_settings.LibraryDirectory, Path.Combine(appData, "settings.json"), _settings);
            _apod = new ApodService(_library, _settings);
            SetupTrayIcon();
            ScheduleNextCheck();
            UpdateFavoriteRotation();

            if (!e.Args.Contains("--background", StringComparer.OrdinalIgnoreCase) || e.Args.Contains("--show", StringComparer.OrdinalIgnoreCase))
                ShowMainWindow();

            _ = CheckForTodayAsync();
            _ = CheckForUpdatesAsync(userInitiated: false);
        }
        catch (Exception exception)
        {
            ErrorReporter.Log(exception, "Startup");
            System.Windows.MessageBox.Show($"AstroDay could not start. Details were saved to the local log.\n\n{exception.Message}", "AstroDay startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private static string? GetArgumentValue(string[] arguments, string name)
    {
        var option = name + "=";
        foreach (var argument in arguments)
            if (argument.StartsWith(option, StringComparison.OrdinalIgnoreCase))
                return argument[option.Length..].Trim('"');
        return null;
    }

    private void SetupTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open AstroDay", null, (_, _) => Dispatcher.Invoke(ShowMainWindow));
        menu.Items.Add("Check for today's image", null, async (_, _) => await CheckForTodayAsync());
        menu.Items.Add("Check for updates", null, async (_, _) => await CheckForUpdatesAsync(userInitiated: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());
        _trayIcon = new NotifyIcon
        {
            Text = "AstroDay",
            Icon = AppIconService.CreateIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);
        if (SettingsService.LastLoadWarning is { } warning)
            _trayIcon.ShowBalloonTip(6000, "AstroDay settings recovery", warning, ToolTipIcon.Warning);
    }

    public async Task<UpdateCheckResult?> CheckForUpdatesAsync(bool userInitiated)
    {
        if (!userInitiated && _settings.LastUpdateCheckUtc is { } lastCheck &&
            DateTime.UtcNow - lastCheck < TimeSpan.FromDays(1))
            return null;

        try
        {
            var result = await _updates.CheckAsync(UpdateService.GetCurrentVersion(), currentIsPrerelease: UpdateService.IsCurrentPrerelease());
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroDay");
            await SettingsService.SaveAsync(Path.Combine(appData, "settings.json"), _settings);

            if (result is not { IsUpdateAvailable: true })
            {
                await Dispatcher.InvokeAsync(() => _mainWindow?.SetUpdateResult(result));
                if (userInitiated)
                {
                    await Dispatcher.InvokeAsync(() => _mainWindow?.SetUpdateStatus("AstroDay is up to date"));
                    if (_mainWindow is null)
                        _trayIcon?.ShowBalloonTip(5000, "AstroDay is up to date", $"Version {UpdateService.GetDisplayVersion()} is current.", ToolTipIcon.Info);
                }
                return result;
            }

            var message = $"AstroDay {result.LatestVersion} is available. You are using {result.CurrentVersion}.";
            await Dispatcher.InvokeAsync(() => _mainWindow?.SetUpdateResult(result));
            if (userInitiated || _mainWindow is not null)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _mainWindow?.SetUpdateStatus($"Update available · {result.LatestVersion}");
                });
            }
            else
            {
                _trayIcon?.ShowBalloonTip(8000, "AstroDay update available", message, ToolTipIcon.Info);
            }
            return result;
        }
        catch (Exception exception)
        {
            ErrorReporter.Log(exception, "Update check");
            if (userInitiated)
            {
                await Dispatcher.InvokeAsync(() => _mainWindow?.SetUpdateStatus($"Update check failed: {exception.Message}"));
                if (_mainWindow is null)
                    _trayIcon?.ShowBalloonTip(5000, "AstroDay update check failed", exception.Message, ToolTipIcon.Warning);
            }
            return null;
        }
    }

    private void ScheduleNextCheck()
    {
        if (_exiting) return;
        _dailyTimer?.Dispose();
        // Check every 6 hours; retry every 30 minutes while today's APOD is not available yet.
        var delay = _todayAvailable ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30);
        _dailyTimer = new System.Threading.Timer(async _ =>
        {
            await CheckForTodayAsync();
            ScheduleNextCheck();
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private async Task CheckForTodayAsync()
    {
        if (_apod is null || _exiting || !await _dailyCheckGate.WaitAsync(0)) return;
        try
        {
            if (_mainWindow is not null)
                await Dispatcher.InvokeAsync(() => _mainWindow?.SetImageLoading(true));
            try
            {
                var todayText = ApodParsing.ApodToday(DateTime.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                var item = await _apod.DownloadLatestStillImageAsync(CancellationToken.None);
                _todayAvailable = item?.Date == todayText ||
                    (_library is not null && await _library.GetByDateAsync(todayText) is { HasImage: false });
                if (!_settings.FavoritesOnly && item is not null)
                    await ApplyAutomaticSourceAsync(item);
                if (item is null)
                    _trayIcon?.ShowBalloonTip(3500, "AstroDay", "No still image was found in the latest 6 APOD days. The current desktop was kept.", ToolTipIcon.Info);
                else if (!_todayAvailable)
                    _trayIcon?.ShowBalloonTip(3500, "AstroDay", $"No still image was available today; the latest available image is from {item.Date}.", ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                _todayAvailable = false;
                ErrorReporter.Log(ex, "Daily APOD check");
                _trayIcon?.ShowBalloonTip(4000, "AstroDay", ex.Message, ToolTipIcon.Warning);
            }
            finally
            {
                if (_mainWindow is not null)
                    await Dispatcher.InvokeAsync(() => _mainWindow?.SetImageLoading(false));
                _settings.LastCheckedUtc = DateTime.UtcNow;
                var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroDay");
                try { await SettingsService.SaveAsync(Path.Combine(appData, "settings.json"), _settings); }
                catch (Exception exception)
                {
                    ErrorReporter.Log(exception, "Saving settings after daily check");
                    _trayIcon?.ShowBalloonTip(5000, "Could not save AstroDay settings", exception.Message, ToolTipIcon.Warning);
                }
            }
            if (_mainWindow is not null)
                await Dispatcher.InvokeAsync(() => { _ = _mainWindow.RefreshAsync(); });
        }
        finally { _dailyCheckGate.Release(); }
    }

    private async Task ApplyAutomaticSourceAsync(ApodItem? downloadedToday)
    {
        if (_library is null) return;
        var items = await _library.GetItemsAsync();
        var item = _settings.FavoritesOnly
            ? FavoriteSelector.ChooseRandom(items.Where(candidate => candidate.IsImageAvailable).ToArray(), _settings.LastFavoritePath)
            : downloadedToday is { IsImageAvailable: true } ? downloadedToday : items.FirstOrDefault(candidate => candidate.IsImageAvailable);
        if (item is null) return;
        var applied = false;
        if (_settings.ApplyWallpaper)
        {
            try
            {
                applied = WallpaperService.SetAutomatic(item.FilePath, _settings);
            }
            catch (Exception exception)
            {
                _trayIcon?.ShowBalloonTip(4000, "AstroDay", exception.Message, ToolTipIcon.Warning);
            }
        }
        if (_settings.ApplyLockScreen && (!_settings.FavoritesOnly || _settings.CycleFavoritesOnLockScreen))
        {
            try { await LockScreenService.SetAsync(item.FilePath); applied = true; }
            catch (Exception exception)
            {
                _trayIcon?.ShowBalloonTip(4000, "Lock screen unavailable", exception.Message, ToolTipIcon.Warning);
            }
        }
        if (applied)
        {
            if (_settings.FavoritesOnly) _settings.LastFavoritePath = item.FilePath;
            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroDay");
            await SettingsService.SaveAsync(Path.Combine(appData, "settings.json"), _settings);
        }
    }

    public void UpdateFavoriteRotation() => ScheduleFavoriteRotation(afterAttempt: false);

    private void ScheduleFavoriteRotation(bool afterAttempt)
    {
        _favoriteTimer?.Dispose();
        _favoriteTimer = null;
        if (_exiting || !_settings.FavoritesOnly || (!_settings.ApplyWallpaper && !(_settings.CycleFavoritesOnLockScreen && _settings.ApplyLockScreen)))
            return;

        var intervalMinutes = Math.Clamp(_settings.FavoriteCycleIntervalMinutes, 1, 10080);
        var rotatesLockScreen = _settings.ApplyLockScreen && _settings.CycleFavoritesOnLockScreen;
        if (_settings.ApplyWallpaper && !rotatesLockScreen)
            intervalMinutes = Math.Max(intervalMinutes, Math.Clamp(_settings.MinimumWallpaperHours, 1, 8760) * 60);
        var interval = TimeSpan.FromMinutes(intervalMinutes);
        var delay = interval;
        if (_settings.ApplyWallpaper && !rotatesLockScreen && _settings.LastWallpaperChangedUtc is { } changed)
        {
            var remaining = changed + interval - DateTime.UtcNow;
            delay = remaining > TimeSpan.Zero ? remaining : afterAttempt ? interval : TimeSpan.FromSeconds(1);
        }
        else if (!afterAttempt && _settings.LastFavoritePath is null)
            delay = TimeSpan.FromSeconds(1);
        delay = delay > TimeSpan.FromDays(24) ? TimeSpan.FromDays(24) : delay;
        _favoriteTimer = new System.Threading.Timer(async _ =>
        {
            await RotateFavoriteAsync();
            ScheduleFavoriteRotation(afterAttempt: true);
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private async Task RotateFavoriteAsync()
    {
        if (_library is null || _exiting || !await _rotationGate.WaitAsync(0)) return;
        try
        {
            var items = await _library.GetItemsAsync();
            var item = FavoriteSelector.ChooseRandom(items.Where(candidate => candidate.IsImageAvailable).ToArray(), _settings.LastFavoritePath);
            if (item is null) return;

            var applied = false;
            if (_settings.ApplyWallpaper)
            {
                applied = WallpaperService.SetAutomatic(item.FilePath, _settings);
            }
            if (_settings.ApplyLockScreen && _settings.CycleFavoritesOnLockScreen)
            {
                await LockScreenService.SetAsync(item.FilePath);
                applied = true;
            }

            if (!applied) return;
            _settings.LastFavoritePath = item.FilePath;
            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroDay");
            await SettingsService.SaveAsync(Path.Combine(appData, "settings.json"), _settings);
            if (_mainWindow is not null)
                await Dispatcher.InvokeAsync(() => _mainWindow?.SetBackgroundStatus($"Favorite applied · {item.Date}"));
        }
        catch (Exception exception)
        {
            ErrorReporter.Log(exception, "Favorite rotation");
            _trayIcon?.ShowBalloonTip(4000, "Favorite rotation failed", exception.Message, ToolTipIcon.Warning);
        }
        finally { _rotationGate.Release(); }
    }

    private void ShowMainWindow()
    {
        if (_library is null || _apod is null) return;
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(_library, _apod, _settings);
            _mainWindow.Closed += (_, _) => _mainWindow = null;
        }
        _mainWindow.Show();
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        _dailyTimer?.Dispose();
        _favoriteTimer?.Dispose();
        _trayIcon?.Dispose();
        if (_mainWindow is not null) _mainWindow.AllowClose = true;
        _mainWindow?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _dailyTimer?.Dispose();
        _favoriteTimer?.Dispose();
        _trayIcon?.Dispose();
        _library?.Dispose();
        if (_ownsMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
