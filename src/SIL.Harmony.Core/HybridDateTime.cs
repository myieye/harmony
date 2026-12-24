
namespace SIL.Harmony.Core;

/// <summary>
/// Hybrid date time represents a hybrid logical clock that combines a datetime and a counter.
/// <a href="https://martinfowler.com/articles/patterns-of-distributed-systems/hybrid-clock.html">read more here</a>
/// It's use is primarily to avoid conflicts due to a users clock getting reset, we still want their changes to come
/// after the most recent change they made.
/// </summary>
public record HybridDateTime : IComparable<HybridDateTime>
{
    private HybridDateTime()
    {
    }
    public HybridDateTime(DateTimeOffset dateTime, long counter)
    {
        if (counter < 0)
            throw new ArgumentOutOfRangeException(nameof(counter),
                counter,
                "counter must be greater than or equal to 0");
        DateTime = dateTime;
        Counter = counter;
    }

    public DateTimeOffset DateTime { get; init; }
    public long Counter { get; init; }

    public int CompareTo(HybridDateTime? other)
    {
        if (ReferenceEquals(this, other)) return 0;
        if (ReferenceEquals(null, other)) return 1;
        var dateTimeComparison = DateTime.CompareTo(other.DateTime);
        if (dateTimeComparison != 0) return dateTimeComparison;
        return Counter.CompareTo(other.Counter);
    }

    public static bool operator <(HybridDateTime left, HybridDateTime right)
    {
        return left.CompareTo(right) < 0;
    }

    public static bool operator >(HybridDateTime left, HybridDateTime right)
    {
        return left.CompareTo(right) > 0;
    }

    public static bool operator <=(HybridDateTime left, HybridDateTime right)
    {
        return left.CompareTo(right) <= 0;
    }

    public static bool operator >=(HybridDateTime left, HybridDateTime right)
    {
        return left.CompareTo(right) >= 0;
    }
}

public interface IHybridDateTimeProvider
{
    /// <summary>
    /// A time after every time this provider knows. It has to be a whole microsecond, the finest that Postgres stores:
    /// if a server there cut it, the author would order the commit by another time than everyone else.
    /// </summary>
    HybridDateTime GetDateTime();
    void TakeLatestTime(IEnumerable<HybridDateTime> times);
}

public class HybridDateTimeProvider(TimeProvider timeProvider, HybridDateTime lastDateTime) : IHybridDateTimeProvider
{
    public static readonly HybridDateTime DefaultLastDateTime = new(DateTimeOffset.MinValue, 0);
    private readonly object _lockObject = new();

    public HybridDateTime GetDateTime()
    {
        var now = new HybridDateTime(CutToMicrosecond(timeProvider.GetUtcNow()), 0);
        lock (_lockObject)
        {
            if (now <= lastDateTime)
            {
                now = CutToMicrosecond(lastDateTime.DateTime) == lastDateTime.DateTime
                    ? new HybridDateTime(lastDateTime.DateTime, lastDateTime.Counter + 1)
                    //older versions stored finer times, so go on from the next whole microsecond
                    : new HybridDateTime(CutToMicrosecond(lastDateTime.DateTime).AddMicroseconds(1), 0);
            }

            lastDateTime = now;
        }

        return now;
    }

    private static DateTimeOffset CutToMicrosecond(DateTimeOffset dateTime) =>
        dateTime.AddTicks(-(dateTime.Ticks % TimeSpan.TicksPerMicrosecond));

    public void TakeLatestTime(IEnumerable<HybridDateTime> times)
    {
        var max = times.Max();
        if (max is null) return;
        lock (_lockObject)
        {
            if (max > lastDateTime)
            {
                lastDateTime = max;
            }
        }
    }
}
