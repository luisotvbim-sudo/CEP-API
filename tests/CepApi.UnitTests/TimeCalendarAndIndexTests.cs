using CepApi.Domain;

namespace CepApi.UnitTests;

public sealed class TimeCalendarAndIndexTests
{
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-10-01T12:00:00-03:00");

    [Fact]
    public void Opposite_two_hour_differences_have_zero_balance_and_25_percent_divergence()
    {
        var result = Analyze(new(2026, 9, 21), new(2026, 9, 22), EmploymentType.Clt,
            [Vr(21, 28800), Monday(21, 21600), Vr(22, 28800), Monday(22, 36000)]);
        Assert.Equal(57600, result.BaseSeconds);
        Assert.Equal(0, result.SaldoPercentual);
        Assert.Equal(25, result.DivergenciaPercentual);
        Assert.Equal(2, result.DiasContados);
    }

    [Fact]
    public void Clt_rest_day_is_excluded_and_missing_punch_is_excluded_from_index()
    {
        var result = Analyze(new(2026, 9, 21), new(2026, 9, 23), EmploymentType.Clt,
            [Monday(22, 3600), Vr(23, 28800)]);
        Assert.Equal("folga", result.Days[0].Status);
        Assert.Equal("sem_ponto", result.Days[1].Status);
        Assert.Equal(1, result.Folgas);
        Assert.Equal(1, result.SemPonto);
        Assert.Equal(1, result.DiasContados);
        Assert.Equal(-100, result.SaldoPercentual);
    }

    [Fact]
    public void Imported_empty_clt_closed_day_requires_coverage_and_today_remains_incomplete()
    {
        var yesterday = new DateOnly(2026, 9, 30);
        var closed = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(yesterday, yesterday,
            Cutoff, 30, [], EmploymentType.Clt, useStoredToday: true, vrCovered: _ => true));
        Assert.Equal("folga", closed.Status);
        Assert.False(closed.Counted);
        Assert.Empty(closed.Issues);
        var totals = TimeAnalysisEngine.Aggregate(yesterday, yesterday, Cutoff,
            new TimeAnalysisRules(), [closed]);
        Assert.Equal(1, totals.Folgas);
        Assert.Equal(0, totals.DiasContados);
        Assert.False(totals.HasIssues);
        Assert.Null(totals.MondaySeconds);

