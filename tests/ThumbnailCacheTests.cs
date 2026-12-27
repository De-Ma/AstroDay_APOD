using AstroDay.Services;
using Xunit;

namespace AstroDay.Tests;

public sealed class ThumbnailCacheTests
{
    [Fact]
    public void Cache_RetainsAllViewedThumbnailsUntilCleared()
    {
        var cache = new ThumbnailCache<object>();
        var thumbnails = Enumerable.Range(0, 200).Select(_ => new object()).ToArray();

        for (var index = 0; index < thumbnails.Length; index++)
            Assert.True(cache.Store($"image-{index}", 1, thumbnails[index], cache.Generation));

        for (var index = 0; index < thumbnails.Length; index++)
        {
            Assert.True(cache.TryGet($"image-{index}", 1, out var cached));
            Assert.Same(thumbnails[index], cached);
        }

        cache.Clear();
        Assert.False(cache.TryGet("image-0", 1, out _));
    }

    [Fact]
    public void Cache_InvalidatesChangedFilesAndRejectsLateDecodesAfterClear()
    {
        var cache = new ThumbnailCache<object>();
        var generation = cache.Generation;
        var original = new object();
        var replacement = new object();

        Assert.True(cache.Store("IMAGE.jpg", 1, original, generation));
        Assert.True(cache.TryGet("image.jpg", 1, out var cached));
        Assert.Same(original, cached);
        Assert.False(cache.TryGet("image.jpg", 2, out _));
        Assert.True(cache.Store("image.jpg", 2, replacement, generation));
        Assert.False(cache.TryGet("image.jpg", 1, out _));

        cache.Clear();
        Assert.False(cache.Store("image.jpg", 2, replacement, generation));
        Assert.False(cache.TryGet("image.jpg", 2, out _));
        Assert.True(cache.Store("image.jpg", 2, replacement, cache.Generation));
        Assert.True(cache.TryGet("image.jpg", 2, out cached));
        Assert.Same(replacement, cached);
    }
}
