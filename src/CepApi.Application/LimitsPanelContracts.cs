using CepApi.Domain;

namespace CepApi.Application;

public sealed record LimitsPanelPersonResponse(Guid Id, string Name, long? MondaySeconds,
    long? VrSeconds, long? MetaSeconds, long? DeltaSeconds, decimal? SaldoPercentual,
    decimal? DivergenciaPercentual, bool AcimaSaldo, bool AcimaDivergencia,
    int DiasForaDoLimite, int DiasContados, int Folgas, int SemPonto, int DiasMortos,
    int Parciais, int SemanasForaDoLimite, int NaoAjustadas = 0);

public sealed record LimitsPanelResponse(DateOnly From, DateOnly To, EmploymentType Type,
    decimal LimiteIndice, int QuantidadeColaboradores, int AcimaSaldo, int AcimaDivergencia,
    DateTimeOffset? AtualizadoEm, IReadOnlyList<LimitsPanelPersonResponse> People,
    LimitsPanelSummaryResponse Summary, int NaoAjustadas = 0);

public sealed record LimitsPanelSummaryResponse(long? MondaySeconds, long? VrSeconds, long? MetaSeconds,
    long? DeltaSeconds, long? AbsoluteDivergenceSeconds, int PersonDays, int MondayDays,
    int VrDays, int MetaDays, int ComparableDays, int NonComparableDays, int AboveToleranceDays)
{
    public static LimitsPanelSummaryResponse From(TimeSelectionSummary summary) => new(
        summary.MondaySeconds, summary.VrSeconds, summary.MetaSeconds, summary.DeltaSeconds,
        summary.AbsoluteDivergenceSeconds, summary.PersonDays, summary.MondayDays, summary.VrDays,
        summary.MetaDays, summary.ComparableDays, summary.NonComparableDays, summary.AboveToleranceDays);
}

public sealed record LimitsPanelMondayTask(string? Title, int? DurationSeconds,
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, bool Running, string? Url = null);

public sealed record LimitsPanelVrPunches(IReadOnlyList<TimeOnly>? Punches,
    long? DurationSeconds, IReadOnlyList<LimitsPanelPunch>? Details = null);

public sealed record LimitsPanelPunch(TimeOnly Time, bool Justified);

public sealed record LimitsPanelDayResponse(DateOnly Day, string Status, bool Partial,
    bool Counted, long? MondaySeconds, long? VrSeconds, long? MetaSeconds,
    long? DeltaSeconds, IReadOnlyList<string> Issues,
    IReadOnlyList<LimitsPanelMondayTask> MondayTasks, LimitsPanelVrPunches? Vr,
    int ToleranceSeconds = 0);

public sealed record LimitsPanelDaysResponse(Guid PersonId, string Name, EmploymentType Type,
    DateOnly From, DateOnly To, DateTimeOffset? AtualizadoEm,
    IReadOnlyList<LimitsPanelDayResponse> Days);

public sealed record PersonalWeekResponse(DateOnly From, DateOnly To, bool Partial,
    long? MondaySeconds, long? VrSeconds, long? MetaSeconds, long? DeltaSeconds,
    bool IncludesToday);

public sealed record PersonalTimeDaysResponse(Guid PersonId, EmploymentType Type,
    DateOnly From, DateOnly To, DateTimeOffset? AtualizadoEm,
    PersonalWeekResponse Week, IReadOnlyList<LimitsPanelDayResponse> Days);
