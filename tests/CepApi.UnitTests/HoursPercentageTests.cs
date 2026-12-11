using CepApi.Domain;

namespace CepApi.UnitTests;

public sealed class HoursPercentageTests
{
    private static TimeAnalysisDay Day(int date, long monday, long vr, bool partial = false) =>
        new(new DateOnly(2026, 12, date), vr, monday, monday - vr, partial, []);

    [Fact]
    public void Opposite_differences_cancel_balance_but_not_divergence()
    {
        TimeAnalysisDay[] days = [Day(7, 9 * 3600, 8 * 3600), Day(8, 7 * 3600, 8 * 3600),
            Day(5, 16 * 3600, 3600), Day(9, 0, 0)];
        var result = HoursPercentage.Calculate(days, new HashSet<DateOnly>(days.Take(3).Select(x => x.Day)));
        Assert.Equal(0, result.BalancePercent);
        Assert.Equal(12.5m, result.DivergencePercent);
        Assert.Equal(2, result.ExcludedDays);
        Assert.False(result.Exceeds("balance"));
        Assert.True(result.Exceeds("divergence"));
    }

    [Theory]
    [InlineData(10700, false)]
    [InlineData(10701, true)]
    [InlineData(9300, false)]
    [InlineData(9299, true)]
    public void Threshold_uses_unrounded_magnitude(long monday, bool exceeds)
    {
        var day = Day(7, monday, 10000);
        var result = HoursPercentage.Calculate([day], new HashSet<DateOnly> { day.Day });
        Assert.Equal(exceeds, result.Exceeds("balance"));
    }

    [Fact]
    public void Missing_source_partial_and_zero_base_remain_indeterminate()
    {
        var day = Day(7, 3600, 0);
        Assert.Null(HoursPercentage.Calculate([day], new HashSet<DateOnly> { day.Day }).BalancePercent);
        Assert.Null(HoursPercentage.Calculate([day with { Partial = true }],
            new HashSet<DateOnly> { day.Day }).BalancePercent);
        var missing = day with { VrSeconds = null, DeltaSeconds = null };
        var result = HoursPercentage.Calculate([missing], new HashSet<DateOnly> { day.Day });
        Assert.Equal(1, result.IncompleteDays);
        Assert.False(result.Exceeds("divergence"));
    }

    [Fact]
    public void Incomplete_activity_preserves_partial_index_but_blocks_period_notice()
    {
        TimeAnalysisDay[] days = [Day(7, 9 * 3600, 8 * 3600), Day(8, 0, 0) with { DeltaSeconds = null, VrSeconds = null }];
        var result = HoursPercentage.Calculate(days, days.Select(x => x.Day).ToHashSet());
        Assert.Equal(12.5m, result.BalancePercent);
        Assert.Equal(12.5m, result.DivergencePercent);
        Assert.Equal(1, result.IncompleteDays);
        Assert.Equal(0, result.ExcludedDays);
        Assert.Equal("partial", result.Status);
        Assert.Contains("incomplete_activity", result.NotificationBlockReasons);
        Assert.False(result.IsNotificationEligible);
    }

    [Fact]
    public void Known_totals_and_comparable_totals_keep_different_bases_explicit()
    {
        TimeAnalysisDay[] days = [Day(7, 0, 9 * 3600 + 52 * 60) with { MondaySeconds = null, DeltaSeconds = null },
            Day(9, 2 * 3600 + 50 * 60, 9 * 3600 + 2 * 60),
            Day(10, 0, 9 * 3600 + 21 * 60) with { MondaySeconds = null, DeltaSeconds = null }];
        var totals = HoursTotals.Sum(days);
        Assert.Equal(28 * 3600 + 15 * 60, totals.VrSeconds);
        Assert.Equal(9 * 3600 + 2 * 60, totals.ComparableVrSeconds);
        Assert.Equal(2 * 3600 + 50 * 60, totals.ComparableMondaySeconds);
        Assert.Equal(-(6 * 3600 + 12 * 60), totals.DeltaSeconds);
        Assert.Equal(totals.ComparableMondaySeconds - totals.ComparableVrSeconds, totals.DeltaSeconds);
    }

