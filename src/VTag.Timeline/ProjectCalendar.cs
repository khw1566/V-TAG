namespace VTag.Timeline;

/// <summary>A local time exclusion. The optional weekday identifies the starting day.</summary>
public sealed record RecurringExclusion
{
    public RecurringExclusion(TimeOnly start, TimeOnly end, DayOfWeek? startDay = null)
    {
        if (start == end)
            throw new ArgumentException("Start and end must differ. Use a dated range to exclude an entire day.", nameof(end));
        if (startDay.HasValue && !Enum.IsDefined(startDay.Value))
            throw new ArgumentOutOfRangeException(nameof(startDay));

        Start = start;
        End = end;
        StartDay = startDay;
    }

    public TimeOnly Start { get; }
    public TimeOnly End { get; }
    public DayOfWeek? StartDay { get; }
}

internal sealed class ProjectCalendar(TimeZoneInfo timeZone)
{
    // TimeZoneInfo offsets are bounded by 14 hours. A two-day lookback also covers overnight exclusions.
    internal static DateOnly FirstCandidateDate(DateTimeOffset utc) =>
        DateOnly.FromDayNumber(Math.Max(0, DateOnly.FromDateTime(utc.UtcDateTime).DayNumber - 2));

    internal static DateOnly LastCandidateDate(DateTimeOffset utc) =>
        DateOnly.FromDayNumber(Math.Min(DateOnly.MaxValue.DayNumber, DateOnly.FromDateTime(utc.UtcDateTime).DayNumber + 1));

    internal IEnumerable<TimeRange> Expand(DateOnly date, RecurringExclusion exclusion)
    {
        var start = date.ToDateTime(exclusion.Start);
        var end = date.ToDateTime(exclusion.End);
        if (end < start)
            end = date == DateOnly.MaxValue ? DateTime.MaxValue : end.AddDays(1);
        return Resolve(start, end);
    }

    internal IEnumerable<TimeRange> GetDateRanges(DateOnly date)
    {
        var start = date.ToDateTime(TimeOnly.MinValue);
        var end = date == DateOnly.MaxValue ? DateTime.MaxValue : start.AddDays(1);
        return Resolve(start, end);
    }

    private IEnumerable<TimeRange> Resolve(DateTime start, DateTime end)
    {
        // A repeated local time may have two UTC boundaries. A clock transition can also enter
        // or leave the requested interval without passing through either local endpoint.
        var boundaries = GetBoundaries(start).Concat(GetBoundaries(end)).Distinct().Order().ToArray();
        for (var index = 1; index < boundaries.Length; index++)
        {
            var first = boundaries[index - 1];
            var last = boundaries[index];
            var local = TimeZoneInfo.ConvertTime(first, timeZone).DateTime;
            if (local >= start && local < end)
                yield return new TimeRange(first, last);
        }
    }

    private IEnumerable<DateTimeOffset> GetBoundaries(DateTime local)
    {
        bool invalid = timeZone.IsInvalidTime(local);
        bool ambiguous = timeZone.IsAmbiguousTime(local);
        if (ambiguous)
        {
            foreach (var offset in timeZone.GetAmbiguousTimeOffsets(local))
                yield return ToUtc(local, offset);
        }
        else if (!invalid)
        {
            yield return ToUtc(local, timeZone.GetUtcOffset(local));
        }

        if (invalid || ambiguous)
        {
            var firstAfter = FindEndOfTransition(local, invalid);
            yield return ToUtc(firstAfter, timeZone.GetUtcOffset(firstAfter));
        }
    }

    private DateTime FindEndOfTransition(DateTime local, bool invalid)
    {
        // Walk out of the local discontinuity, then locate its exclusive end at tick precision.
        var first = local.Ticks;
        var last = first;
        while (last < DateTime.MaxValue.Ticks)
        {
            last = Math.Min(last + TimeSpan.TicksPerMinute, DateTime.MaxValue.Ticks);
            if (!IsInTransition(new DateTime(last), invalid))
                break;
            first = last;
        }

        while (last - first > 1)
        {
            var middle = first + (last - first) / 2;
            if (IsInTransition(new DateTime(middle), invalid))
                first = middle;
            else
                last = middle;
        }

        return new DateTime(last);
    }

    private bool IsInTransition(DateTime local, bool invalid) =>
        invalid ? timeZone.IsInvalidTime(local) : timeZone.IsAmbiguousTime(local);

    private static DateTimeOffset ToUtc(DateTime local, TimeSpan offset)
    {
        var ticks = Math.Clamp(local.Ticks - offset.Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}
