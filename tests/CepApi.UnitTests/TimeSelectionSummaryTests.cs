using CepApi.Domain;

namespace CepApi.UnitTests;

public sealed class TimeSelectionSummaryTests
{
    private static readonly DateOnly From = new(2026, 9, 21);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-28T12:00:00-03:00");

    [Fact]
    public void Clt_keeps_known_sources_and_uses_only_comparable_days_for_balance_and_divergence()
    {
        WorkforceTimeRecord[] records = [Monday(21, 6), Vr(21, 8), Monday(22, 10), Vr(22, 8),
            Monday(23, 20), Vr(23, 20), Vr(24, 4), Monday(25, 2)];
        var days = TimeAnalysisEngine.SummarizeImportedDays(From, From.AddDays(6), Now, 30,
            records, holidays: [new(From.AddDays(2), "Feriado", "municipal", true)],
            vrCovered: day => day != From.AddDays(3));
        var result = TimeAnalysisEngine.SummarizeSelection(days, EmploymentType.Clt);
        Assert.Equal(4, result.PersonDays);
        Assert.Equal(18 * 3600, result.MondaySeconds);
        Assert.Equal(20 * 3600, result.VrSeconds);
        Assert.Null(result.MetaSeconds);
        Assert.Equal(4, result.MondayDays);
        Assert.Equal(4, result.VrDays);
        Assert.Equal(0, result.MetaDays);
        Assert.Equal(3, result.ComparableDays);
        Assert.Equal(1, result.NonComparableDays);
        Assert.Equal(-4 * 3600, result.DeltaSeconds);
        Assert.Equal(8 * 3600, result.AbsoluteDivergenceSeconds);
        Assert.Equal(3, result.AboveToleranceDays);
        var total = TimeAnalysisEngine.Aggregate(From, From.AddDays(6), Now, new(), days);
        Assert.Equal(total.DeltaSeconds, result.DeltaSeconds);
        Assert.Equal(total.AbsoluteDivergenceSeconds, result.AbsoluteDivergenceSeconds);
        Assert.Equal(total.DiasContados, result.ComparableDays);
        Assert.Equal(total.DiasForaDoLimite, result.AboveToleranceDays);
    }

    [Fact]
    public void Rest_holiday_and_weekend_days_are_outside_coverage_and_unknown_stays_null()
    {
        var days = TimeAnalysisEngine.SummarizeImportedDays(From, From.AddDays(6), Now, 30, [],
            holidays: [new(From.AddDays(2), "Feriado", "municipal", true)], vrCovered: _ => true);
        var rest = TimeAnalysisEngine.SummarizeSelection(days, EmploymentType.Clt);
        Assert.Equal(0, rest.PersonDays);
        Assert.Equal(0, rest.ComparableDays);
        Assert.Null(rest.MondaySeconds);
        Assert.Null(rest.VrSeconds);
        Assert.Null(rest.DeltaSeconds);
        var unknownDay = new TimeAnalysisDay(From, null, null, null, false, ["incomplete"]);
        var unknown = TimeAnalysisEngine.SummarizeSelection([unknownDay], EmploymentType.Clt);
        Assert.Equal(1, unknown.PersonDays);
        Assert.Equal(1, unknown.NonComparableDays);
        Assert.Equal(0, unknown.MondayDays);
        Assert.Equal(0, unknown.VrDays);
        Assert.Null(unknown.MondaySeconds);
        Assert.Null(unknown.VrSeconds);
        Assert.Null(unknown.DeltaSeconds);
        Assert.Null(unknown.AbsoluteDivergenceSeconds);
    }

    [Fact]
    public void Pj_dead_day_keeps_zero_and_target_and_exact_daily_tolerance_is_allowed()
    {
        var days = TimeAnalysisEngine.SummarizeImportedDays(From, From.AddDays(4), Now, 30,
            [Monday(21, 7), Monday(22, 9), Monday(23, 20), Monday(24, 8)], EmploymentType.Pj,
            [new(From.AddDays(2), "Feriado", "municipal", true)]);
        var result = TimeAnalysisEngine.SummarizeSelection(days, EmploymentType.Pj);
        Assert.Equal(4, result.PersonDays);
        Assert.Equal(4, result.MondayDays);
        Assert.Equal(4, result.MetaDays);
        Assert.Equal(24 * 3600, result.MondaySeconds);
        Assert.Equal(32 * 3600, result.MetaSeconds);
        Assert.Equal(0, result.VrDays);
        Assert.Null(result.VrSeconds);
        Assert.Equal(4, result.ComparableDays);
        Assert.Equal(0, result.NonComparableDays);
        Assert.Equal(-8 * 3600, result.DeltaSeconds);
        Assert.Equal(10 * 3600, result.AbsoluteDivergenceSeconds);
        Assert.Equal(1, result.AboveToleranceDays);
        Assert.Equal("dia_morto", days[^1].Status);
    }

    [Fact]
    public void Opposite_daily_differences_cancel_balance_without_cancelling_divergence()
    {
        var days = TimeAnalysisEngine.SummarizeImportedDays(From, From.AddDays(1), Now, 30,
            [Monday(21, 6), Vr(21, 8), Monday(22, 10), Vr(22, 8)]);
        var result = TimeAnalysisEngine.SummarizeSelection(days, EmploymentType.Clt);
        Assert.Equal(0, result.DeltaSeconds);
        Assert.Equal(4 * 3600, result.AbsoluteDivergenceSeconds);
        Assert.Equal(2, result.AboveToleranceDays);
    }

    private static WorkforceTimeRecord Monday(int day, int hours)
    {
        var date = new DateOnly(2026, 9, day);
        var start = TimeAnalysisEngine.StartOfDay(date).AddHours(3);
        return new() { Source = ExternalWorkforceSource.Monday, WorkDate = date,
            ExternalKey = Guid.NewGuid().ToString("N"), State = "closed", StartedAt = start,
            EndedAt = start.AddHours(hours), DurationSeconds = hours * 3600 };
    }

    private static WorkforceTimeRecord Vr(int day, int hours) => new()
    {
        Source = ExternalWorkforceSource.VrMais, WorkDate = new(2026, 9, day),
        ExternalKey = Guid.NewGuid().ToString("N"), State = "reported", DurationSeconds = hours * 3600
    };
}
