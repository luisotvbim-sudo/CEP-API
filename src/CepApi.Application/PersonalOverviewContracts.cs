using CepApi.Domain;

namespace CepApi.Application;

public enum PersonalOverviewStatus { Regular, Difference, Incomplete, NotAssociated, InactiveIdentity }
public sealed record PersonalOverviewPeriod(AnalysisPeriod Period, DateOnly From, DateOnly To);
public sealed record PersonalOverviewDay(DateOnly Day, PersonalOverviewStatus Status, bool Partial,
    IReadOnlyList<string> Issues);
public sealed record PersonalSourceDay(DateOnly Day, long? VrSeconds, long? MondaySeconds);
public sealed record PersonalOverviewResponse(AnalysisPeriod Period, DateTimeOffset Cutoff,
    IReadOnlyList<PersonalOverviewPeriod> Periods, PersonalOverviewStatus Status,
    TimeAnalysisResponse? Analysis, IReadOnlyList<PersonalOverviewDay> AttentionDays,
    IReadOnlyList<PersonalSourceDay> AvailableSourceDays)
{
    public IReadOnlyList<LimitsPanelMondayTask> MondayTasks { get; init; } = [];
}

/// <summary>Projects the shared engine's evidence without inventing totals or a second tolerance rule.</summary>
public static class PersonalOverviewProjection
{
    public static PersonalOverviewStatus DayStatus(TimeAnalysisDay day)
        => day.Status is "incomplete" or "odd_punches" or "running_timer" or "sem_ponto" ||
            day.Issues.Any(issue => issue is "incomplete" or "odd_punches" or "running_timer") ||
            day.DeltaSeconds is null && day.Status is not "folga"
            ? PersonalOverviewStatus.Incomplete
            : day.Issues.Contains("above_tolerance") ? PersonalOverviewStatus.Difference : PersonalOverviewStatus.Regular;

    public static PersonalOverviewResponse FromAnalysis(AnalysisPeriod period, TimeAnalysisResponse analysis,
        IReadOnlyList<PersonalSourceDay> availableSourceDays)
    {
        var days = analysis.Days.Select(day => new PersonalOverviewDay(day.Day, DayStatus(day), day.Partial, day.Issues)).ToArray();
        var requiredSources = analysis.EmploymentType == EmploymentType.Pj
            ? new[] { ExternalWorkforceSource.Monday }
            : new[] { ExternalWorkforceSource.Monday, ExternalWorkforceSource.VrMais };
        var complete = requiredSources.All(source => analysis.Sources.Any(x => x.Source == source && x.Status == "complete")) &&
            days.All(day => day.Status != PersonalOverviewStatus.Incomplete);
        var status = !complete ? PersonalOverviewStatus.Incomplete :
            days.Any(day => day.Status == PersonalOverviewStatus.Difference) ? PersonalOverviewStatus.Difference : PersonalOverviewStatus.Regular;
        return new(period, analysis.Cutoff, Periods(analysis.Cutoff), status, analysis,
            days.Where(day => day.Status != PersonalOverviewStatus.Regular).ToArray(), availableSourceDays);
    }

    public static IReadOnlyList<PersonalOverviewPeriod> Periods(DateTimeOffset cutoff)
        => new[] { AnalysisPeriod.Daily, AnalysisPeriod.Weekly, AnalysisPeriod.Sprint,
            AnalysisPeriod.PreviousDay }.Select(period =>
        {
            var window = TimeAnalysisEngine.ResolvePeriod(period, cutoff);
            return new PersonalOverviewPeriod(period, window.From, window.To);
        }).ToArray();
}
