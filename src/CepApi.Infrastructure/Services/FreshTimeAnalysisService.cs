using System.Text.Json;
using CepApi.Application;
using CepApi.Domain;

namespace CepApi.Infrastructure.Services;

/// <summary>Fresh source reads and the shared engine for both notices and interactive decisions.</summary>
public sealed class FreshTimeAnalysisService(IClock clock, IEnumerable<IExternalWorkforceTimeSource> sources)
{
    public async Task<(Dictionary<ExternalWorkforceSource, ExternalWorkforceTimeSnapshot> Snapshots,
        List<TimeAnalysisSourceResponse> States)> FetchAsync(
        IReadOnlyCollection<WorkforcePerson> people, AnalysisWindow window, CancellationToken cancellationToken)
    {
        var snapshots = new Dictionary<ExternalWorkforceSource, ExternalWorkforceTimeSnapshot>();
        var sourceStates = new List<TimeAnalysisSourceResponse>();
        foreach (var source in sources)
        {
            if (source.Source == ExternalWorkforceSource.VrMais &&
                people.All(person => EmploymentTypeResolver.Resolve(person) == EmploymentType.Pj)) continue;
            var ids = people.Where(p => p.IsActive && (source.Source == ExternalWorkforceSource.Monday ||
                    EmploymentTypeResolver.Resolve(p) == EmploymentType.Clt))
                .Select(p => source.Source == ExternalWorkforceSource.Monday ? p.MondayIdentity : p.VrMaisIdentity)
                .Where(x => x is { IsActive: true }).Select(x => x!.ExternalId).Distinct().ToArray();
            if (ids.Length == 0)
            {
                sourceStates.Add(new(source.Source, "incomplete", "source_scope_empty", clock.UtcNow));
                continue;
            }
            try
            {
                var snapshot = source is IExternalWorkforceOverlapTimeSource overlap
                    ? await overlap.FetchIncludingOverlapAsync(window.From, window.To, ids, cancellationToken)
                    : await source.FetchAsync(window.From, window.To, ids, cancellationToken);
                snapshots[source.Source] = snapshot;
                sourceStates.Add(new(source.Source, snapshot.Complete && snapshot.From <= window.From && snapshot.To >= window.To ? "complete" : "incomplete", null, clock.UtcNow));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is ExternalDirectoryException or HttpRequestException or TaskCanceledException or JsonException)
            {
                var errorCode = exception is ExternalDirectoryException external ? external.Code : "source_unavailable";
                sourceStates.Add(new(source.Source, "incomplete", errorCode, clock.UtcNow));
            }
        }
        foreach (var source in Enum.GetValues<ExternalWorkforceSource>())
            if (!sourceStates.Any(x => x.Source == source))
                sourceStates.Add(new(source, "incomplete", "source_unavailable", clock.UtcNow));
        return (snapshots, sourceStates);
    }

    public TimeAnalysisResponse Analyze(WorkforcePerson person, AnalysisWindow window, int toleranceMinutes, Guid settingsVersion,
        Dictionary<ExternalWorkforceSource, ExternalWorkforceTimeSnapshot> snapshots, List<TimeAnalysisSourceResponse> sourceStates,
        TimeAnalysisRules? rules = null, IReadOnlyList<TimeHoliday>? holidays = null,
        IReadOnlyList<PunchJustification>? justifications = null)
        => AnalyzeCore(person, window, toleranceMinutes, settingsVersion, snapshots, sourceStates, false, rules, holidays, justifications);

    internal TimeAnalysisResponse ProjectAvailableSource(WorkforcePerson person, AnalysisWindow window, int toleranceMinutes, Guid settingsVersion,
        ExternalWorkforceSource source, ExternalWorkforceTimeSnapshot snapshot, List<TimeAnalysisSourceResponse> sourceStates,
        TimeAnalysisRules? rules = null, IReadOnlyList<TimeHoliday>? holidays = null,
        IReadOnlyList<PunchJustification>? justifications = null)
        => AnalyzeCore(person, window, toleranceMinutes, settingsVersion, new() { [source] = snapshot }, sourceStates, true, rules, holidays, justifications);

