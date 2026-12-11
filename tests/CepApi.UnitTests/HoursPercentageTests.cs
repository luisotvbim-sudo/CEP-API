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
    public void An_incomplete_recorded_day_blocks_the_period_instead_of_using_a_partial_base()
    {
        TimeAnalysisDay[] days = [Day(7, 9 * 3600, 8 * 3600), Day(8, 0, 0) with { DeltaSeconds = null, VrSeconds = null }];
        var result = HoursPercentage.Calculate(days, days.Select(x => x.Day).ToHashSet());
        Assert.Null(result.BalancePercent);
        Assert.Null(result.DivergencePercent);
        Assert.Equal(1, result.IncompleteDays);
        Assert.Equal(0, result.ExcludedDays);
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
