namespace CepApi.Application;

public static class WorkforceHistoryPolicy
{
    public const int RetentionDays = 90;
    public const int ManualSyncDays = 20;

    public static (DateOnly From, DateOnly To) SyncPeriod(DateTimeOffset now, bool fullRefresh)
    {
        var today = TimeControlCalendar.Today(now);
        return (today.AddDays(1 - (fullRefresh ? RetentionDays : ManualSyncDays)), today);
    }

    public static (DateOnly From, DateOnly To) IncludePreviousBusinessDay(
        (DateOnly From, DateOnly To) period, IEnumerable<DateOnly> holidays)
    {
        var excluded = holidays.ToHashSet();
        var previous = period.To.AddDays(-1);
        while (previous.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || excluded.Contains(previous))
            previous = previous.AddDays(-1);
        return (previous < period.From ? previous : period.From, period.To);
    }
}
