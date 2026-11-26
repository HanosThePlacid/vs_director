using System.Collections;

namespace VSDirector.Data;

/// <summary>Mutable capture buffer or read-only, indexed playback view.</summary>
public sealed class DirectorReplayList<T> : IList<T>, IReadOnlyList<T>
{
    private readonly List<T>? items;
    private readonly Func<int, T>? read;
    private readonly int count;
    private readonly Func<double, bool, int>? searchTime;
    public DirectorReplayList() { items = new(); }
    public DirectorReplayList(IEnumerable<T> source) { items = source.ToList(); }
    internal DirectorReplayList(int count, Func<int, T> read, Func<double, bool, int>? searchTime = null) { this.count = count; this.read = read; this.searchTime = searchTime; }
    internal bool TrySearchTime(double time, bool inclusive, out int index)
    { index = searchTime?.Invoke(time, inclusive) ?? -1; return searchTime is not null; }
    public static implicit operator DirectorReplayList<T>(List<T> source) => new(source);
    /// <summary>
    /// A view whose elements pass through <paramref name="map"/> on every read.
    /// A paged list stays paged and keeps its time index; an in-memory list is
    /// mapped once so it stays editable. The map must not mutate its argument:
    /// paged elements are shared with the page cache.
    /// </summary>
    internal DirectorReplayList<T> Project(Func<T, T> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        if (items is not null)
        {
            return new DirectorReplayList<T>(items.Select(map));
        }

        Func<int, T> inner = read!;
        return new DirectorReplayList<T>(count, index => map(inner(index)), searchTime);
    }
    /// <summary>
    /// This time-ordered list with <paramref name="extra"/> (also time-ordered) merged in,
    /// each placed after recorded items of the same time. A paged list stays paged:
    /// only the extra items are held in memory.
    /// </summary>
    internal DirectorReplayList<T> MergeSorted(IReadOnlyList<T> extra, Func<T, double> time)
    {
        ArgumentNullException.ThrowIfNull(extra);
        ArgumentNullException.ThrowIfNull(time);
        if (extra.Count == 0) return this;
        int originalCount = Count;
        int[] mergedIndex = new int[extra.Count];
        for (int k = 0; k < extra.Count; k++)
        {
            double at = time(extra[k]);
            int low = 0, high = originalCount;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (time(this[middle]) <= at) low = middle + 1; else high = middle;
            }
            mergedIndex[k] = low + k;
        }
        if (items is not null)
        {
            var merged = new List<T>(originalCount + extra.Count);
            int next = 0;
            for (int k = 0; k < extra.Count; k++)
            {
                while (merged.Count < mergedIndex[k]) merged.Add(items[next++]);
                merged.Add(extra[k]);
            }
            while (next < originalCount) merged.Add(items[next++]);
            return new DirectorReplayList<T>(merged);
        }
        Func<int, T> inner = read!;
        return new DirectorReplayList<T>(originalCount + extra.Count, index =>
        {
            int k = Array.BinarySearch(mergedIndex, index);
            return k >= 0 ? extra[k] : inner(index - ~k);
        });
    }

    public bool IsPaged => read is not null;
    public int Count => items?.Count ?? count;
    public bool IsReadOnly => IsPaged;
    private List<T> Mutable => items ?? throw new InvalidOperationException("Materialize the replay before editing recorded data.");
    public T this[int index]
    {
        get { if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index)); return items is null ? read!(index) : items[index]; }
        set => Mutable[index] = value;
    }
    public void Add(T item) => Mutable.Add(item);
    public void AddRange(IEnumerable<T> values) => Mutable.AddRange(values);
    public void Clear() => Mutable.Clear();
    public void Insert(int index, T item) => Mutable.Insert(index, item);
    public bool Remove(T item) => Mutable.Remove(item);
    public void RemoveAt(int index) => Mutable.RemoveAt(index);
    public void RemoveRange(int index, int count) => Mutable.RemoveRange(index, count);
    public int RemoveAll(Predicate<T> match) => Mutable.RemoveAll(match);
    public void Sort(Comparison<T> comparison) => Mutable.Sort(comparison);
    public int FindIndex(Predicate<T> match) { for (int i = 0; i < Count; i++) if (match(this[i])) return i; return -1; }
    public int FindLastIndex(Predicate<T> match) { for (int i = Count - 1; i >= 0; i--) if (match(this[i])) return i; return -1; }
    public int IndexOf(T item) => FindIndex(value => EqualityComparer<T>.Default.Equals(item, value));
    public bool Contains(T item) => IndexOf(item) >= 0;
    public void CopyTo(T[] array, int arrayIndex) { foreach (T item in this) array[arrayIndex++] = item; }
    public IEnumerator<T> GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
