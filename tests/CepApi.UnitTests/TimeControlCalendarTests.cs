using CepApi.Application;

namespace CepApi.UnitTests;

public sealed class TimeControlCalendarTests
{
    [Fact]
    public void Today_uses_sao_paulo_business_date()
    {
        var instant = new DateTimeOffset(2026, 9, 24, 0, 30, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 9, 23), TimeControlCalendar.Today(instant));
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(true, 90)]
    public void Synchronization_period_includes_today_in_sao_paulo(bool fullRefresh, int days)
    {
        var period = WorkforceHistoryPolicy.SyncPeriod(new DateTimeOffset(2026, 9, 24, 0, 30, 0, TimeSpan.Zero), fullRefresh);
        Assert.Equal(new DateOnly(2026, 9, 23), period.To);
        Assert.Equal(days, period.To.DayNumber - period.From.DayNumber + 1);
    }

    [Theory]
    [InlineData("2026-12-11", "2026-12-10")]
    [InlineData("2026-12-14", "2026-12-11")]
    [InlineData("2026-12-09", "2026-12-07")]
    [InlineData("2026-12-12", "2026-12-11")]
    public void Refresh_window_revisits_previous_business_day_skipping_weekends_and_holidays(
        string todayText, string expectedFromText)
    {
        var today = DateOnly.Parse(todayText);
        var period = WorkforceHistoryPolicy.IncludePreviousBusinessDay((today, today),
            [new DateOnly(2026, 12, 8)]);

        Assert.Equal(DateOnly.Parse(expectedFromText), period.From);
        Assert.Equal(today, period.To);
    }

    [Fact]
    public void Automatic_window_preserves_its_existing_twenty_day_coverage()
    {
        var today = new DateOnly(2026, 12, 14);
        var existing = (today.AddDays(-19), today);

        Assert.Equal(existing, WorkforceHistoryPolicy.IncludePreviousBusinessDay(existing,
            [new DateOnly(2026, 12, 8)]));
    }
}
