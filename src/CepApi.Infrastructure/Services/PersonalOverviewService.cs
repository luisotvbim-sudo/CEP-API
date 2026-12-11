using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Infrastructure.Services;

public sealed class PersonalOverviewService(AppDbContext db, IClock clock, FreshTimeAnalysisService analysis)
{
    public async Task<PersonalOverviewResponse> ReadAsync(Guid organizationId, Guid userId,
        AnalysisPeriod period, CancellationToken cancellationToken)
    {
        var cutoff = clock.UtcNow;
        var person = await db.ActiveNotificationRecipients(organizationId, userId).AsNoTracking()
            .Include(person => person.MondayIdentity).Include(person => person.VrMaisIdentity)
            .SingleOrDefaultAsync(cancellationToken);
        if (person is null) return Unavailable(PersonalOverviewStatus.NotAssociated);
        if (!person.MondayIdentity.IsActive ||
            EmploymentTypeResolver.Resolve(person) == EmploymentType.Clt && person.VrMaisIdentity is not { IsActive: true })
            return Unavailable(PersonalOverviewStatus.InactiveIdentity);

        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var window = TimeAnalysisEngine.ResolvePeriod(period, cutoff);
        var holidays = await db.Set<TimeControlHoliday>().AsNoTracking().Where(x => x.Date >= window.From && x.Date <= window.To)
            .Select(x => new TimeHoliday(x.Date, x.Name, x.Type, x.CountsAsHoliday)).ToListAsync(cancellationToken);
        var (snapshots, states) = await analysis.FetchAsync([person], window, cancellationToken);
        var justifications = await db.PunchJustifications.AsNoTracking().Where(x =>
            x.WorkforcePersonId == person.Id && x.Date >= window.From && x.Date <= window.To)
            .ToArrayAsync(cancellationToken);
        var result = analysis.Analyze(person, window, settings.ToleranceMinutes, settings.Version, snapshots, states, settings.Rules(), holidays, justifications);

        // Keep the existing all-source aggregate semantics. Separate daily source values only
        // use a complete targeted read for this person, never an organization's import timestamp.
        var available = new Dictionary<ExternalWorkforceSource, IReadOnlyList<TimeAnalysisDay>>();
        foreach (var (source, snapshot) in snapshots)
        {
            if (!snapshot.Complete || snapshot.From > window.From || snapshot.To < window.To) continue;
            var projected = analysis.ProjectAvailableSource(person, window, settings.ToleranceMinutes, settings.Version,
                source, snapshot, states, settings.Rules(), holidays, justifications);
            available[source] = projected.Days;
        }
        var sourceDays = result.Days.Select((day, index) => new PersonalSourceDay(day.Day,
            available.TryGetValue(ExternalWorkforceSource.VrMais, out var vr) ? vr[index].VrSeconds : null,
            available.TryGetValue(ExternalWorkforceSource.Monday, out var monday) ? monday[index].MondaySeconds : null)).ToArray();
        IReadOnlyList<LimitsPanelMondayTask> liveTasks = [];
        if (period == AnalysisPeriod.Daily && snapshots.TryGetValue(ExternalWorkforceSource.Monday, out var mondaySnapshot) &&
            mondaySnapshot.Complete && mondaySnapshot.From <= window.From && mondaySnapshot.To >= window.To)
        {
            var mondayRecords = mondaySnapshot.Records.Where(x => x.ExternalIdentityId == person.MondayIdentity.ExternalId)
                .Select(x => new WorkforceTimeRecord
                {
                    OrganizationId = organizationId, ExternalIdentityId = person.MondayIdentityId,
                    Source = ExternalWorkforceSource.Monday, ExternalKey = x.ExternalKey, WorkDate = x.WorkDate,
                    StartedAt = x.StartedAt, EndedAt = x.EndedAt, DurationSeconds = x.DurationSeconds,
                    State = x.State, Title = x.Title, Url = x.Url, LastSyncedAt = cutoff
                });
            liveTasks = TimeAnalysisEngine.MondaySessions(window.From, cutoff, mondayRecords)
                .Select(x => new LimitsPanelMondayTask(x.Title, x.DurationSeconds,
                    x.StartedAt, x.EndedAt, x.Running, x.Url)).ToArray();
        }
        return PersonalOverviewProjection.FromAnalysis(period, result, sourceDays)
            with { MondayTasks = liveTasks };

        PersonalOverviewResponse Unavailable(PersonalOverviewStatus status)
            => new(period, cutoff, PersonalOverviewProjection.Periods(cutoff), status, null, [], []);
    }
}
