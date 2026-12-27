using System.Net;
using System.Text;
using AstroDay.Models;
using AstroDay.Services;
using Xunit;

namespace AstroDay.Tests;

public sealed class ApodServiceFallbackTests
{
    [Fact]
    public async Task DownloadDate_RacesImagesAndCancelsSlowerSourceWithoutOverwritingWinner()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var directory = Path.Combine(Path.GetTempPath(), "AstroDayTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                LibraryDirectory = Path.Combine(directory, "library"),
                SourceOrder = [ApodSources.Api, ApodSources.Article]
            };
            using var library = new LibraryService(settings.LibraryDirectory, Path.Combine(directory, "settings.json"), settings);
            var handler = new RacingImageHandler();
            using var client = new HttpClient(handler);
            var service = new ApodService(library, settings, client);

            var item = await service.DownloadDateAsync(new DateOnly(2026, 10, 31), cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);

            Assert.NotNull(item);
            Assert.Equal("Fast article", item.Title);
            Assert.Equal("fast image", await File.ReadAllTextAsync(item.FilePath, cancellation.Token));
            Assert.True(handler.SlowImageCanceled);
            Assert.Single(await library.GetItemsAsync());
        }
        finally
        {
            cancellation.Cancel();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadDate_DoesNotSaveEarlyVideoResultBeforeImageSourceFinishes()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "AstroDayTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                LibraryDirectory = Path.Combine(directory, "library"),
                SourceOrder = [ApodSources.Api, ApodSources.Article]
            };
            using var library = new LibraryService(settings.LibraryDirectory, Path.Combine(directory, "settings.json"), settings);
            using var client = new HttpClient(new VideoFirstHandler());
            var service = new ApodService(library, settings, client);

            var item = await service.DownloadDateAsync(new DateOnly(2026, 10, 31), token);

            Assert.NotNull(item);
            Assert.True(item.HasImage);
            Assert.Equal("Still image", item.Title);
            Assert.True((await library.GetByDateAsync("2026-10-31"))!.HasImage);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task DownloadDate_FallsBackToVideoArticleAfterApiTimeout()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "AstroDayTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                ApiKey = "DEMO_KEY",
                LibraryDirectory = Path.Combine(directory, "library"),
                SourceOrder = [ApodSources.Api, ApodSources.Article]
            };
            var library = new LibraryService(settings.LibraryDirectory, Path.Combine(directory, "settings.json"), settings);
            var handler = new TimedOutApiVideoHandler();
            using var client = new HttpClient(handler);
            var service = new ApodService(library, settings, client);

            var item = await service.DownloadDateAsync(new DateOnly(2026, 12, 9), token);

            Assert.NotNull(item);
            Assert.False(item.HasImage);
            Assert.Equal("Gaia Discovers Thousands of Potential Exoplanets", item.Title);
            Assert.Equal(1, handler.ApiRequests);
            Assert.Equal(1, handler.ArticleRequests);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task DownloadDate_FallsBackToWordPressLookupWhenArticleSearchMisses()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "AstroDayTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                ApiKey = "DEMO_KEY",
                LibraryDirectory = Path.Combine(directory, "library"),
                SourceOrder = [ApodSources.Article]
            };
            var library = new LibraryService(settings.LibraryDirectory, Path.Combine(directory, "settings.json"), settings);
            var handler = new ArticleLookupHandler();
            using var client = new HttpClient(handler);
            var service = new ApodService(library, settings, client);

            var item = await service.DownloadDateAsync(new DateOnly(2026, 8, 12), token);

            Assert.NotNull(item);
            Assert.True(item.HasImage);
            Assert.Equal("Perseids over a Little Planet", item.Title);
            Assert.Equal(1, handler.ImageRequests);
            Assert.Equal(1, handler.LookupRequests);
            Assert.Equal(2, handler.ArticleRequests);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task DownloadDate_FallsBackToWebsiteArticleAfterApiRateLimit()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "AstroDayTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                ApiKey = "DEMO_KEY",
                LibraryDirectory = Path.Combine(directory, "library"),
                SourceOrder = [ApodSources.Api, ApodSources.Article]
            };
            var library = new LibraryService(settings.LibraryDirectory, Path.Combine(directory, "settings.json"), settings);
            var handler = new RateLimitedApiHandler();
            using var client = new HttpClient(handler);
            var service = new ApodService(library, settings, client);

            var item = await service.DownloadDateAsync(new DateOnly(2026, 10, 31), token);

            Assert.NotNull(item);
            Assert.True(item.HasImage);
            Assert.Equal("Night on a Spooky Planet", item.Title);
            Assert.Contains("Night on a Spooky Planet", item.Explanation);
            Assert.Equal(1, handler.ApiRequests);
            Assert.Equal(1, handler.ArticleRequests);
            Assert.Equal(1, handler.ImageRequests);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class RateLimitedApiHandler : HttpMessageHandler
    {
        public int ApiRequests { get; private set; }
        public int ArticleRequests { get; private set; }
        public int ImageRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host.Equals("api.nasa.gov", StringComparison.OrdinalIgnoreCase))
            {
                ApiRequests++;
                return JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"code":"OVER_RATE_LIMIT"}}""");
            }

            if (request.RequestUri.Host.Equals("science.nasa.gov", StringComparison.OrdinalIgnoreCase))
            {
                ArticleRequests++;
                const string content = """
                    <a href="https://assets.science.nasa.gov/content/dam/science/cds/apod/apod/Hverir_Vetter_1300.jpg">
                      <img src="https://assets.science.nasa.gov/dynamicimage/assets/science/cds/apod/apod/Hverir_Vetter_1300.jpg?w=1300" />
                    </a>
                    <p><strong>Explanation:</strong> Night on a Spooky Planet over Iceland.</p>
                    """;
                var json = $$"""
                    [{
                      "title":{"rendered":"APOD: 2026 October 31 – Night on a Spooky Planet"},
                      "content":{"rendered":{{System.Text.Json.JsonSerializer.Serialize(content)}}}
                    }]
                    """;
                return JsonResponse(HttpStatusCode.OK, json);
            }
            if (request.RequestUri.Host.Equals("assets.science.nasa.gov", StringComparison.OrdinalIgnoreCase))
            {
                ImageRequests++;
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("jpeg-bytes")),
                    RequestMessage = request
                };
                response.Content.Headers.ContentType = new("image/jpeg");
                return Task.FromResult(response);
            }
            return JsonResponse(HttpStatusCode.NotFound, "");
        }

        private static Task<HttpResponseMessage> JsonResponse(HttpStatusCode statusCode, string content) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
    }

    private sealed class RacingImageHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _slowImageStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SlowImageCanceled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.nasa.gov")
                return Json("""{"date":"2026-10-31","title":"Slow API","media_type":"image","url":"https://assets.science.nasa.gov/slow.jpg"}""");
            if (uri.Host == "science.nasa.gov")
            {
                const string content = """<img src="https://assets.science.nasa.gov/content/dam/science/cds/apod/apod/fast.jpg" />""";
                return Json(System.Text.Json.JsonSerializer.Serialize(new[]
                {
                    new { title = new { rendered = "APOD: 2026 October 31 – Fast article" }, content = new { rendered = content } }
                }));
            }
            if (uri.AbsolutePath.EndsWith("slow.jpg", StringComparison.Ordinal))
            {
                _slowImageStarted.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    SlowImageCanceled = true;
                    throw;
                }
            }
            await _slowImageStarted.Task.WaitAsync(cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fast image") };
            response.Content.Headers.ContentType = new("image/jpeg");
            return response;
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    private sealed class VideoFirstHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.nasa.gov")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"date":"2026-10-31","title":"Video","media_type":"video"}""", Encoding.UTF8, "application/json")
                };
            await Task.Delay(50, cancellationToken);
            if (uri.Host == "science.nasa.gov")
            {
                const string content = """<img src="https://assets.science.nasa.gov/content/dam/science/cds/apod/apod/fast.jpg" />""";
                var json = System.Text.Json.JsonSerializer.Serialize(new[]
                {
                    new { title = new { rendered = "APOD: 2026 October 31 – Still image" }, content = new { rendered = content } }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("still image") };
            response.Content.Headers.ContentType = new("image/jpeg");
            return response;
        }
    }

    private sealed class TimedOutApiVideoHandler : HttpMessageHandler
    {
        public int ApiRequests { get; private set; }
        public int ArticleRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host.Equals("api.nasa.gov", StringComparison.OrdinalIgnoreCase))
            {
                ApiRequests++;
                throw new TaskCanceledException("The request timed out.");
            }
            if (request.RequestUri.Host.Equals("science.nasa.gov", StringComparison.OrdinalIgnoreCase))
            {
                ArticleRequests++;
                const string content = """
                    <video><source src="https://assets.science.nasa.gov/content/dam/science/cds/apod/apod/2026/december/aurora_variable_planetary_transits_offset_4K.mp4" type="video/mp4"></video>
                    <p><strong>Explanation:</strong> Today's video depicts 963 twinkling lights.</p>
                    """;
                var json = $$"""
                    [{
                      "title":{"rendered":"APOD: 2026 December 9 – Gaia Discovers Thousands of Potential Exoplanets"},
                      "content":{"rendered":{{System.Text.Json.JsonSerializer.Serialize(content)}}}
                    }]
                    """;
                return JsonResponse(HttpStatusCode.OK, json);
            }
            return JsonResponse(HttpStatusCode.NotFound, "");
        }

        private static Task<HttpResponseMessage> JsonResponse(HttpStatusCode statusCode, string content) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
    }

    private sealed class ArticleLookupHandler : HttpMessageHandler
    {
        public int ImageRequests { get; private set; }
        public int LookupRequests { get; private set; }
        public int ArticleRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("/wp/v2/image-article", StringComparison.Ordinal) &&
                uri.Query.Contains("search=", StringComparison.Ordinal))
            {
                ArticleRequests++;
                return JsonResponse(HttpStatusCode.OK, "[]");
            }
            if (uri.AbsolutePath.EndsWith("/wp/v2/search", StringComparison.Ordinal))
            {
                LookupRequests++;
                return JsonResponse(HttpStatusCode.OK, """
                    [{
                      "id":1275326,
                      "title":"APOD: 2026 August 12 &#8211; Perseids over a Little Planet",
                      "url":"https://science.nasa.gov/image-article/apod/apod-2026-august-12-perseids-over-a-little-planet/"
                    }]
                    """);
            }
            if (uri.AbsolutePath.EndsWith("/wp/v2/image-article/1275326", StringComparison.Ordinal))
            {
                ArticleRequests++;
                const string content = """
                    <img src="https://assets.science.nasa.gov/dynamicimage/assets/science/cds/apod/apod/2026/august/A_Planet_of_Meteors.jpg?w=2048" />
                    <p><strong>Explanation:</strong> Perseids over a Little Planet.</p>
                    """;
                return JsonResponse(HttpStatusCode.OK, $$"""
                    {
                      "title":{"rendered":"APOD: 2026 August 12 – Perseids over a Little Planet"},
                      "link":"https://science.nasa.gov/image-article/apod/apod-2026-august-12-perseids-over-a-little-planet/",
                      "content":{"rendered":{{System.Text.Json.JsonSerializer.Serialize(content)}}}
                    }
                    """);
            }
            if (uri.Host.Equals("assets.science.nasa.gov", StringComparison.OrdinalIgnoreCase))
            {
                ImageRequests++;
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("jpeg-bytes")),
                    RequestMessage = request
                };
                response.Content.Headers.ContentType = new("image/jpeg");
                return Task.FromResult(response);
            }
            return JsonResponse(HttpStatusCode.NotFound, "");
        }

        private static Task<HttpResponseMessage> JsonResponse(HttpStatusCode statusCode, string content) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
    }
}
