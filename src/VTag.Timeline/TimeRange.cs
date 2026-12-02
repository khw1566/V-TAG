namespace VTag.Timeline;

/// <summary>A non-empty interval on the UTC timeline, with an exclusive end.</summary>
public sealed record TimeRange
{
    public TimeRange(DateTimeOffset start, DateTimeOffset end)
    {
        if (start >= end)
            throw new ArgumentOutOfRangeException(nameof(end), "End must follow start.");

        Start = start.ToUniversalTime();
        End = end.ToUniversalTime();
    }

    public DateTimeOffset Start { get; }
    public DateTimeOffset End { get; }
    public TimeSpan Duration => End - Start;

    public bool Contains(DateTimeOffset instant) => Start <= instant && instant < End;

    public TimeRange? Intersect(TimeRange other)
    {
        var start = Start >= other.Start ? Start : other.Start;
        var end = End <= other.End ? End : other.End;
        return start < end ? new TimeRange(start, end) : null;
    }

    internal TimeRange Shift(TimeSpan offset) => new(Start + offset, End + offset);

    internal static IEnumerable<TimeRange> Merge(IEnumerable<TimeRange> ranges)
    {
        TimeRange? current = null;
        foreach (var range in ranges.OrderBy(range => range.Start))
        {
            if (current is null)
                current = range;
            else if (range.Start > current.End)
            {
                yield return current;
                current = range;
            }
            else if (range.End > current.End)
                current = new TimeRange(current.Start, range.End);
        }

        if (current is not null)
            yield return current;
    }

    // The input is ordered and disjoint, so its end times are also ordered.
    internal IEnumerable<TimeRange> Overlaps(IReadOnlyList<TimeRange> ranges)
    {
        var first = 0;
        var last = ranges.Count;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (ranges[middle].End <= Start)
                first = middle + 1;
            else
                last = middle;
        }

        for (var index = first; index < ranges.Count && ranges[index].Start < End; index++)
            yield return ranges[index];
    }

    internal IEnumerable<TimeRange> Subtract(IReadOnlyList<TimeRange> cuts)
    {
        var cursor = Start;
        foreach (var cut in Overlaps(cuts))
        {
            if (cut.Start > cursor)
                yield return new TimeRange(cursor, cut.Start);

            cursor = cut.End;
            if (cursor >= End)
                yield break;
        }

        if (cursor < End)
            yield return new TimeRange(cursor, End);
    }
}
