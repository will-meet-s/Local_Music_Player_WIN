namespace MusicShare.Files;

/// <summary>若干段不重叠的左闭右开区间。</summary>
internal sealed class Ranges
{
    private readonly List<(long Start, long End)> _items = new();

    public long Length => _items.Sum(r => r.End - r.Start);

    public bool Covers(long total) => total == 0 || (_items.Count == 1 && _items[0].Start <= 0 && _items[0].End >= total);

    public void Add(long start, long end)
    {
        if (end <= start) return;
        var i = 0;
        while (i < _items.Count && _items[i].End < start) i++;
        // 和它相接或重叠的都并进来
        while (i < _items.Count && _items[i].Start <= end)
        {
            start = Math.Min(start, _items[i].Start);
            end = Math.Max(end, _items[i].End);
            _items.RemoveAt(i);
        }
        _items.Insert(i, (start, end));
    }

    public void Add(Ranges other)
    {
        foreach (var (start, end) in other._items) Add(start, end);
    }

    public void Remove(Ranges other)
    {
        foreach (var (start, end) in other._items) Remove(start, end);
    }

    public void Remove(long start, long end)
    {
        if (end <= start) return;
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            if (item.End <= start || item.Start >= end) continue;
            _items.RemoveAt(i);
            if (item.End > end) _items.Insert(i, (end, item.End));
            if (item.Start < start) _items.Insert(i, (item.Start, start));
        }
    }
}

/// <summary>
/// 一个下载地址上的全部请求加起来，下载程序有没有把整首取走（设计 4.12、v1.3.2）。这里不管时间。
/// <list type="bullet">
/// <item>完整发完的请求，它要的那一段算数。</item>
/// <item>中途断开的请求先不算；之后有请求从它已发出的范围中间接着要，才把前面那部分算上。</item>
/// <item>又重新要过的部分，必须重新发完才算。</item>
/// </list>
/// </summary>
internal sealed class ByteCoverage
{
    // 没发完就断开的请求最多记这么多个，只是为了认出续传
    private const int MaxRemembered = 64;

    /// <summary>一个请求。</summary>
    internal sealed class Part
    {
        public long Start { get; init; }
        public long End { get; init; }
        public long Sent { get; set; }

        /// <summary>第一个请求，还不知道算不算数。</summary>
        public bool Pending { get; set; }

        /// <summary>它之后又有请求要过的部分。</summary>
        public Ranges AskedAgain { get; } = new();

        public bool Open { get; set; } = true;
    }

    private readonly long _total;
    private readonly Ranges _completed = new();
    private readonly Ranges _inferred = new();
    private readonly Ranges _touched = new();
    private readonly List<Part> _parts = new();

    public ByteCoverage(long total) => _total = total;

    /// <summary>电脑发出过的字节数（同一位置只算一次），只增不减。</summary>
    public long Transferred => _touched.Length;

    /// <summary>只靠完整发完的请求就盖住了整首。</summary>
    public bool FullyCompleted => _completed.Covers(_total);

    /// <summary>算上「接着要」推断出来的部分，盖住了整首。</summary>
    public bool FullyCovered
    {
        get
        {
            if (FullyCompleted) return true;
            var all = new Ranges();
            all.Add(_completed);
            all.Add(_inferred);
            return all.Covers(_total);
        }
    }

    public Part Begin(long start, long end, bool pending = false)
    {
        _completed.Remove(start, end);
        _inferred.Remove(start, end);
        foreach (var earlier in _parts)
        {
            earlier.AskedAgain.Add(start, end);
            // 从它已发出的范围中间接着要：前面的它收到了。要到结尾的不算「中间」，那是下一段
            if (earlier.Pending || start <= earlier.Start || start >= earlier.End ||
                start > earlier.Start + earlier.Sent)
                continue;
            var received = new Ranges();
            received.Add(earlier.Start, start);
            // 中间又要过的部分要重新发完才算
            received.Remove(earlier.AskedAgain);
            _inferred.Add(received);
        }

        var part = new Part { Start = start, End = end, Pending = pending };
        _parts.Add(part);
        if (_parts.Count > MaxRemembered && _parts.Find(p => !p.Open) is { } oldest) _parts.Remove(oldest);
        return part;
    }

    /// <summary>又有这么多字节交给了网络。要在真正写出去之前记，续传的起点才不会超过它。</summary>
    public void Sent(Part part, long bytes)
    {
        part.Sent += bytes;
        if (!part.Pending) _touched.Add(part.Start, part.Start + part.Sent);
    }

    /// <summary>第一个请求连满了时间，和别的请求一样算。</summary>
    public void Confirm(Part part)
    {
        if (!part.Pending) return;
        part.Pending = false;
        _touched.Add(part.Start, part.Start + part.Sent);
    }

    public void Complete(Part part)
    {
        Confirm(part);
        part.Open = false;
        // 发的过程中又要过的部分，看新请求发得怎么样
        var own = new Ranges();
        own.Add(part.Start, part.End);
        own.Remove(part.AskedAgain);
        _completed.Add(own);
    }

    public void Abort(Part part) => part.Open = false;

    /// <summary>整个不算。</summary>
    public void Discard(Part part) => _parts.Remove(part);
}
