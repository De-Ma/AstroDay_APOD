using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AstroDay.Models;
using HtmlAgilityPack;
using static AstroDay.Services.ApodParsing;

namespace AstroDay.Services;

public sealed class ApodService
{
    private readonly HttpClient _client;
    private readonly LibraryService _library;
    private readonly AppSettings _settings;
    private const int MaxAttempts = 3;

    public ApodService(LibraryService library, AppSettings settings, HttpClient? client = null)
    {
        _library = library;
        _settings = settings;
        _client = client ?? CreateHttpClient();
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AstroDay/1.0");
        return client;
    }

    public Task<ApodItem?> DownloadTodayAsync(CancellationToken cancellationToken) =>
        DownloadDateAsync(ApodToday(DateTime.UtcNow), cancellationToken);

    public Task<ApodItem?> DownloadLatestStillImageAsync(CancellationToken cancellationToken) =>
        RecentImageFinder.FindLatestAsync(
            ApodToday(DateTime.UtcNow),
            (date, token) => DownloadDateAsync(date, token),
            cancellationToken);

    public async Task<ApodItem?> DownloadDateAsync(DateOnly date, CancellationToken cancellationToken, bool forceRefresh = false)
    {
        if (date > ApodToday(DateTime.UtcNow))
            return null;

        var dateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!forceRefresh)
        {
            var cached = await _library.GetByDateAsync(dateText);
            if (cached is not null && (!cached.HasImage || cached.FileSizeBytes is not null))
                return cached;
            // Image entries created before integrity metadata was added are refreshed once.
        }

        var sources = _settings.SourceOrder.Where(ApodSources.All.Contains).Distinct().ToArray();
        if (sources.Length == 0)
            throw new InvalidOperationException("No image source is enabled. Enable at least one source in Settings.");

