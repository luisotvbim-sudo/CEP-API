using CepApi.Application;
using CepApi.Domain;

namespace CepApi.UnitTests;

public sealed class HoursDataIndependentQaTests
{
    private static readonly DateOnly Monday = new(2001, 1, 1);
    private static TimeAnalysisDay Day(int offset, long? monday, long? vr, bool partial = false,
        params string[] issues) => new(Monday.AddDays(offset), vr, monday,
            monday.HasValue && vr.HasValue && !issues.Contains("odd_punches") ? monday - vr : null,
            partial, issues);
    private static HashSet<DateOnly> Dates(params TimeAnalysisDay[] days) => days.Select(x => x.Day).ToHashSet();

    [Fact]
    public void Source_totals_can_cancel_while_the_common_base_has_a_nonzero_difference()
    {
        TimeAnalysisDay[] days = [Day(0, 7200, 10800), Day(1, null, 14400),
            Day(2, 18000, null), Day(3, 0, 0), Day(4, null, null)];
        var total = HoursTotals.Sum(days);
        Assert.Equal(25200, total.MondaySeconds);
        Assert.Equal(25200, total.VrSeconds);
        Assert.Equal(7200, total.ComparableMondaySeconds);
        Assert.Equal(10800, total.ComparableVrSeconds);
        Assert.Equal(-3600, total.DeltaSeconds);
        Assert.Equal(total.ComparableMondaySeconds - total.ComparableVrSeconds, total.DeltaSeconds);
        Assert.Equal(3600, total.AbsoluteDivergenceSeconds);
        Assert.Equal(2, total.ComparableDays);
        Assert.Equal(3, total.MondayDays);
        Assert.Equal(3, total.VrDays);
    }

    [Fact]
    public void Unknown_totals_do_not_become_known_zero()
    {
        var unknown = HoursTotals.Sum([Day(0, null, null)]);
        Assert.Null(unknown.ComparableMondaySeconds);
        Assert.Null(unknown.ComparableVrSeconds);
        Assert.Null(unknown.DeltaSeconds);
        Assert.Null(unknown.AbsoluteDivergenceSeconds);
        var zeroDay = Day(0, 0, 0);
        var knownZero = HoursTotals.Sum([zeroDay]);
        Assert.Equal(0, knownZero.ComparableMondaySeconds);
        Assert.Equal(0, knownZero.ComparableVrSeconds);
        Assert.Equal(0, knownZero.DeltaSeconds);
        var percentage = HoursPercentage.Calculate([zeroDay], Dates(zeroDay));
        Assert.Null(percentage.BalancePercent);
        Assert.Contains("zero_base", percentage.NotificationBlockReasons);
    }

    [Fact]
    public void Zero_vr_day_is_part_of_the_period_numerator_without_poisoning_positive_aggregate_base()
    {
        var paired = Day(0, 8 * 3600, 8 * 3600);
        var zeroVr = Day(1, 2 * 3600, 0);
        var result = HoursPercentage.Calculate([paired, zeroVr], Dates(paired, zeroVr));
        Assert.Equal(25m, result.BalancePercent);
        Assert.Equal(25m, result.DivergencePercent);
        Assert.Equal(10 * 3600, result.ComparableMondaySeconds);
        Assert.Equal(8 * 3600, result.BaseSeconds);
        Assert.Equal(2, result.ComparableDays);
        Assert.True(result.IsNotificationEligible);
        Assert.Null(HoursPercentage.Calculate([zeroVr], Dates(zeroVr)).BalancePercent);
    }