        var today = new DateOnly(2026, 10, 1);
        var open = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(today, today,
            Cutoff, 30, [], EmploymentType.Clt, useStoredToday: true, vrCovered: _ => true));
        Assert.True(open.Partial);
        Assert.Equal("incomplete", open.Status);
        Assert.Equal(0, TimeAnalysisEngine.Aggregate(today, today, Cutoff,
            new TimeAnalysisRules(), [open]).Folgas);
        var uncovered = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(today, today,
            Cutoff, 30, [], EmploymentType.Clt, useStoredToday: true));
        Assert.Equal("incomplete", uncovered.Status);
        Assert.Null(uncovered.VrSeconds);

        var pj = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(yesterday, yesterday,
            Cutoff, 30, [], EmploymentType.Pj));
        Assert.Equal("dia_morto", pj.Status);
        Assert.True(pj.Counted);
        Assert.Equal(-28800, pj.DeltaSeconds);
    }

    [Fact]
    public void Imported_missing_vr_day_with_coverage_and_no_monday_is_rest()
    {
        var day = new DateOnly(2026, 9, 30);
        var result = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(day, day, Cutoff, 30,
            [MissingVr(day)], vrCovered: _ => true));

        Assert.Equal("folga", result.Status);
        Assert.Equal(0, result.VrSeconds);
        Assert.Equal(0, result.MondaySeconds);
        Assert.False(result.Counted);
        Assert.Empty(result.Issues);
        Assert.Equal(1, TimeAnalysisEngine.Aggregate(day, day, Cutoff,
            new TimeAnalysisRules(), [result]).Folgas);
    }

    [Fact]
    public void Imported_missing_vr_day_without_coverage_remains_unknown()
    {
        var day = new DateOnly(2026, 9, 30);
        var result = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(day, day, Cutoff, 30,
            [MissingVr(day)]));

        Assert.Equal("incomplete", result.Status);
        Assert.Null(result.VrSeconds);
        Assert.False(result.Counted);
        Assert.Contains("incomplete", result.Issues);
    }

    [Fact]
    public void Imported_missing_vr_day_with_inconsistent_details_is_not_zero()
    {
        var day = new DateOnly(2026, 9, 30);
        var inconsistent = MissingVr(day);
        inconsistent.DetailsJson = "{\"timeCards\":[\"08:00\"]}";
        var result = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(day, day, Cutoff, 30,
            [inconsistent], vrCovered: _ => true));

        Assert.Equal("incomplete", result.Status);
        Assert.Null(result.VrSeconds);
    }

    [Fact]
    public void Imported_missing_vr_day_with_monday_is_sem_ponto_and_empty_today_is_incomplete()
    {
        var day = new DateOnly(2026, 9, 30);
        var worked = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(day, day, Cutoff, 30,
            [MissingVr(day), Monday(30, 3600)], vrCovered: _ => true));
        Assert.Equal("sem_ponto", worked.Status);
        Assert.Equal(0, worked.VrSeconds);
        Assert.Equal(3600, worked.MondaySeconds);
        Assert.False(worked.Counted);

        var today = new DateOnly(2026, 10, 1);
        var partial = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(today, today, Cutoff, 30,
            [MissingVr(today)], useStoredToday: true, vrCovered: _ => true));
        Assert.True(partial.Partial);
        Assert.Equal("incomplete", partial.Status);
        Assert.Equal(0, partial.VrSeconds);
    }

    [Fact]
    public void Imported_reported_vr_day_keeps_its_existing_counted_result()
    {
        var day = new DateOnly(2026, 9, 30);
        var result = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(day, day, Cutoff, 30,
            [new WorkforceTimeRecord
            {
                Source = ExternalWorkforceSource.VrMais, ExternalKey = "reported", WorkDate = day,
                State = "reported", DurationSeconds = 3600,
                DetailsJson = "{\"timeCards\":[\"08:00\",\"09:00\"]}"
            }, Monday(30, 3600)], vrCovered: _ => true));

        Assert.Equal("contado", result.Status);
        Assert.Equal(3600, result.VrSeconds);
        Assert.Equal(0, result.DeltaSeconds);
        Assert.True(result.Counted);
    }

    [Fact]
    public void Holiday_excludes_Clt_and_Pj_from_days_and_totals()
    {
        var holiday = new TimeHoliday(new(2026, 9, 22), "Feriado", "municipal", true);
        var clt = Analyze(holiday.Date, holiday.Date, EmploymentType.Clt, [], [holiday]);
        var pj = Analyze(holiday.Date, holiday.Date, EmploymentType.Pj, [], [holiday]);
        Assert.Empty(clt.Days);
        Assert.Empty(pj.Days);
        Assert.Equal(0, pj.BaseSeconds);
        Assert.Null(pj.MondaySeconds);
        Assert.Equal(0, pj.DiasMortos);
    }

    [Fact]
    public void Bh_holiday_and_weekend_never_appear_in_imported_detail()
    {
        var holiday = new TimeHoliday(new(2026, 12, 8), "Imaculada Conceição", "municipal", true);
        var now = DateTimeOffset.Parse("2026-12-10T12:00:00-03:00");
        foreach (var type in new[] { EmploymentType.Clt, EmploymentType.Pj })
        {
            var days = TimeAnalysisEngine.SummarizeImportedDays(new(2026, 12, 5), new(2026, 12, 9),
                now, 30, [], type, [holiday]);
            Assert.Equal(new[] { new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 9) },
                days.Select(x => x.Day));
            Assert.DoesNotContain(days, x => x.Day == holiday.Date);
        }
    }

    [Fact]
    public void Pj_daily_limit_is_strictly_above_one_hour()
    {
        var inside = Analyze(new(2026, 9, 22), new(2026, 9, 22), EmploymentType.Pj, [Monday(22, 32400)]);
        var outside = Analyze(new(2026, 9, 22), new(2026, 9, 22), EmploymentType.Pj, [Monday(22, 32460)]);
        Assert.Equal("contado", Assert.Single(inside.Days).Status);
        Assert.Equal("fora_do_limite", Assert.Single(outside.Days).Status);
        Assert.Equal(1, outside.DiasForaDoLimite);
    }

    [Fact]
    public void Pj_weekly_limit_accepts_35_hours_and_rejects_34_hours_59_minutes()
    {
        var firstFour = new[] { 21, 22, 23, 24 }.Select(day => Monday(day, 25200)).ToArray();
        var inside = Analyze(new(2026, 9, 21), new(2026, 9, 25), EmploymentType.Pj,
            [.. firstFour, Monday(25, 25200)]);
        var outside = Analyze(new(2026, 9, 21), new(2026, 9, 25), EmploymentType.Pj,
            [.. firstFour, Monday(25, 25140)]);
        Assert.Equal(0, inside.SemanasForaDoLimite);
        Assert.Equal(1, outside.SemanasForaDoLimite);
    }

    [Fact]
    public void Current_friday_is_not_a_complete_pj_week()
    {
        var friday = new DateOnly(2026, 9, 25);
        var cutoff = DateTimeOffset.Parse("2026-09-25T12:00:00-03:00");
        var days = TimeAnalysisEngine.SummarizeImportedDays(new DateOnly(2026, 9, 21), friday,
            cutoff, 30, [], EmploymentType.Pj);
        Assert.True(days[^1].Partial);
        Assert.Equal(0, TimeAnalysisEngine.Aggregate(days[0].Day, friday, cutoff,
            new TimeAnalysisRules(), days).SemanasForaDoLimite);
    }

    [Fact]
    public void Weekend_never_appears_and_zero_base_has_null_percentages()
    {
        var result = Analyze(new(2026, 9, 25), new(2026, 9, 28), EmploymentType.Clt, []);
        Assert.Equal(new[] { new DateOnly(2026, 9, 25), new DateOnly(2026, 9, 28) }, result.Days.Select(x => x.Day));
        Assert.Equal(0, result.BaseSeconds);
        Assert.Null(result.SaldoPercentual);
        Assert.Null(result.DivergenciaPercentual);
    }

    [Fact]
    public void Exact_seven_percent_is_inside()
    {
        var result = Analyze(new(2026, 9, 22), new(2026, 9, 22), EmploymentType.Clt,
            [Vr(22, 28800), Monday(22, 30816)]);
        Assert.Equal(7, result.SaldoPercentual);
        Assert.Equal(7, result.DivergenciaPercentual);
        Assert.False(result.AcimaSaldo);
        Assert.False(result.AcimaDivergencia);
    }

    [Fact]
    public void Panel_today_uses_stored_vr_total_and_keeps_partial_flag()
    {
        var now = DateTimeOffset.Parse("2026-10-01T12:00:00-03:00");
        var day = new DateOnly(2026, 10, 1);
        var monday = new WorkforceTimeRecord
        {
            Source = ExternalWorkforceSource.Monday, ExternalKey = "today:monday", WorkDate = day,
            State = "closed", StartedAt = now.AddHours(-4), EndedAt = now.AddHours(-2),
            DurationSeconds = 7200
        };
        var vr = new WorkforceTimeRecord
        {
            Source = ExternalWorkforceSource.VrMais, ExternalKey = "today:vr", WorkDate = day,
            State = "reported", DurationSeconds = 7200, DetailsJson = "{\"timeCards\":[\"08:00\",\"10:00\"]"
        };
        var stored = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(day, day, now, 30,
            [monday, vr], useStoredToday: true));
        Assert.True(stored.Partial);
        Assert.True(stored.Counted);
        Assert.Equal(7200, stored.VrSeconds);
        Assert.Equal(0, stored.DeltaSeconds);
        Assert.Null(Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(day, day, now, 30,
            [monday, vr])).VrSeconds);
    }

    [Fact]
    public void Facultative_day_only_excludes_Clt_when_enabled()
    {
        var date = new DateOnly(2026, 9, 22);
        var optional = new TimeHoliday(date, "Facultativo", "facultativo", false);
        Assert.Single(Analyze(date, date, EmploymentType.Clt, [], [optional]).Days);
        Assert.Empty(Analyze(date, date, EmploymentType.Clt, [], [optional with { CountsAsHoliday = true }]).Days);
    }

    private static TimeAnalysisResult Analyze(DateOnly from, DateOnly to, EmploymentType type,
        WorkforceTimeRecord[] records, TimeHoliday[]? holidays = null) =>
        TimeAnalysisEngine.Analyze(from, to, Cutoff, 30, records, true, type, holidays);

    private static WorkforceTimeRecord Vr(int day, int seconds) => new()
    {
        Source = ExternalWorkforceSource.VrMais, ExternalKey = $"vr:{day}", WorkDate = new(2026, 9, day),
        State = "reported", DurationSeconds = seconds
    };

    private static WorkforceTimeRecord MissingVr(DateOnly day) => new()
    {
        Source = ExternalWorkforceSource.VrMais, ExternalKey = $"vr:{day:yyyy-MM-dd}", WorkDate = day,
        State = "missing", DurationSeconds = null, DetailsJson = "{\"timeCards\":[]}"
    };

    private static WorkforceTimeRecord Monday(int day, int seconds) => new()
    {
        Source = ExternalWorkforceSource.Monday, ExternalKey = $"monday:{day}", WorkDate = new(2026, 9, day),
        State = "closed", DurationSeconds = seconds,
        StartedAt = DateTimeOffset.Parse($"2026-09-{day:D2}T08:00:00-03:00"),
        EndedAt = DateTimeOffset.Parse($"2026-09-{day:D2}T08:00:00-03:00").AddSeconds(seconds)
    };
}
