using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AstroDay.Models;
using AstroDay.Services;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using MessageBox = System.Windows.MessageBox;

namespace AstroDay;

public partial class MainWindow : Window
{
    private readonly LibraryService _library;
    private readonly ApodService _apod;
    private readonly AppSettings _settings;
    private readonly string _settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroDay", "settings.json");
    private ApodItem? _featuredItem;
    private bool _loadingSettings = true;
    private bool _showFavorites;
    private bool _changingDatePicker;
    private readonly ObservableCollection<ApodItem> _galleryItems = [];
    private readonly DispatcherTimer _librarySyncTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private readonly DispatcherTimer _thumbnailScanTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly ThumbnailCache<BitmapImage> _thumbnailCache = new();
    private readonly ConcurrentDictionary<(string Path, long Ticks), byte> _pendingThumbnails = new();
    private readonly ConcurrentDictionary<Image, (string Path, long Ticks)> _displayedThumbnails = new();
    private readonly SemaphoreSlim _thumbnailDecodeGate = new(2, 2);
    private (string Path, long Ticks)? _featuredBitmapKey;
    private volatile bool _windowVisible;
    private string? _hiddenGallerySelection;
    private bool _imageLoading;

    public MainWindow(LibraryService library, ApodService apod, AppSettings settings)
    {
        InitializeComponent();
        WorkAreaFix.Attach(this);
        _library = library;
        _apod = apod;
        _settings = settings;
        GalleryList.ItemsSource = _galleryItems;
        _library.FilesChangedExternally += Library_FilesChangedExternally;
        _librarySyncTimer.Tick += LibrarySyncTimer_Tick;
        _thumbnailScanTimer.Tick += ThumbnailScanTimer_Tick;
        _settings.ThemeName = ThemeService.NormalizeName(settings.ThemeName);
        ThemeService.Apply(_settings.ThemeName);
        Icon = AppIconService.CreateImageSource();
        ApodDatePicker.DisplayDateStart = new DateTime(1995, 6, 16);
        ApodDatePicker.DisplayDateEnd = ApodToday;
        ApodDatePicker.SelectedDate = DateTime.TryParse(settings.SelectedApodDate, out var selectedDate)
            ? selectedDate.Date
            : ApodToday;
        FavoriteCycleMinutesTextBox.Text = settings.FavoriteCycleIntervalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        MinimumWallpaperHoursTextBox.Text = settings.MinimumWallpaperHours.ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateAccentSwatches();
        LibraryPathText.Text = settings.LibraryDirectory;
        ApiKeyText.Text = settings.ApiKey;
        WallpaperCheck.IsChecked = settings.ApplyWallpaper;
        _settings.WallpaperPlacement = WallpaperService.NormalizePlacement(settings.WallpaperPlacement);
        WallpaperPlacementCombo.SelectedIndex = _settings.WallpaperPlacement == "Fit" ? 1 : 0;
        LockScreenCheck.IsChecked = settings.ApplyLockScreen;
        FavoritesModeToggle.IsChecked = settings.FavoritesOnly;
        CycleFavoritesLockScreenCheck.IsChecked = settings.CycleFavoritesOnLockScreen;
        LoadSourceRows();
        StartupCheck.IsChecked = settings.RunAtStartup;
        CloseToTrayCheck.IsChecked = settings.CloseToTray;
        var assembly = Assembly.GetExecutingAssembly();
        var releaseDate = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "ReleaseDate")?.Value ?? "Unknown";
        var versionText = UpdateService.GetDisplayVersion();
        VersionText.Text = $"v{versionText}";
        AboutText.Text = UpdateService.IsCurrentPrerelease()
            ? $"Version {versionText}  ·  Development prerelease\nNASA Astronomy Picture of the Day for Windows."
            : $"Version {versionText}  ·  Released {releaseDate}\nNASA Astronomy Picture of the Day for Windows.";
        UpdateLastCheckedText();
        _loadingSettings = false;
        Closing += MainWindow_Closing;
        Loaded += async (_, _) => await RefreshAsync();
        IsVisibleChanged += MainWindow_IsVisibleChanged;
        StateChanged += MainWindow_StateChanged;
    }

    // NASA publishes by US Eastern time, which can be a day behind the local date.
    private static DateTime ApodToday => ApodParsing.ApodToday(DateTime.UtcNow).ToDateTime(TimeOnly.MinValue);

    private int _refreshVersion;

    private async void FeaturedPreview_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if (_featuredItem is { HasImage: true } item)
        {
            try { Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true }); }
            catch (Exception exception)
            {
                MessageBox.Show(this, exception.Message, "Could not open the image", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }
        await OpenApodPageAsync((ApodDatePicker.SelectedDate ?? ApodToday).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }

    public bool AllowClose { get; set; }

    public void SetImageLoading(bool isLoading)
    {
        _imageLoading = isLoading;
        LoadingOverlay.Visibility = isLoading && _windowVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetBackgroundStatus(string message) => StatusText.Text = message;

    public void SetUpdateStatus(string message) => StatusText.Text = message;

    private UpdateCheckResult? _latestUpdate;

    public void SetUpdateResult(UpdateCheckResult? result)
    {
        _latestUpdate = result;
        if (result is null)
        {
            UpdateText.Text = "No published release was found.";
            ViewReleaseButton.Visibility = Visibility.Collapsed;
            DownloadUpdateButton.Visibility = Visibility.Collapsed;
            return;
        }
        UpdateText.Text = result.IsUpdateAvailable
            ? $"{result.ReleaseName} is available. Installed: {UpdateService.GetDisplayVersion()}."
            : $"AstroDay {UpdateService.GetDisplayVersion()} is up to date.";
        ViewReleaseButton.Visibility = Visibility.Visible;
        DownloadUpdateButton.Visibility = result.IsUpdateAvailable && result.InstallerUrl is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public async Task RefreshAsync()
    {
        if (!_windowVisible) return;
        var version = ++_refreshVersion;
        UpdateLastCheckedText();
        var items = await _library.GetItemsAsync();
        if (version != _refreshVersion) return;
        if (MainTabs.SelectedIndex == 1)
        {
            var selectedGalleryDate = (GalleryList.SelectedItem as ApodItem)?.Date ?? _hiddenGallerySelection;
            var visibleItems = _showFavorites ? items.Where(item => item.IsFavorite).ToArray() : items.ToArray();
            ReconcileGalleryItems(visibleItems);
            UpdateLibraryCountText();
            ScheduleThumbnailScan();
            AllImagesButton.Background = _showFavorites ? (System.Windows.Media.Brush)FindResource("RaisedBrush") : (System.Windows.Media.Brush)FindResource("AccentBrush");
            AllImagesButton.Foreground = _showFavorites ? (System.Windows.Media.Brush)FindResource("TextBrush") : (System.Windows.Media.Brush)FindResource("CanvasBrush");
            FavoritesFilterButton.Background = _showFavorites ? (System.Windows.Media.Brush)FindResource("AccentBrush") : (System.Windows.Media.Brush)FindResource("RaisedBrush");
            FavoritesFilterButton.Foreground = _showFavorites ? (System.Windows.Media.Brush)FindResource("CanvasBrush") : (System.Windows.Media.Brush)FindResource("TextBrush");
            if (selectedGalleryDate is not null)
                GalleryList.SelectedItem = visibleItems.FirstOrDefault(item => item.Date == selectedGalleryDate);
            _hiddenGallerySelection = null;
        }

        var selectedDate = ApodDatePicker.SelectedDate ?? ApodToday;
        var selectedDateText = selectedDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        _featuredItem = items.FirstOrDefault(item => item.Date == selectedDateText);
        if (_featuredItem is null && selectedDate.Date == ApodToday)
        {
            _featuredItem = items.FirstOrDefault();
            if (_featuredItem is not null)
                SetDatePickerSelection(DateTime.ParseExact(_featuredItem.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }
        if (_featuredItem is null)
        {
            FeaturedImage.Source = null;
            FeaturedImage.Visibility = Visibility.Collapsed;
            EmptyImageText.Visibility = Visibility.Visible;
            EmptyImageText.Text = "No still image is available for this date";
            FeaturedTitle.Text = "No still image available";
            FeaturedExplanation.Text = selectedDate.Date == ApodToday
                ? "NASA has not published a still image for today yet. AstroDay will check again automatically."
                : "NASA has no still image published for this date. Try another day.";
            ImageDate.Text = selectedDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            FavoriteButton.Content = "☆  Save to favorites";
            return;
        }

        if (!_featuredItem.HasImage)
        {
            FeaturedImage.Source = null;
            FeaturedImage.Visibility = Visibility.Collapsed;
            EmptyImageText.Visibility = Visibility.Visible;
            EmptyImageText.Text = "No still image for this day (probably a video). Use \"Go to APOD\" to view it on NASA's website.";
            FeaturedTitle.Text = _featuredItem.Title;
            FeaturedExplanation.Text = _featuredItem.Explanation;
            ImageDate.Text = $"NASA ASTRONOMY PICTURE OF THE DAY     /     {_featuredItem.Date}";
            FavoriteButton.Content = "☆  Save to favorites";
            return;
        }

        if (!_featuredItem.IsImageAvailable)
        {
            FeaturedImage.Source = null;
            FeaturedImage.Visibility = Visibility.Collapsed;
            EmptyImageText.Visibility = Visibility.Visible;
            EmptyImageText.Text = "The catalogue arrived before this image. It will appear automatically after the sync completes.";
            FeaturedTitle.Text = _featuredItem.Title;
            FeaturedExplanation.Text = _featuredItem.Explanation;
            ImageDate.Text = $"NASA ASTRONOMY PICTURE OF THE DAY     /     {_featuredItem.Date}";
            FavoriteButton.Content = _featuredItem.IsFavorite ? "★  Saved to favorites" : "☆  Save to favorites";
            return;
        }

        FeaturedImage.Visibility = Visibility.Visible;
        EmptyImageText.Visibility = Visibility.Collapsed;
        var featuredPath = _featuredItem.FilePath;
        var bitmapKey = (featuredPath, File.GetLastWriteTimeUtc(featuredPath).Ticks);
        if (_featuredBitmapKey == bitmapKey && FeaturedImage.Source is not null)
        {
            FeaturedTitle.Text = _featuredItem.Title;
            FeaturedExplanation.Text = _featuredItem.Explanation;
            ImageDate.Text = $"NASA ASTRONOMY PICTURE OF THE DAY     /     {_featuredItem.Date}";
            FavoriteButton.Content = _featuredItem.IsFavorite ? "★  Saved to favorites" : "☆  Save to favorites";
            FooterText.Text = $"Library · {items.Count} image{(items.Count == 1 ? "" : "s")} · {Path.GetFileName(_library.DirectoryPath)}";
            return;
        }
        BitmapImage? bitmap;
        try
        {
            bitmap = await Task.Run(() =>
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                image.DecodePixelWidth = 1600;
                image.UriSource = new Uri(featuredPath, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                return image;
            });
        }
        catch (IOException)
        {
            FeaturedImage.Source = null;
            FeaturedImage.Visibility = Visibility.Collapsed;
            EmptyImageText.Visibility = Visibility.Visible;
            EmptyImageText.Text = "This image is still syncing. It will appear when the file is complete.";
            return;
        }
        catch (UnauthorizedAccessException)
        {
            FeaturedImage.Source = null;
            FeaturedImage.Visibility = Visibility.Collapsed;
            EmptyImageText.Visibility = Visibility.Visible;
            EmptyImageText.Text = "This image is temporarily unavailable while synchronization is in progress.";
            return;
        }
        if (!_windowVisible || version != _refreshVersion || _featuredItem?.FilePath != featuredPath) return;
        FeaturedImage.Source = bitmap;
        _featuredBitmapKey = bitmapKey;
        FeaturedTitle.Text = _featuredItem.Title;
        FeaturedExplanation.Text = _featuredItem.Explanation;
        ImageDate.Text = $"NASA ASTRONOMY PICTURE OF THE DAY     /     {_featuredItem.Date}";
        FavoriteButton.Content = _featuredItem.IsFavorite ? "★  Saved to favorites" : "☆  Save to favorites";
        FooterText.Text = $"Library · {items.Count} image{(items.Count == 1 ? "" : "s")} · {Path.GetFileName(_library.DirectoryPath)}";
    }

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Checking NASA…";
        SetImageLoading(true);
        try
        {
            var item = await _apod.DownloadLatestStillImageAsync(CancellationToken.None);
            if (item is not null)
                SetDatePickerSelection(DateTime.ParseExact(item.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            await RefreshAsync();
            if (item is null)
                StatusText.Text = "No still image found in the latest 6 APOD days; keeping the current desktop.";
            else
            {
                StatusText.Text = $"Updated from recent APOD · {item.Date}";
                await ApplyAutomaticSourceAsync(item);
            }
        }
        catch (Exception exception)
        {
            ErrorReporter.Log(exception, "Checking for NASA APOD updates");
            StatusText.Text = "No still image is available right now; keeping the current desktop.";
        }
        finally
        {
            SetImageLoading(false);
            _settings.LastCheckedUtc = DateTime.UtcNow;
            UpdateLastCheckedText();
            await SaveSettingsAsync();
        }
    }

    private async void ApodDatePicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || _changingDatePicker || ApodDatePicker.SelectedDate is not DateTime selectedDate) return;
        await LoadApodDateAsync(selectedDate);
    }

    private async Task LoadApodDateAsync(DateTime selectedDate)
    {
        var requestedDate = DateOnly.FromDateTime(selectedDate);
        var requestedDateText = requestedDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        _settings.SelectedApodDate = requestedDateText;
        await SaveSettingsAsync();
        StatusText.Text = $"Loading APOD · {requestedDateText}";
        SetImageLoading(true);
        // Show what we already have for this day right away instead of the previous day's image.
        await RefreshAsync();
        try
        {
            var item = await _library.GetByDateAsync(requestedDateText)
                ?? await _apod.DownloadDateAsync(requestedDate, CancellationToken.None);
            if (ApodDatePicker.SelectedDate?.Date != selectedDate.Date) return;
            if (item is not null && item.Date != requestedDateText)
            {
                var actualDate = DateTime.ParseExact(item.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                SetDatePickerSelection(actualDate);
            }
            await RefreshAsync();
            StatusText.Text = item is null ? "No still image is available for that date" : $"Loaded · {item.Date}";
        }
        catch (Exception exception)
        {
            ErrorReporter.Log(exception, $"Loading APOD date {requestedDateText}");
            StatusText.Text = "No still image is available for this date";
            await RefreshAsync();
        }
        finally { SetImageLoading(false); }
    }

    private async void PreviousDay_Click(object sender, RoutedEventArgs e) =>
        await SelectAndLoadDateAsync((ApodDatePicker.SelectedDate ?? ApodToday).AddDays(-1));

    private async void NextDay_Click(object sender, RoutedEventArgs e)
    {
        var nextDate = (ApodDatePicker.SelectedDate ?? ApodToday).AddDays(1);
        if (nextDate.Date <= ApodToday) await SelectAndLoadDateAsync(nextDate);
    }

    private async void Today_Click(object sender, RoutedEventArgs e) => await SelectAndLoadDateAsync(ApodToday);

    private async Task SelectAndLoadDateAsync(DateTime date)
    {
        SetDatePickerSelection(date);
        await LoadApodDateAsync(date.Date);
    }

    private void SetDatePickerSelection(DateTime date)
    {
        _changingDatePicker = true;
        ApodDatePicker.SelectedDate = date.Date;
        _settings.SelectedApodDate = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        _changingDatePicker = false;
        _ = SaveSettingsAsync();
    }

    private void UpdateLastCheckedText()
    {
        LastCheckedText.Text = _settings.LastCheckedUtc is { } lastChecked
            ? $"Last checked · {lastChecked.ToLocalTime():yyyy-MM-dd, HH:mm}"
            : "Not checked yet";
    }

    private void SettingsDrawer_Click(object sender, RoutedEventArgs e) =>
        SettingsDrawer.Visibility = SettingsDrawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabs) || _loadingSettings) return;
        if (MainTabs.SelectedIndex == 1)
            _ = RefreshAsync();
        else
        {
            foreach (var image in _displayedThumbnails.Keys)
                image.Source = null;
            _displayedThumbnails.Clear();
        }
    }

    private void Library_FilesChangedExternally(object? sender, EventArgs e)
    {
        if (!_windowVisible) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            _librarySyncTimer.Stop();
            _librarySyncTimer.Start();
        });
    }

    private async void LibrarySyncTimer_Tick(object? sender, EventArgs e)
    {
        _librarySyncTimer.Stop();
        try
        {
            await RefreshAsync();
            if (_library.LastLoadWarning is { } warning)
                StatusText.Text = warning;
        }
        catch (Exception exception)
        {
            ErrorReporter.Log(exception, "Refreshing a synchronized library");
            StatusText.Text = "The shared library is temporarily unavailable; AstroDay will retry after the next sync change.";
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private async void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_featuredItem is null) return;
        var isFavorite = await _library.ToggleFavoriteAsync(_featuredItem.Date);
        if (isFavorite is bool value)
        {
            _featuredItem.IsFavorite = value;
            FavoriteButton.Content = value ? "★  Saved to favorites" : "☆  Save to favorites";
            UpdateLibraryCountText();
            if (_showFavorites)
                ReconcileGalleryItems((await _library.GetItemsAsync()).Where(item => item.IsFavorite).ToArray());
        }
        (Application.Current as App)?.UpdateFavoriteRotation();
        if (_settings.FavoritesOnly) await ApplyAutomaticSourceAsync();
    }

    private async void GalleryFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string date }) return;
        var isFavorite = await _library.ToggleFavoriteAsync(date);
        if (isFavorite is bool value && sender is FrameworkElement { DataContext: ApodItem item })
        {
            item.IsFavorite = value;
            if (ReferenceEquals(_featuredItem, item))
                FavoriteButton.Content = value ? "★  Saved to favorites" : "☆  Save to favorites";
            if (_showFavorites && !value)
                _galleryItems.Remove(item);
            UpdateLibraryCountText();
        }
        (Application.Current as App)?.UpdateFavoriteRotation();
        if (_settings.FavoritesOnly) await ApplyAutomaticSourceAsync();
    }

    private void GalleryMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static Button? GetMenuOwner(object sender) =>
        (sender as System.Windows.Controls.MenuItem)?.Parent is System.Windows.Controls.ContextMenu { PlacementTarget: Button target } ? target : sender as Button;

    private async void GalleryRemove_Click(object sender, RoutedEventArgs e)
    {
        if (GetMenuOwner(sender)?.Tag is not string dateText) return;
        var item = (await _library.GetItemsAsync()).FirstOrDefault(entry => entry.Date == dateText);
        if (item is null) return;
        var answer = MessageBox.Show(this, $"Remove \"{item.Title}\" ({item.Date}) from the library and delete its file?", "Remove image", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        await _library.RemoveAsync(dateText);
        await RefreshAsync();
        (Application.Current as App)?.UpdateFavoriteRotation();
        StatusText.Text = $"Removed · {dateText}";
        if (string.Equals(_settings.CurrentWallpaperPath, item.FilePath, StringComparison.OrdinalIgnoreCase))
            await ApplyAutomaticSourceAsync();
    }

    private async void GalleryItem_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: ApodItem item }) return;
        // Double-clicking the card's buttons must not open the image.
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, sender);
             node = node is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is System.Windows.Controls.Primitives.ButtonBase) return;

        if (!item.HasImage)
        {
            await OpenApodPageAsync(item.Date);
            return;
        }
        try { Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true }); }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Could not open the image", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void GalleryOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (GetMenuOwner(sender)?.Tag is not string dateText) return;
        var item = (await _library.GetItemsAsync()).FirstOrDefault(entry => entry.Date == dateText);
        try
        {
            var arguments = item is { HasImage: true } ? $"/select,\"{item.FilePath}\"" : $"\"{_library.DirectoryPath}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Could not open the file location", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void GallerySetDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (GetMenuOwner(sender)?.Tag is not string dateText) return;
        var item = (await _library.GetItemsAsync()).FirstOrDefault(entry => entry.Date == dateText);
        if (item is not { HasImage: true }) return;
        try
        {
            WallpaperService.SetManual(item.FilePath, _settings);
            await SaveSettingsAsync();
            (Application.Current as App)?.UpdateFavoriteRotation();
            StatusText.Text = $"Desktop set · {item.Date}";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Could not set desktop wallpaper", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void GalleryOpenApod_Click(object sender, RoutedEventArgs e)
    {
        if (GetMenuOwner(sender)?.Tag is string dateText)
            await OpenApodPageAsync(dateText);
    }

    private async void TodayOpenApod_Click(object sender, RoutedEventArgs e) =>
        await OpenApodPageAsync((ApodDatePicker.SelectedDate ?? ApodToday).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    private async Task OpenApodPageAsync(string dateText)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)) return;
        StatusText.Text = $"Finding APOD page · {dateText}";
        try
        {
            var url = await _apod.FindApodPageUrlAsync(date, CancellationToken.None);
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            StatusText.Text = $"Opened APOD · {dateText}";
        }
        catch (Exception exception)
        {
            StatusText.Text = "Could not open APOD";
            MessageBox.Show(this, exception.Message, "Could not open the APOD website", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void GalleryReload_Click(object sender, RoutedEventArgs e)
    {
        if (GetMenuOwner(sender)?.Tag is string dateText)
            await ReloadDateAsync(dateText);
    }

    private async void TodayReload_Click(object sender, RoutedEventArgs e) =>
        await ReloadDateAsync((ApodDatePicker.SelectedDate ?? ApodToday).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    private async Task ReloadDateAsync(string dateText)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)) return;
        StatusText.Text = $"Reloading APOD · {dateText}";
        SetImageLoading(true);
        try
        {
            var item = await _apod.DownloadDateAsync(date, CancellationToken.None, forceRefresh: true);
            await RefreshAsync();
            StatusText.Text = item is null ? "NASA has no still image for that date" : $"Reloaded · {item.Date}";
        }
        catch (Exception exception)
        {
            ErrorReporter.Log(exception, $"Reloading APOD date {dateText}");
            StatusText.Text = "No still image is available for this date";
            await RefreshAsync();
        }
        finally { SetImageLoading(false); }
    }

    private void GalleryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GalleryList.SelectedItem is ApodItem item)
            StatusText.Text = $"Selected · {item.Date} · {item.Title}";
    }

    private void GalleryThumbnail_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image) RestoreCachedThumbnail(image);
        ScheduleThumbnailScan();
    }

    private void GalleryThumbnail_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image) return;
        image.Source = null;
        _displayedThumbnails.TryRemove(image, out _);
    }

    private void GalleryThumbnail_TargetUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is not Image image) return;
        image.Source = null;
        _displayedThumbnails.TryRemove(image, out _);
        RestoreCachedThumbnail(image);
        ScheduleThumbnailScan();
    }

    private void GalleryList_ScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleThumbnailScan();

    private void ScheduleThumbnailScan()
    {
        if (!_windowVisible || MainTabs.SelectedIndex != 1) return;
        _thumbnailScanTimer.Stop();
        _thumbnailScanTimer.Start();
    }

    private void ThumbnailScanTimer_Tick(object? sender, EventArgs e)
    {
        _thumbnailScanTimer.Stop();
        if (MainTabs.SelectedIndex != 1) return;

        var panel = FindGalleryPanel(GalleryList);
        if (panel is null) return;
        foreach (var child in panel.Children)
        {
            var row = child as ListBoxItem;
            var image = FindDescendantImage(row);
            if (image is null) continue;
            if (IsNearGalleryViewport(row))
                _ = LoadThumbnailAsync(image);
            else if (_displayedThumbnails.TryRemove(image, out _))
                image.Source = null;
        }
    }

    private static WpfToolkit.Controls.VirtualizingWrapPanel? FindGalleryPanel(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is WpfToolkit.Controls.VirtualizingWrapPanel panel) return panel;
            if (FindGalleryPanel(child) is { } descendant) return descendant;
        }
        return null;
    }

    private bool IsNearGalleryViewport(FrameworkElement? element)
    {
        if (element is not { IsLoaded: true } || GalleryList.ActualHeight <= 0) return false;
        var point = element.TranslatePoint(new System.Windows.Point(0, 0), GalleryList);
        return point.Y + element.ActualHeight >= -180 &&
               point.Y <= GalleryList.ActualHeight + 180;
    }

    private static Image? FindDescendantImage(DependencyObject? root)
    {
        if (root is null) return null;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is Image image) return image;
            if (FindDescendantImage(child) is { } descendant) return descendant;
        }
        return null;
    }

    private static (string Path, long Ticks)? GetThumbnailKey(Image image)
    {
        if (image.Tag is not string path || !File.Exists(path)) return null;
        try { return (path, File.GetLastWriteTimeUtc(path).Ticks); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private bool RestoreCachedThumbnail(Image image)
    {
        if (!_windowVisible) return false;
        if (GetThumbnailKey(image) is not { } key) return false;
        if (_displayedThumbnails.TryGetValue(image, out var displayed) && displayed == key) return true;
        if (_thumbnailCache.TryGet(key.Path, key.Ticks, out var cached))
        {
            image.Source = cached;
            _displayedThumbnails[image] = key;
            return true;
        }
        return false;
    }

    private async Task LoadThumbnailAsync(Image image)
    {
        if (RestoreCachedThumbnail(image) || GetThumbnailKey(image) is not { } key) return;
        var (path, writeTicks) = key;
        if (!_pendingThumbnails.TryAdd(key, 0)) return;

        var generation = _thumbnailCache.Generation;
        var rescanAfterDecode = false;
        try
        {
            await _thumbnailDecodeGate.WaitAsync();
            try
            {
                if (!_windowVisible || generation != _thumbnailCache.Generation || MainTabs.SelectedIndex != 1 ||
                    !string.Equals(image.Tag as string, path, StringComparison.OrdinalIgnoreCase) || !image.IsLoaded ||
                    !IsNearGalleryViewport(FindAncestorListBoxItem(image)))
                {
                    rescanAfterDecode = true;
                    return;
                }
                var bitmap = await Task.Run(() =>
                {
                    var decoded = new BitmapImage();
                    decoded.BeginInit();
                    decoded.CacheOption = BitmapCacheOption.OnLoad;
                    decoded.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    decoded.DecodePixelWidth = 320;
                    decoded.UriSource = new Uri(path, UriKind.Absolute);
                    decoded.EndInit();
                    decoded.Freeze();
                    return decoded;
                });
                var stored = _windowVisible && _thumbnailCache.Store(path, writeTicks, bitmap, generation);
                if (stored && MainTabs.SelectedIndex == 1 &&
                    string.Equals(image.Tag as string, path, StringComparison.OrdinalIgnoreCase) &&
                    IsNearGalleryViewport(FindAncestorListBoxItem(image)))
                {
                    image.Source = bitmap;
                    _displayedThumbnails[image] = key;
                }
                rescanAfterDecode = true;
            }
            finally { _thumbnailDecodeGate.Release(); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            _pendingThumbnails.TryRemove(key, out _);
            if (rescanAfterDecode) ScheduleThumbnailScan();
        }
    }

    private static ListBoxItem? FindAncestorListBoxItem(DependencyObject child)
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ListBoxItem item) return item;
        return null;
    }

    private async void ShowAll_Click(object sender, RoutedEventArgs e)
    {
        _showFavorites = false;
        await RefreshAsync();
    }

    private async void ShowFavorites_Click(object sender, RoutedEventArgs e)
    {
        _showFavorites = true;
        await RefreshAsync();
    }

    private async void SetDesktop_Click(object sender, RoutedEventArgs e)
    {
        var item = await GetImageToApplyAsync();
        if (item is null) return;
        try
        {
            WallpaperService.SetManual(item.FilePath, _settings);
            await SaveSettingsAsync();
            (Application.Current as App)?.UpdateFavoriteRotation();
            StatusText.Text = $"Desktop set · {item.Date}";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Could not set desktop wallpaper", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SetLockScreen_Click(object sender, RoutedEventArgs e)
    {
        var item = await GetImageToApplyAsync();
        if (item is null) return;
        try
        {
            await LockScreenService.SetAsync(item.FilePath);
            StatusText.Text = $"Lock screen set · {item.Date}";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Windows did not allow the lock-screen image to change. This can depend on package identity, account policy, or device management.\n\n{exception.Message}", "Lock screen unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose where AstroDay stores NASA images",
            SelectedPath = _library.DirectoryPath,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        try
        {
            await _library.SetLibraryDirectoryAsync(dialog.SelectedPath);
            SettingsService.RememberLibraryDirectory(_library.DirectoryPath);
            LibraryPathText.Text = _library.DirectoryPath;
            await RefreshAsync();
            StatusText.Text = "Library location updated";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Could not move library", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenLibraryFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_library.DirectoryPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = _library.DirectoryPath,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Could not open the library folder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.ApplyWallpaper = WallpaperCheck.IsChecked == true;
        _settings.ApplyLockScreen = LockScreenCheck.IsChecked == true;
        _settings.RunAtStartup = StartupCheck.IsChecked == true;
        try
        {
            if (sender == StartupCheck)
                StartupService.SetEnabled(_settings.RunAtStartup);
            await SaveSettingsAsync();
            StatusText.Text = "Settings saved";
            (Application.Current as App)?.UpdateFavoriteRotation();
            if (sender == WallpaperCheck && WallpaperCheck.IsChecked == true || sender == LockScreenCheck && LockScreenCheck.IsChecked == true)
                await ApplyAutomaticSourceAsync();
        }
        catch (Exception exception)
        {
            StatusText.Text = "Could not save settings";
            MessageBox.Show(this, exception.Message, "Settings could not be applied", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void WallpaperPlacement_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || WallpaperPlacementCombo.SelectedItem is not ComboBoxItem { Tag: string placement }) return;
        _settings.WallpaperPlacement = WallpaperService.NormalizePlacement(placement);
        await SaveSettingsAsync();
        StatusText.Text = _settings.WallpaperPlacement == "Fit"
            ? "Wallpaper placement: fit the whole image"
            : "Wallpaper placement: fill the screen";
        if (_settings.CurrentWallpaperPath is not null && File.Exists(_settings.CurrentWallpaperPath))
        {
            try { WallpaperService.SetDesktopWallpaper(_settings.CurrentWallpaperPath, _settings.WallpaperPlacement); }
            catch (Exception exception)
            {
                MessageBox.Show(this, exception.Message, "Could not update wallpaper placement", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Checking for updates…";
        if (Application.Current is App app)
            await app.CheckForUpdatesAsync(userInitiated: true);
    }

    private void OpenRepository_Click(object sender, RoutedEventArgs e) =>
        OpenWebsite(UpdateCheckResult.RepositoryUrl, "Could not open the AstroDay repository");

    private void ViewRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate is not null)
            OpenWebsite(_latestUpdate.ReleaseUrl, "Could not open the release page");
    }

    private void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate?.InstallerUrl is not null)
            OpenWebsite(_latestUpdate.InstallerUrl, "Could not download the AstroDay installer");
    }

    private void OpenWebsite(string url, string title)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void FavoritesModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.FavoritesOnly = FavoritesModeToggle.IsChecked == true;
        await SaveSettingsAsync();
        StatusText.Text = _settings.FavoritesOnly ? "Favorites are now the automatic source" : "NASA's latest image is the automatic source";
        await ApplyAutomaticSourceAsync(immediateFavorite: _settings.FavoritesOnly);
        (Application.Current as App)?.UpdateFavoriteRotation();
    }

    private readonly List<(string Source, bool Enabled)> _sourceRows = [];

    private void LoadSourceRows()
    {
        _sourceRows.Clear();
        foreach (var source in _settings.SourceOrder.Where(ApodSources.All.Contains).Distinct())
            _sourceRows.Add((source, true));
        foreach (var source in ApodSources.All.Where(source => !_sourceRows.Any(row => row.Source == source)))
            _sourceRows.Add((source, false));
        RenderSourceRows();
    }

    private void RenderSourceRows()
    {
        SourceRows.Children.Clear();
        for (var index = 0; index < _sourceRows.Count; index++)
        {
            var (source, enabled) = _sourceRows[index];
            var rowIndex = index;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var check = new System.Windows.Controls.Primitives.ToggleButton { IsChecked = enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Style = (Style)FindResource("FavoritesSwitchStyle") };
            DockPanel.SetDock(check, Dock.Right);
            var label = new TextBlock { Text = ApodSources.DisplayName(source), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0) };
            var sourceTooltip = ApodSources.Description(source) + Environment.NewLine + Environment.NewLine + "Enabled sources are checked in parallel.";
            row.ToolTip = sourceTooltip;
            label.ToolTip = sourceTooltip;
            check.ToolTip = enabled ? "Disable this source" : "Enable this source";
            check.Click += async (_, _) =>
            {
                _sourceRows[rowIndex] = (source, check.IsChecked == true);
                await SaveSourceRowsAsync();
            };
            row.Children.Add(check);
            row.Children.Add(label);
            SourceRows.Children.Add(row);
        }
    }

    private async Task SaveSourceRowsAsync()
    {
        _settings.SourceOrder = _sourceRows.Where(row => row.Enabled).Select(row => row.Source).ToList();
        await SaveSettingsAsync();
        StatusText.Text = _settings.SourceOrder.Count == 0
            ? "All image sources are disabled"
            : "Enabled sources: " + string.Join(", ", _settings.SourceOrder.Select(ApodSources.DisplayName));
    }

    private async void AccentSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || sender is not Button { Tag: string themeName }) return;
        _settings.ThemeName = themeName;
        ThemeService.Apply(themeName);
        UpdateAccentSwatches();
        await SaveSettingsAsync();
        StatusText.Text = $"{themeName} accent applied";
    }

    private void UpdateAccentSwatches()
    {
        var selected = ThemeService.NormalizeName(_settings.ThemeName);
        _settings.ThemeName = selected;
        var buttons = new[] { MintAccentButton, SkyAccentButton, VioletAccentButton, AmberAccentButton, CoralAccentButton, LimeAccentButton };
        foreach (var button in buttons)
        {
            var isSelected = string.Equals(button.Tag as string, selected, StringComparison.OrdinalIgnoreCase);
            button.BorderBrush = (System.Windows.Media.Brush)FindResource(isSelected ? "TextBrush" : "MutedBrush");
            button.BorderThickness = isSelected ? new Thickness(3) : new Thickness(1);
        }
    }

    private async void SaveApiKey_Click(object sender, RoutedEventArgs e)
    {
        _settings.ApiKey = string.IsNullOrWhiteSpace(ApiKeyText.Text) ? "DEMO_KEY" : ApiKeyText.Text.Trim();
        _settings.ProtectedApiKey = null;
        _settings.ApiKeyUnprotectFailed = false;
        await SaveSettingsAsync();
        StatusText.Text = "NASA API key saved";
    }

    private async Task ApplyAutomaticSourceAsync(ApodItem? preferredItem = null, bool immediateFavorite = false)
    {
        var items = await _library.GetItemsAsync();
        var item = _settings.FavoritesOnly
            ? FavoriteSelector.ChooseRandom(items.Where(candidate => candidate.IsImageAvailable).ToArray(), _settings.LastFavoritePath)
            : preferredItem is { IsImageAvailable: true } ? preferredItem : items.FirstOrDefault(candidate => candidate.IsImageAvailable);
        if (item is null)
        {
            if (_settings.FavoritesOnly) StatusText.Text = "Add a favorite before using favorites as the automatic source";
            return;
        }
        var applied = false;
        if (_settings.ApplyWallpaper)
        {
            try
            {
                if (immediateFavorite)
                {
                    WallpaperService.SetManual(item.FilePath, _settings);
                    applied = true;
                }
                else
                    applied = WallpaperService.SetAutomatic(item.FilePath, _settings);
            }
            catch (Exception exception) { StatusText.Text = $"Desktop update failed: {exception.Message}"; }
        }
        if (_settings.ApplyLockScreen && (!_settings.FavoritesOnly || _settings.CycleFavoritesOnLockScreen))
        {
            try { await LockScreenService.SetAsync(item.FilePath); applied = true; }
            catch (Exception exception) { StatusText.Text = $"Lock screen update unavailable: {exception.Message}"; }
        }
        if (applied)
        {
            if (_settings.FavoritesOnly) _settings.LastFavoritePath = item.FilePath;
            await SaveSettingsAsync();
            (Application.Current as App)?.UpdateFavoriteRotation();
        }
    }

    private async Task<ApodItem?> GetImageToApplyAsync()
    {
        if (!_settings.FavoritesOnly) return GetSelectedImage();
        var item = FavoriteSelector.ChooseRandom((await _library.GetItemsAsync()).Where(candidate => candidate.IsImageAvailable).ToArray(), _settings.LastFavoritePath);
        if (item is null)
        {
            StatusText.Text = "Add a favorite before applying favorites";
            return null;
        }
        _settings.LastFavoritePath = item.FilePath;
        await SaveSettingsAsync();
        StatusText.Text = $"Random favorite selected · {item.Date}";
        return item;
    }

    private ApodItem? GetSelectedImage()
    {
        var item = ActiveImageSelector.Select(
            MainTabs.SelectedIndex == 1,
            GalleryList.SelectedItem as ApodItem,
            _featuredItem);
        if (item is { IsImageAvailable: false })
        {
            StatusText.Text = item.HasImage
                ? "This image is still syncing; try again in a moment"
                : "This day has no still image to apply";
            return null;
        }
        return item;
    }

    private void ReconcileGalleryItems(IReadOnlyList<ApodItem> desiredItems)
    {
        if (_galleryItems.Count == 0)
        {
            foreach (var item in desiredItems) _galleryItems.Add(item);
            return;
        }
        if (_galleryItems.Count == desiredItems.Count &&
            _galleryItems.Select(item => item.Date).SequenceEqual(desiredItems.Select(item => item.Date)))
            return;
        var desiredDates = desiredItems.Select(item => item.Date).ToHashSet(StringComparer.Ordinal);
        for (var index = _galleryItems.Count - 1; index >= 0; index--)
            if (!desiredDates.Contains(_galleryItems[index].Date))
                _galleryItems.RemoveAt(index);

        for (var index = 0; index < desiredItems.Count; index++)
        {
            var desired = desiredItems[index];
            var existingIndex = _galleryItems.ToList().FindIndex(item => item.Date == desired.Date);
            if (existingIndex < 0)
            {
                _galleryItems.Insert(index, desired);
            }
            else if (existingIndex != index)
            {
                _galleryItems.Move(existingIndex, index);
            }
        }
    }

    private void UpdateLibraryCountText()
    {
        var count = _galleryItems.Count;
        LibraryCountText.Text = _showFavorites
            ? $"{count} favorite{(count == 1 ? "" : "s")}"
            : $"{count} image{(count == 1 ? "" : "s")}";
    }

    private Task SaveSettingsAsync() => SettingsService.SaveAsync(_settingsPath, _settings);

    private void Hide_Click(object sender, RoutedEventArgs e) => Close();

    private async void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        await UpdateWindowActivityAsync();

    private async void MainWindow_StateChanged(object? sender, EventArgs e) =>
        await UpdateWindowActivityAsync();

    private async Task UpdateWindowActivityAsync()
    {
        var active = IsVisible && WindowState != WindowState.Minimized;
        if (!IsVisible) _thumbnailCache.Clear();
        if (_windowVisible == active) return;
        _windowVisible = active;
        LoadingOverlay.Visibility = active && _imageLoading ? Visibility.Visible : Visibility.Collapsed;
        if (active)
        {
            if (IsLoaded) await RefreshAsync();
            return;
        }
        ++_refreshVersion;
        _librarySyncTimer.Stop();
        _thumbnailScanTimer.Stop();
        FeaturedImage.Source = null;
        _featuredBitmapKey = null;
        foreach (var image in _displayedThumbnails.Keys)
            image.Source = null;
        _displayedThumbnails.Clear();
        if (_galleryItems.Count > 0)
            _hiddenGallerySelection = (GalleryList.SelectedItem as ApodItem)?.Date;
        _galleryItems.Clear();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (AllowClose)
        {
            _librarySyncTimer.Stop();
            _thumbnailScanTimer.Stop();
            _library.FilesChangedExternally -= Library_FilesChangedExternally;
            return;
        }
        e.Cancel = true;
        if (_settings.CloseToTray)
        {
            Hide();
            return;
        }

        AllowClose = true;
        Application.Current.Shutdown();
    }

    private async void FavoriteCycleMinutes_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (!int.TryParse(FavoriteCycleMinutesTextBox.Text, out var interval) || interval is < 1 or > 10080)
        {
            FavoriteCycleMinutesTextBox.Text = _settings.FavoriteCycleIntervalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            StatusText.Text = "Enter an interval from 1 to 10080 minutes";
            return;
        }

        _settings.FavoriteCycleIntervalMinutes = interval;
        await SaveSettingsAsync();
        (Application.Current as App)?.UpdateFavoriteRotation();
        StatusText.Text = $"Favorite rotation · {_settings.FavoriteCycleIntervalMinutes} min";
    }

    private async void MinimumWallpaperHours_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (!int.TryParse(MinimumWallpaperHoursTextBox.Text, out var hours) || hours is < 1 or > 8760)
        {
            MinimumWallpaperHoursTextBox.Text = _settings.MinimumWallpaperHours.ToString(System.Globalization.CultureInfo.InvariantCulture);
            StatusText.Text = "Enter a minimum from 1 to 8760 hours";
            return;
        }
        _settings.MinimumWallpaperHours = hours;
        await SaveSettingsAsync();
        (Application.Current as App)?.UpdateFavoriteRotation();
        StatusText.Text = $"Minimum wallpaper duration · {hours} h";
    }

    private async void CycleFavoritesLockScreen_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.CycleFavoritesOnLockScreen = CycleFavoritesLockScreenCheck.IsChecked == true;
        await SaveSettingsAsync();
        (Application.Current as App)?.UpdateFavoriteRotation();
        StatusText.Text = _settings.CycleFavoritesOnLockScreen ? "Favorites will also rotate on lock screen" : "Lock screen rotation disabled";
    }

    private async void CloseToTray_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.CloseToTray = CloseToTrayCheck.IsChecked == true;
        await SaveSettingsAsync();
        StatusText.Text = _settings.CloseToTray ? "Closing will minimize to tray" : "Closing will exit AstroDay";
    }
}
