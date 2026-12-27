namespace AstroDay.Services;

internal sealed class ThumbnailCache<T> where T : class
{
    private readonly Dictionary<string, (long Ticks, T Thumbnail)> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int Generation { get; private set; }

    public bool TryGet(string path, long ticks, out T? thumbnail)
    {
        if (_entries.TryGetValue(path, out var entry) && entry.Ticks == ticks)
        {
            thumbnail = entry.Thumbnail;
            return true;
        }

        thumbnail = null;
        return false;
    }

    public bool Store(string path, long ticks, T thumbnail, int generation)
    {
        if (generation != Generation) return false;
        _entries[path] = (ticks, thumbnail);
        return true;
    }

    public void Clear()
    {
        Generation++;
        _entries.Clear();
    }
}
