using CepApi.Domain;

namespace CepApi.UnitTests;

public sealed class TimeNoticeMessageTests
{
    private static readonly TimeAnalysisRules Rules = new();

    [Fact]
    public void Correct_day_has_no_notice()
    {
        var day = new DateOnly(2026, 12, 9);
        var result = Total(day, [CltDay(day, 28800, 28800, [])]);
        Assert.Null(TimeNoticeMessage.Create(result, EmploymentType.Clt,
            NotificationScheduleKind.PreviousDay, Rules));
    }

    [Fact]
    public void Clt_missing_one_hour_twenty_names_date_and_difference()
    {
        var day = new DateOnly(2026, 12, 9);
        var result = Total(day, [CltDay(day, 28800, 24000, ["above_tolerance"])]);
        Assert.Equal("Ontem (09/12) faltaram 1h20 no Monday em relação ao ponto.",
            TimeNoticeMessage.Create(result, EmploymentType.Clt, NotificationScheduleKind.PreviousDay, Rules));
    }

    [Theory]
    [InlineData(34, 59, true)]
    [InlineData(35, 0, false)]
    public void Pj_previous_week_uses_strict_five_hour_limit(int hours, int minutes, bool notice)
    {
        var monday = new DateOnly(2026, 12, 7);
        var seconds = (hours * 60 + minutes) * 60L;
        var days = Enumerable.Range(0, 5).Select(i => new TimeAnalysisDay(monday.AddDays(i), null,
            i == 4 ? seconds : 0, i == 4 ? seconds - 28800 : -28800, false, [])
        { Counted = true, BaseSeconds = 28800 }).ToArray();
        var result = Total(monday.AddDays(4), days);
        var message = TimeNoticeMessage.Create(result, EmploymentType.Pj,
            NotificationScheduleKind.PjPreviousWeek, Rules);
        Assert.Equal(notice, message is not null);
        if (notice) Assert.Contains("34h59", message);
    }

    [Fact]
    public void Holiday_and_weekend_without_counted_days_have_no_notice()
    {
        foreach (var date in new[] { new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 25) })
            Assert.Null(TimeNoticeMessage.Create(Total(date, []), EmploymentType.Clt,
                NotificationScheduleKind.EndOfDay, Rules));
    }

    private static TimeAnalysisDay CltDay(DateOnly day, long vr, long monday, string[] issues) =>
        new(day, vr, monday, monday - vr, false, issues) { Counted = true, BaseSeconds = vr };

    private static TimeAnalysisResult Total(DateOnly to, IReadOnlyList<TimeAnalysisDay> days) =>
        TimeAnalysisEngine.Aggregate(days.Count == 0 ? to : days[0].Day, to,
            TimeAnalysisEngine.StartOfDay(to.AddDays(1)), Rules, days);
}
