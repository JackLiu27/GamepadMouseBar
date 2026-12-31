namespace GamepadMouseBar.Core;

/// <summary>
/// A value cached for at most <see cref="MaxAgeMs"/> on a monotonic millisecond clock
/// (Environment.TickCount64). Not thread-safe: the owner holds its own lock.
///
/// "Never stamped" is an explicit null, not a sentinel timestamp. The old InputServiceInstaller
/// caches used long.MinValue for that, and in unchecked C# arithmetic <c>now - long.MinValue</c>
/// wraps to a large negative number, so <c>now - at &lt; maxAge</c> was always true: the cache
/// returned its initial default forever (Status() = NotInstalled, IsRunningCached() = false).
/// </summary>
public sealed class TickCache<T>
{
    T _value = default!;
    long? _at;

    public TickCache(long maxAgeMs) => MaxAgeMs = maxAgeMs;

    public long MaxAgeMs { get; }

    /// <summary>True while a value was stored less than <see cref="MaxAgeMs"/> ago.</summary>
    public bool TryGet(long now, out T value)
    {
        if (IsFresh(_at, now, MaxAgeMs))
        {
            value = _value;
            return true;
        }
        value = default!;
        return false;
    }

    public void Set(T value, long now)
    {
        _value = value;
        _at = now;
    }

    /// <summary>The next <see cref="TryGet"/> misses (and the caller asks the source again).</summary>
    public void Invalidate()
    {
        _value = default!;
        _at = null;
    }

    /// <summary>
    /// Overflow-free freshness check: never stamped (null), stamped "in the future" or a negative
    /// max age is stale. With at &lt;= now the true age lies in [0, 2^64), so the unsigned
    /// difference is exact for any pair of longs (no wrap, whatever the stamp).
    /// </summary>
    public static bool IsFresh(long? stampedAt, long now, long maxAgeMs)
    {
        if (stampedAt is not long at || at > now || maxAgeMs <= 0) return false;
        return unchecked((ulong)now - (ulong)at) < (ulong)maxAgeMs;
    }
}
