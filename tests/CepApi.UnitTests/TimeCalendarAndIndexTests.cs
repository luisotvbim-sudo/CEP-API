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
    public void Holiday_excludes_Clt_but_Pj_keeps_eight_hour_base()
    {
        var holiday = new TimeHoliday(new(2026, 9, 22), "Feriado", "municipal", true);
        var clt = Analyze(holiday.Date, holiday.Date, EmploymentType.Clt, [], [holiday]);
        var pj = Analyze(holiday.Date, holiday.Date, EmploymentType.Pj, [], [holiday]);
        Assert.Empty(clt.Days);
        Assert.Equal(28800, pj.BaseSeconds);
        Assert.Equal("dia_morto", Assert.Single(pj.Days).Status);
        Assert.Equal(0, pj.MondaySeconds);
        Assert.Equal(1, pj.DiasMortos);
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

    private static WorkforceTimeRecord Monday(int day, int seconds) => new()
    {
        Source = ExternalWorkforceSource.Monday, ExternalKey = $"monday:{day}", WorkDate = new(2026, 9, day),
        State = "closed", DurationSeconds = seconds,
        StartedAt = DateTimeOffset.Parse($"2026-09-{day:D2}T08:00:00-03:00"),
        EndedAt = DateTimeOffset.Parse($"2026-09-{day:D2}T08:00:00-03:00").AddSeconds(seconds)
    };
}