        using var raceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = sources.Select(source => FindSourceAsync(source, date, forceRefresh, raceCancellation.Token)).ToList();
        var errors = new List<string>();
        var stagedPaths = new List<string>();
        ApodItem? textOnly = null;
        SourceCandidate? olderCandidate = null;
        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var result = await finished;
                if (result.StagedPath is not null) stagedPaths.Add(result.StagedPath);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Error is not null)
                {
                    errors.Add($"{ApodSources.DisplayName(result.Source)}: {result.Error}");
                    continue;
                }
                if (result.TextOnly is not null)
                {
                    textOnly ??= result.TextOnly;
                    continue;
                }
                if (result.Candidate is not { } candidate) continue;
                if (candidate.Item.Date != dateText)
                {
                    olderCandidate ??= candidate;
                    continue;
                }
                try
                {
                    await raceCancellation.CancelAsync();
                    await using var image = File.OpenRead(result.StagedPath!);
                    var item = await _library.SaveDownloadAsync(candidate.Item, image, cancellationToken);
                    return item;
                }
                catch (InvalidDataException error) when (!cancellationToken.IsCancellationRequested)
                {
                    errors.Add($"{ApodSources.DisplayName(result.Source)}: {error.Message}");
                }
            }
            if (textOnly is not null) return await _library.SaveTextOnlyAsync(textOnly);
            if (olderCandidate is not null)
            {
                if (olderCandidate.Existing is not null) return olderCandidate.Existing;
                var path = await StageImageAsync(olderCandidate, cancellationToken);
                stagedPaths.Add(path);
                await using var image = File.OpenRead(path);
                return await _library.SaveDownloadAsync(olderCandidate.Item, image, cancellationToken);
            }
            if (errors.Count == 0) return null;
            throw new HttpRequestException("All enabled image sources failed.\n\n" + string.Join("\n\n", errors));
        }
        finally
        {
            await raceCancellation.CancelAsync();
            try { await Task.WhenAll(pending); }
            finally
            {
                stagedPaths.AddRange(pending.Where(task => task.IsCompletedSuccessfully && task.Result.StagedPath is not null)
                    .Select(task => task.Result.StagedPath!));
                foreach (var path in stagedPaths)
                    File.Delete(path);
            }
        }
    }

    private async Task<SourceResult> FindSourceAsync(string source, DateOnly date, bool forceRefresh, CancellationToken cancellationToken)
    {
        try
        {
            var candidate = source switch
            {
                ApodSources.Api => await DownloadFromApiAsync(date, cancellationToken),
                ApodSources.Article => await DownloadFromArticleSearchAsync(date, cancellationToken),
                ApodSources.Page => await DownloadFromPageAsync(date, forceRefresh, cancellationToken),
                _ => null
            };
            var stagedPath = candidate is not null && candidate.Existing is null &&
                candidate.Item.Date == date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    ? await StageImageAsync(candidate, cancellationToken)
                    : null;
            return new(source, candidate, null, null, stagedPath);
        }
        catch (NoStillImageException noImage)
        {
            return new(source, null, noImage.Item, null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(source, null, null, null, null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidDataException or IOException or KeyNotFoundException)
        {
            return new(source, null, null, error.Message, null);
        }
    }

    private sealed record SourceCandidate(ApodItem Item, IEnumerable<string?> ImageUrls, ApodItem? Existing = null);
    private sealed record SourceResult(string Source, SourceCandidate? Candidate, ApodItem? TextOnly, string? Error, string? StagedPath);

    private sealed class NoStillImageException(ApodItem item) : Exception
    {
        public ApodItem Item { get; } = item;
    }

    private async Task<SourceCandidate?> DownloadFromApiAsync(DateOnly date, CancellationToken cancellationToken)
    {
        var dateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var apiKey = Uri.EscapeDataString(string.IsNullOrWhiteSpace(_settings.ApiKey) ? "DEMO_KEY" : _settings.ApiKey.Trim());
        var metadataUrl = $"https://api.nasa.gov/planetary/apod?api_key={apiKey}&date={dateText}&thumbs=true";
        using var response = await GetWithRetryAsync(metadataUrl, "NASA APOD API", cancellationToken);
        await using var metadataStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var metadata = await JsonSerializer.DeserializeAsync<ApodResponse>(metadataStream, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("NASA returned an empty image record.");
        if (!DateOnly.TryParseExact(metadata.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var returnedDate) || returnedDate != date)
            throw new InvalidDataException("NASA returned APOD metadata for an unexpected date.");

        if (!string.Equals(metadata.MediaType, "image", StringComparison.OrdinalIgnoreCase))
            throw new NoStillImageException(new ApodItem
            {
                Date = metadata.Date,
                Title = metadata.Title ?? "NASA Astronomy Picture of the Day",
                Explanation = metadata.Explanation ?? ""
            });

        return new SourceCandidate(new ApodItem
        {
            Date = metadata.Date,
            Title = metadata.Title ?? "NASA Astronomy Picture of the Day",
            Explanation = metadata.Explanation ?? ""
        }, [metadata.HdUrl, metadata.Url]);
    }

    private async Task<SourceCandidate?> DownloadFromPageAsync(DateOnly requestedDate, bool forceRefresh, CancellationToken cancellationToken)
    {
        // The page only shows the current day; apod.nasa.gov/apod/apYYMMDD.html now redirects to it.
        if (requestedDate < ApodToday(DateTime.UtcNow))
            throw new InvalidDataException("The APOD webpage only shows today's picture.");
        var pageUrl = "https://science.nasa.gov/apod/";
        {
            using var response = await GetWithRetryAsync(pageUrl, "NASA APOD webpage", cancellationToken);
            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            var document = new HtmlAgilityPack.HtmlDocument();
            document.LoadHtml(html);
            var pageText = Regex.Replace(HtmlEntity.DeEntitize(document.DocumentNode.InnerText), @"\s+", " ").Trim();
            var actualDate = ExtractPageDate(pageText) ??
                throw new InvalidDataException("NASA's APOD webpage did not include a recognizable publication date.");

            // NASA may still show yesterday's picture; don't re-download or overwrite a day we already have.
            if (!forceRefresh && actualDate != requestedDate &&
                await _library.GetByDateAsync(actualDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) is { } existing)
                return new SourceCandidate(existing, [], existing);

            var imageUrls = FindApodImageUrls(html, actualDate).ToList();
            string title = "";
            if (imageUrls.Count > 0)
            {
                title = HtmlEntity.DeEntitize(document.DocumentNode
                    .SelectSingleNode("//h1[contains(., 'Astronomy Picture of the Day')]/following::h2[1]")?.InnerText ?? "").Trim();
            }
            else
            {
                return null;
            }
            if (string.IsNullOrWhiteSpace(title) || title.StartsWith("Image Credit", StringComparison.OrdinalIgnoreCase))
                title = "NASA Astronomy Picture of the Day";

            return new SourceCandidate(new ApodItem
            {
                Date = actualDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Title = title,
                Explanation = ExtractExplanation(pageText)
            }, imageUrls);
        }
    }

    public async Task<string> FindApodPageUrlAsync(DateOnly date, CancellationToken cancellationToken)
    {
        if (date >= ApodToday(DateTime.UtcNow)) return ApodParsing.ApodHomeUrl;
        try
        {
            using var response = await GetWithRetryAsync(ApodParsing.ArticleSearchUrl(date, "title,link"), "NASA APOD article search", cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            foreach (var entry in json.RootElement.EnumerateArray())
            {
                var rawTitle = HtmlEntity.DeEntitize(entry.GetProperty("title").GetProperty("rendered").GetString() ?? "");
                var link = entry.GetProperty("link").GetString();
                if (ApodParsing.MatchArticleTitle(rawTitle, date) is not null && ApodParsing.IsNasaHttpsUrl(link))
                    return link!;
            }
            var searchArticle = await FindArticleWithLookupSearchAsync(date, "title,link", cancellationToken);
            if (searchArticle is not null)
                return searchArticle.Link;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        return ApodParsing.ApodArchiveUrl;
    }

    private async Task<SourceCandidate> DownloadFromArticleSearchAsync(DateOnly date, CancellationToken cancellationToken)
    {
        var label = ApodParsing.DateLabel(date);
        var searchUrl = ApodParsing.ArticleSearchUrl(date, "title,content");
        using var response = await GetWithRetryAsync(searchUrl, "NASA APOD article search", cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        foreach (var entry in json.RootElement.EnumerateArray())
        {
            var rawTitle = HtmlEntity.DeEntitize(entry.GetProperty("title").GetProperty("rendered").GetString() ?? "");
            var titleMatch = ApodParsing.MatchArticleTitle(rawTitle, date);
            if (titleMatch is null) continue;

            var content = entry.GetProperty("content").GetProperty("rendered").GetString() ?? "";
            return ReadArticle(date, titleMatch, content);
        }

        var searchArticle = await FindArticleWithLookupSearchAsync(date, "title,content", cancellationToken);
        if (searchArticle is not null)
            return ReadArticle(date, searchArticle.Title, searchArticle.Content);

        throw new InvalidDataException($"NASA has no APOD article with a still image for {label}.");
    }

    private async Task<ArticleLookup?> FindArticleWithLookupSearchAsync(
        DateOnly date,
        string fields,
        CancellationToken cancellationToken)
    {
        using var response = await GetWithRetryAsync(ApodParsing.ArticleLookupSearchUrl(date), "NASA APOD lookup search", cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        foreach (var entry in json.RootElement.EnumerateArray())
        {
            var rawTitle = HtmlEntity.DeEntitize(entry.GetProperty("title").GetString() ?? "");
            var titleMatch = ApodParsing.MatchArticleTitle(rawTitle, date);
            if (titleMatch is null || !entry.TryGetProperty("id", out var idProperty) ||
                !idProperty.TryGetInt32(out var articleId))
                continue;

            using var articleResponse = await GetWithRetryAsync(
                ApodParsing.ArticleLookupUrl(articleId, fields), "NASA APOD article lookup", cancellationToken);
            await using var articleStream = await articleResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var articleJson = await JsonDocument.ParseAsync(articleStream, cancellationToken: cancellationToken);
            var root = articleJson.RootElement;
            var link = root.TryGetProperty("link", out var linkProperty) ? linkProperty.GetString() ?? "" : "";
            var content = root.TryGetProperty("content", out var contentProperty) &&
                contentProperty.TryGetProperty("rendered", out var renderedProperty)
                    ? renderedProperty.GetString() ?? ""
                    : "";
            return new ArticleLookup(articleId, titleMatch, link, content);
        }
        return null;
    }

    private static SourceCandidate ReadArticle(
        DateOnly date,
        string title,
        string content)
    {
        var document = new HtmlAgilityPack.HtmlDocument();
        document.LoadHtml(content);
        var text = Regex.Replace(HtmlEntity.DeEntitize(document.DocumentNode.InnerText), @"\s+", " ").Trim();
        var imageUrls = ApodParsing.FindApodImageUrls(content, date).ToList();
        if (imageUrls.Count == 0)
            throw new NoStillImageException(new ApodItem
            {
                Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Title = title,
                Explanation = ExtractExplanation(text)
            });

        return new SourceCandidate(new ApodItem
        {
            Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Title = title,
            Explanation = ExtractExplanation(text)
        }, imageUrls);
    }

    private async Task<string> StageImageAsync(SourceCandidate candidate, CancellationToken cancellationToken)
    {
        Exception? lastDownloadError = null;
        foreach (var imageUrl in candidate.ImageUrls)
        {
            if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var parsedUrl) || parsedUrl.Scheme != Uri.UriSchemeHttps || IsPlaceholderImageUrl(imageUrl))
                continue;
            if (!(parsedUrl.Host.Equals("nasa.gov", StringComparison.OrdinalIgnoreCase) || parsedUrl.Host.EndsWith(".nasa.gov", StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                using var imageResponse = await GetWithRetryAsync(parsedUrl.ToString(), "NASA image download", cancellationToken);
                if (imageResponse.Content.Headers.ContentLength is > 100 * 1024 * 1024)
                    throw new InvalidDataException("The APOD image exceeds AstroDay's 100 MB download limit.");
                var mediaType = imageResponse.Content.Headers.ContentType?.MediaType;
                if (mediaType is not null && (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"NASA image URL returned unexpected content type '{mediaType}'.");
                await using var imageStream = await imageResponse.Content.ReadAsStreamAsync(cancellationToken);
                var path = Path.GetTempFileName();
                try
                {
                    await using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                    {
                        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var buffer = new byte[65536];
                        long total = 0;
                        while (true)
                        {
                            readTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                            int count;
                            try { count = await imageStream.ReadAsync(buffer.AsMemory(), readTimeout.Token); }
                            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
                            {
                                throw new HttpRequestException("NASA image download stopped responding.", error);
                            }
                            readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                            if (count == 0) break;
                            total += count;
                            if (total > 100L * 1024 * 1024)
                                throw new InvalidDataException("The APOD image exceeds AstroDay's 100 MB download limit.");
                            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                        }
                        if (total == 0) throw new InvalidDataException("NASA returned an empty image.");
                    }
                    candidate.Item.ImageUrl = parsedUrl.ToString();
                    return path;
                }
                catch
                {
                    File.Delete(path);
                    throw;
                }
            }
            catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
            {
                lastDownloadError = exception;
            }
            catch (InvalidDataException exception) when (!cancellationToken.IsCancellationRequested)
            {
                lastDownloadError = exception;
            }
        }

        throw new InvalidDataException("NASA returned no downloadable image. The high-resolution and standard image URLs both failed.", lastDownloadError);
    }

    private async Task<HttpResponseMessage> GetWithRetryAsync(string url, string stage, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException($"{stage} timed out.", error);
            }
            catch (HttpRequestException) when (attempt < MaxAttempts && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                continue;
            }

            if (response.IsSuccessStatusCode) return response;

            var statusCode = response.StatusCode;
            var reason = response.ReasonPhrase;
            if (attempt < MaxAttempts && IsTransient(statusCode) && statusCode != System.Net.HttpStatusCode.TooManyRequests)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta;
                response.Dispose();
                var delay = retryAfter is { } requestedDelay && requestedDelay <= TimeSpan.FromSeconds(15)
                    ? requestedDelay
                    : TimeSpan.FromSeconds(attempt);
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            var details = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            if (details.Length > 300) details = details[..300];
            var message = $"{stage} failed with HTTP {(int)statusCode} {reason}.";
            if (!string.IsNullOrWhiteSpace(details)) message += $" {details}";
            throw new HttpRequestException(message, null, statusCode);
        }

        throw new HttpRequestException($"{stage} failed after {MaxAttempts} attempts.");
    }

    private static bool IsTransient(System.Net.HttpStatusCode statusCode) =>
        statusCode == System.Net.HttpStatusCode.RequestTimeout ||
        statusCode == System.Net.HttpStatusCode.TooManyRequests ||
        (int)statusCode >= 500;

    private sealed class ApodResponse
    {
        [JsonPropertyName("date")] public string Date { get; set; } = "";
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("explanation")] public string? Explanation { get; set; }
        [JsonPropertyName("media_type")] public string? MediaType { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("hdurl")] public string? HdUrl { get; set; }
    }

    private sealed record ArticleLookup(int Id, string Title, string Link, string Content);
}
