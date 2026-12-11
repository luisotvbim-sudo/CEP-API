using CepApi.Domain;

namespace CepApi.Application;

public sealed record HoursPanelDay(DateOnly Day, HoursTotals Totals, HoursPercentage Percentage);
public sealed record HoursPanelPerson(Guid Id, string Name, HoursTotals Totals,
    HoursPercentage Percentage, IReadOnlyList<HoursPanelDay> Days);
public sealed record HoursPanelResponse(DateOnly From, DateOnly To, DateTimeOffset GeneratedAt,
    decimal LimitPercent, IReadOnlyList<PersonalOverviewPeriod> Periods, IReadOnlyList<HoursPanelPerson> People)
{
    public DateOnly? ClosedThrough { get; init; }
}
public sealed record HoursPanelNoticeRequest(Guid RequestId, DateOnly From, DateOnly To,
    string Criterion, DateOnly? Day = null);
public sealed record HoursPanelRecipient(Guid PersonId, string Name, string Message);
public sealed record HoursPanelExclusion(Guid PersonId, string Name, IReadOnlyList<string> Reasons);
public sealed record HoursPanelPreview(IReadOnlyList<HoursPanelRecipient> Recipients, int ExcludedCount)
{
    public IReadOnlyList<HoursPanelExclusion> Exclusions { get; init; } = [];
}
public sealed record HoursPanelSent(Guid Id, int RecipientCount);
public sealed record HoursPanelAssessment(string Criterion, decimal ValuePercent, decimal LimitPercent,
    long BaseSeconds, int ExcludedDays);