    [Fact]
    public void Closed_comparisons_survive_today_empty_observation_and_unobserved_dates()
    {
        var good = Day(0, 9 * 3600, 8 * 3600);
        var empty = Day(1, null, 0);
        var unknown = Day(2, null, null);
        var open = Day(3, 3600, null, true);
        var weekend = Day(5, 18 * 3600, 3600);
        var result = HoursPercentage.Calculate([good, empty, unknown, open, weekend],
            Dates(good, open, weekend), Dates(good, empty, open, weekend));
        Assert.Equal(12.5m, result.BalancePercent);
        Assert.Equal(1, result.ComparableDays);
        Assert.Equal(1, result.InProgressDays);
        Assert.Equal(1, result.NoActivityDays);
        Assert.Equal(1, result.UnobservedDays);
        Assert.Equal(0, result.IncompleteDays);
        Assert.True(result.IsNotificationEligible);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Partial_index_never_authorizes_a_period_notice_with_closed_activity_missing_one_source(bool mondayMissing)
    {
        var good = Day(0, 6 * 3600, 8 * 3600);
        var gap = mondayMissing ? Day(1, null, 3600) : Day(1, 3600, null);
        var result = HoursPercentage.Calculate([good, gap], Dates(good, gap));
        Assert.Equal(-25m, result.BalancePercent);
        Assert.Equal(25m, result.DivergencePercent);
        Assert.True(result.AboveBalanceLimit);
        Assert.True(result.AboveDivergenceLimit);
        Assert.Equal(1, result.IncompleteDays);
        Assert.False(result.IsNotificationEligible);
        Assert.Contains("incomplete_activity", result.NotificationBlockReasons);
        Assert.Contains(mondayMissing ? "monday_missing" : "vr_missing", result.Reasons);
    }

    [Theory]
    [InlineData(false, true, "inactive_profile")]
    [InlineData(true, false, "inactive_account")]
    public void Historical_index_does_not_disappear_when_delivery_is_disallowed(bool profiles, bool account, string reason)
    {
        var day = Day(0, 9 * 3600, 8 * 3600);
        var result = HoursPercentage.Calculate([day], Dates(day), profilesActive: profiles, accountActive: account);
        Assert.Equal(12.5m, result.BalancePercent);
        Assert.Equal(8 * 3600, result.BaseSeconds);
        Assert.Contains(reason, result.NotificationBlockReasons);
        Assert.False(result.IsNotificationEligible);
    }

    [Theory]
    [InlineData(10700, false)]
    [InlineData(10701, true)]
    [InlineData(9300, false)]
    [InlineData(9299, true)]
    public void Both_sides_of_the_exact_threshold_use_unrounded_values(int monday, bool above)
    {
        var day = Day(0, monday, 10000);
        var result = HoursPercentage.Calculate([day], Dates(day));
        Assert.Equal(above, result.AboveBalanceLimit);
        Assert.Equal(above, result.AboveDivergenceLimit);
    }

    [Fact]
    public void Compensating_days_zero_the_accumulated_percentage_but_not_absolute_divergence()
    {
        var a = Day(0, 9 * 3600, 8 * 3600);
        var b = Day(1, 7 * 3600, 8 * 3600);
        var result = HoursPercentage.Calculate([a, b], Dates(a, b));
        Assert.Equal(0m, result.BalancePercent);
        Assert.Equal(12.5m, result.DivergencePercent);
        Assert.Equal(0, result.DeltaSeconds);
        Assert.Equal(7200, result.AbsoluteDivergenceSeconds);
    }

    [Theory]
    [InlineData("missing", null, null, false, false)]
    [InlineData("reported", 0, "{\"timeCards\":[]}", false, false)]
    [InlineData("reported", 0, "{\"timeCards\":[\"06:00\"]}", false, true)]
    [InlineData("reported", 3600, null, true, false)]
    public void A_placeholder_or_removed_row_is_not_activity(string state, int? seconds, string? json, bool removed, bool expected)
    {
        Assert.Equal(expected, HoursPercentage.HasActivity(new WorkforceTimeRecord
            { ExternalKey = "qa-synthetic", State = state, DurationSeconds = seconds, DetailsJson = json, IsRemoved = removed }));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("\"unexpected\"")]
    public void Invalid_detail_root_does_not_crash_activity_classification_or_certify_absence(string details)
    {
        Assert.True(HoursPercentage.HasActivity(new WorkforceTimeRecord
            { ExternalKey = "qa-invalid-detail", State = "reported", DurationSeconds = null, DetailsJson = details }));
    }

    [Fact]
    public void Legacy_analysis_without_percentage_metadata_remains_readable()
    {
        const string legacy = """
            {"from":"2001-01-01","to":"2001-01-01","cutoff":"2001-01-02T12:00:00Z",
            "toleranceMinutes":30,"days":[{"day":"2001-01-01","vrSeconds":3600,"mondaySeconds":7200,
            "deltaSeconds":3600,"partial":false,"issues":["above_tolerance"]}],
            "vrSeconds":3600,"mondaySeconds":7200,"deltaSeconds":3600,"absoluteDivergenceSeconds":3600,
            "hasIssues":true,"settingsVersion":"00000000-0000-0000-0000-000000000001","sources":[]}
            """;
        var report = TimeAnalysisJson.Read(legacy);
        Assert.Null(report.PercentageAssessment);
        Assert.Equal(3600, report.DeltaSeconds);
        Assert.Single(report.Days);
    }
}
