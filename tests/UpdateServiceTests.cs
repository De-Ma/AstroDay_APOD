using System.Net;
using System.Text;
using AstroDay.Models;
using AstroDay.Services;
using Xunit;

namespace AstroDay.Tests;

[Collection("Settings service")]
public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("v2.0.0-beta.1", "2.0.0")]
    public void TryParseVersion_AcceptsReleaseTags(string tag, string expected)
    {
        Assert.True(UpdateService.TryParseVersion(tag, out var version));
        Assert.Equal(new Version(expected), version);
    }

    [Fact]
    public async Task CheckAsync_ReportsNewerGithubRelease()
    {
        var handler = new StaticResponseHandler("""
            {
              "tag_name":"v1.2.0",
              "html_url":"https://github.com/De-Ma/AstroDay_APOD/releases/tag/v1.2.0",
              "name":"AstroDay 1.2.0",
              "assets":[
                {
                  "name":"AstroDay-Setup-v1.2.0.exe",
                  "browser_download_url":"https://github.com/De-Ma/AstroDay_APOD/releases/download/v1.2.0/AstroDay-Setup-v1.2.0.exe"
                }
              ]
            }
            """);
        using var client = new HttpClient(handler);
        var service = new UpdateService(client);

        var result = await service.CheckAsync(new Version(1, 1, 0), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(result.IsUpdateAvailable);
        Assert.Equal(new Version(1, 2, 0), result.LatestVersion);
        Assert.Equal("AstroDay 1.2.0", result.ReleaseName);
        Assert.EndsWith("AstroDay-Setup-v1.2.0.exe", result.InstallerUrl);
    }

    [Theory]
    [InlineData("1.5.2.0", "1.5.2", true, true)]
    [InlineData("1.5.2.0", "1.5.2", false, false)]
    [InlineData("1.5.2.0", "1.5.1", true, false)]
    [InlineData("1.5.2.0", "1.5.3", true, true)]
    public void IsUpdateAvailable_HandlesPrereleaseAndRevision(string current, string latest, bool prerelease, bool expected)
    {
        var result = new UpdateCheckResult(new Version(current), new Version(latest), "", "", null, prerelease);
        Assert.Equal(expected, result.IsUpdateAvailable);
    }

    [Fact]
    public async Task Settings_RoundTripWallpaperPlacement()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "AstroDay-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            await SettingsService.SaveAsync(path, new AppSettings { WallpaperPlacement = "Fit" }, cancellationToken);

            var loaded = await SettingsService.LoadAsync(path, cancellationToken);

            Assert.Equal("Fit", loaded.WallpaperPlacement);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Settings_RoundTripWallpaperDurationAndTimestamp()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AstroDay-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            var changed = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            await SettingsService.SaveAsync(path, new AppSettings { MinimumWallpaperHours = 48, LastWallpaperChangedUtc = changed }, TestContext.Current.CancellationToken);
            var loaded = await SettingsService.LoadAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(48, loaded.MinimumWallpaperHours);
            Assert.Equal(changed, loaded.LastWallpaperChangedUtc);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void AutomaticWallpaper_RespectsMinimumAcrossRestartAndClockChanges()
    {
        var changed = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var settings = new AppSettings { LastWallpaperChangedUtc = changed };
        Assert.False(WallpaperService.CanChangeAutomatically(settings, changed.AddHours(41).AddMinutes(59)));
        Assert.True(WallpaperService.CanChangeAutomatically(settings, changed.AddHours(42)));
        Assert.False(WallpaperService.CanChangeAutomatically(settings, changed.AddHours(-1)));
        settings.MinimumWallpaperHours = 48;
        Assert.False(WallpaperService.CanChangeAutomatically(settings, changed.AddHours(42)));
        Assert.True(WallpaperService.CanChangeAutomatically(settings, changed.AddHours(48)));
    }

    [Fact]
    public void AutomaticWallpaper_OnlyRecordsSuccessfulChangesAfterMinimum()
    {
        var changed = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var settings = new AppSettings { CurrentWallpaperPath = "old.jpg", LastWallpaperChangedUtc = changed };
        var calls = 0;
        void Apply(string path, string? placement) => calls++;

        Assert.False(WallpaperService.SetAutomatic("new.jpg", settings, changed.AddHours(41), Apply));
        Assert.False(WallpaperService.SetAutomatic("old.jpg", settings, changed.AddHours(42), Apply));
        Assert.Equal(0, calls);
        Assert.Equal(changed, settings.LastWallpaperChangedUtc);
        Assert.Throws<InvalidOperationException>(() =>
            WallpaperService.SetAutomatic("new.jpg", settings, changed.AddHours(42), (_, _) => throw new InvalidOperationException()));
        Assert.Equal("old.jpg", settings.CurrentWallpaperPath);
        Assert.Equal(changed, settings.LastWallpaperChangedUtc);
        Assert.True(WallpaperService.SetAutomatic("new.jpg", settings, changed.AddHours(42), Apply));
        Assert.Equal(1, calls);
        Assert.Equal("new.jpg", settings.CurrentWallpaperPath);
        Assert.Equal(changed.AddHours(42), settings.LastWallpaperChangedUtc);
    }

    [Fact]
    public void ManualWallpaper_OverridesMinimumAndStartsANewInterval()
    {
        var changed = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var settings = new AppSettings { CurrentWallpaperPath = "old.jpg", LastWallpaperChangedUtc = changed };
        var selectedPath = "";

        WallpaperService.SetManual("favorite.jpg", settings, changed.AddHours(1), (path, _) => selectedPath = path);

        Assert.Equal("favorite.jpg", selectedPath);
        Assert.Equal("favorite.jpg", settings.CurrentWallpaperPath);
        Assert.Equal(changed.AddHours(1), settings.LastWallpaperChangedUtc);
        Assert.False(WallpaperService.CanChangeAutomatically(settings, changed.AddHours(42)));
        Assert.True(WallpaperService.CanChangeAutomatically(settings, changed.AddHours(43)));
    }

    private sealed class StaticResponseHandler(string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
            return Task.FromResult(response);
        }
    }
}
