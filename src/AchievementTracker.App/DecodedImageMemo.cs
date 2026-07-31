namespace AchievementTracker.App;

/// <summary>
/// Bounded most-recently-used memo of decoded images (owner-reported
/// 31 July 2026: a tab switch rebuilds the visual tree and every image
/// restarted blank from disk — a second or two of empty boxes on the Xbox
/// list's big tiles). Holds only images the validated download/decode
/// pipeline already produced — a memo hit re-presents, it never bypasses
/// validation for new content. The capacity keeps the worst case modest
/// (128 × a 256px BGRA tile ≈ 32 MB ceiling; typical use is far less).
/// Untyped values keep the class UI-free for the deterministic checks.
/// </summary>
public sealed class DecodedImageMemo(int capacity = 128)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, object Image)>> _byKey =
        new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, object Image)> _order = new();

    /// <summary>The decode size is part of the identity: the same URL reused at a
    /// different tile size must decode again, not upscale a smaller memo hit.</summary>
    public static string Key(string url, int decodeWidth) => $"{decodeWidth}|{url}";

    public object? TryGet(string key)
    {
        lock (_gate)
        {
            if (!_byKey.TryGetValue(key, out var node)) return null;
            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Image;
        }
    }

    public void Set(string key, object image)
    {
        lock (_gate)
        {
            if (_byKey.TryGetValue(key, out var existing)) _order.Remove(existing);
            var node = new LinkedListNode<(string Key, object Image)>((key, image));
            _order.AddFirst(node);
            _byKey[key] = node;
            while (_order.Count > capacity)
            {
                var oldest = _order.Last!;
                _order.RemoveLast();
                _byKey.Remove(oldest.Value.Key);
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _order.Count;
            }
        }
    }
}
