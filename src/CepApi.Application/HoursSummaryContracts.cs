using CepApi.Domain;

namespace CepApi.Application;

public sealed record HoursPersonResponse(Guid Id, string Name, HoursTotals Totals,
    IReadOnlyList<TimeAnalysisDay> Days, DateTimeOffset? AtualizadoEm = null);
public sealed record HoursSummaryResponse(DateOnly From, DateOnly To, DateTimeOffset GeneratedAt,
    int ToleranceMinutes, HoursTotals Organization, IReadOnlyList<HoursPersonResponse> People);