    [Fact]
    public void Official_zero_base_contributes_to_period_but_daily_percentage_is_null()
    {
        TimeAnalysisDay[] days = [Day(7, 8 * 3600, 8 * 3600), Day(8, 3600, 0)];
        var activity = days.Select(x => x.Day).ToHashSet();
        var period = HoursPercentage.Calculate(days, activity);
        Assert.Equal(12.5m, period.BalancePercent);
        Assert.Equal(9 * 3600, period.ComparableMondaySeconds);
        Assert.Equal(8 * 3600, period.ComparableVrSeconds);
        Assert.True(period.IsNotificationEligible);
        var daily = HoursPercentage.Calculate([days[1]], activity);
        Assert.Null(daily.BalancePercent);
        Assert.Equal("zero_base", daily.Status);
        Assert.Contains("zero_base", daily.NotificationBlockReasons);
    }

    [Fact]
    public void Today_empty_and_unobserved_days_do_not_block_valid_closed_base()
    {
        TimeAnalysisDay[] days = [Day(7, 9 * 3600, 8 * 3600),
            Day(8, 0, 0) with { MondaySeconds = null, DeltaSeconds = null },
            Day(9, 0, 0) with { MondaySeconds = null, VrSeconds = null, DeltaSeconds = null },
            Day(10, 3600, 3600, true)];
        var result = HoursPercentage.Calculate(days, days.Where(x => x.Day.Day is 7 or 10).Select(x => x.Day).ToHashSet(),
            days.Where(x => x.Day.Day != 9).Select(x => x.Day).ToHashSet());
        Assert.Equal(12.5m, result.BalancePercent);
        Assert.Equal(1, result.NoActivityDays);
        Assert.Equal(1, result.UnobservedDays);
        Assert.Equal(1, result.InProgressDays);
        Assert.Equal(0, result.IncompleteDays);
        Assert.True(result.IsNotificationEligible);
        Assert.Equal("partial", result.Status);
    }

    [Fact]
    public void Inactive_profile_preserves_supported_history_but_blocks_notices()
    {
        var day = Day(7, 9 * 3600, 8 * 3600);
        var result = HoursPercentage.Calculate([day], new HashSet<DateOnly> { day.Day }, profilesActive: false);
        Assert.Equal(12.5m, result.BalancePercent);
        Assert.False(result.IsNotificationEligible);
        Assert.Contains("inactive_profile", result.Reasons);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("\"unexpected\"")]
    public void Invalid_details_root_remains_unknown_without_crashing(string details)
    {
        var day = new DateOnly(2026, 12, 7);
        var row = new WorkforceTimeRecord { ExternalKey = "synthetic", Source = ExternalWorkforceSource.VrMais,
            WorkDate = day, State = "reported", DurationSeconds = null, DetailsJson = details };
        Assert.True(HoursPercentage.HasActivity(row));
        var result = TimeAnalysisEngine.SummarizeImportedDay(day, TimeAnalysisEngine.StartOfDay(day.AddDays(1)), 30, [row]);
        Assert.Null(result.VrSeconds);
        Assert.Null(result.DeltaSeconds);
        Assert.Contains("incomplete", result.Issues);
    }

    [Theory]
    [InlineData("missing", null, null, false)]
    [InlineData("reported", 0, "{\"timeCards\":[]}", false)]
    [InlineData("reported", 0, "{\"timeCards\":[\"08:00\"]}", true)]
    [InlineData("reported", 3600, "{\"timeCards\":[]}", true)]
    [InlineData("reported", null, null, true)]
    public void Activity_is_not_inferred_from_provider_rows(string state, int? seconds, string? details, bool activity)
    {
        Assert.Equal(activity, HoursPercentage.HasActivity(new WorkforceTimeRecord
            { ExternalKey = "synthetic", State = state, DurationSeconds = seconds, DetailsJson = details }));
    }

    [Fact]
    public void Weekend_and_absent_records_never_form_a_zero_or_positive_percentage()
    {
        TimeAnalysisDay[] days = [Day(5, 9 * 3600, 8 * 3600), Day(6, 0, 8 * 3600), Day(7, 0, 0)];
        var result = HoursPercentage.Calculate(days, days.Take(2).Select(x => x.Day).ToHashSet());
        Assert.Equal(3, result.ExcludedDays);
        Assert.Null(result.BalancePercent);
        Assert.False(result.Exceeds("divergence"));
    }
}