    private TimeAnalysisResponse AnalyzeCore(WorkforcePerson person, AnalysisWindow window, int toleranceMinutes, Guid settingsVersion,
        Dictionary<ExternalWorkforceSource, ExternalWorkforceTimeSnapshot> snapshots, List<TimeAnalysisSourceResponse> sourceStates,
        bool preserveAvailableSourceValues = false, TimeAnalysisRules? rules = null, IReadOnlyList<TimeHoliday>? holidays = null,
        IReadOnlyList<PunchJustification>? justifications = null)
    {
        var employmentType = EmploymentTypeResolver.Resolve(person);
        var records = new List<WorkforceTimeRecord>();
        foreach (var (source, sourceRecords) in snapshots.ToDictionary(pair => pair.Key, pair => pair.Value.Records.ToLookup(record => record.ExternalIdentityId, StringComparer.Ordinal)))
        {
            if (source == ExternalWorkforceSource.VrMais && employmentType == EmploymentType.Pj) continue;
            var identity = source == ExternalWorkforceSource.Monday ? person.MondayIdentity : person.VrMaisIdentity;
            if (identity is null) continue;
            records.AddRange(sourceRecords[identity.ExternalId].Select(r => new WorkforceTimeRecord
            {
                OrganizationId = person.OrganizationId,
                ExternalIdentityId = identity.Id,
                Source = source,
                ExternalKey = r.ExternalKey,
                WorkDate = r.WorkDate,
                StartedAt = r.StartedAt,
                EndedAt = r.EndedAt,
                DurationSeconds = r.DurationSeconds,
                State = r.State,
                Title = r.Title,
                DetailsJson = r.DetailsJson,
                LastSyncedAt = clock.UtcNow
            }));
        }
        var required = employmentType == EmploymentType.Pj
            ? new[] { ExternalWorkforceSource.Monday }
            : new[] { ExternalWorkforceSource.Monday, ExternalWorkforceSource.VrMais };
        var complete = required.All(source => snapshots.TryGetValue(source, out var snapshot) && snapshot.Complete &&
            snapshot.From <= window.From && snapshot.To >= window.To) && person.MondayIdentity.IsActive &&
            (employmentType == EmploymentType.Pj || person.VrMaisIdentity is { IsActive: true });
        var effective = employmentType == EmploymentType.Clt && person.VrMaisIdentityId is { } vrId
            ? PunchJustificationRules.Apply(records, justifications ?? [], person.OrganizationId, vrId, window.Cutoff)
            : records;
        var analysis = TimeAnalysisEngine.Analyze(window.From, window.To, window.Cutoff, toleranceMinutes, effective,
            complete || preserveAvailableSourceValues, employmentType, holidays, rules);
        return new TimeAnalysisResponse(analysis.From, analysis.To, analysis.Cutoff, analysis.ToleranceMinutes, analysis.Days,
            analysis.VrSeconds, analysis.MondaySeconds, analysis.DeltaSeconds, analysis.AbsoluteDivergenceSeconds, analysis.HasIssues, settingsVersion, sourceStates)
        {
            EmploymentType = employmentType,
            BaseSeconds = analysis.BaseSeconds, SaldoPercentual = analysis.SaldoPercentual,
            DivergenciaPercentual = analysis.DivergenciaPercentual, LimiteIndice = analysis.LimiteIndice,
            AcimaSaldo = analysis.AcimaSaldo, AcimaDivergencia = analysis.AcimaDivergencia,
            DiasContados = analysis.DiasContados, Folgas = analysis.Folgas, SemPonto = analysis.SemPonto,
            DiasMortos = analysis.DiasMortos, DiasForaDoLimite = analysis.DiasForaDoLimite,
            SemanasForaDoLimite = analysis.SemanasForaDoLimite
        };
    }
}
