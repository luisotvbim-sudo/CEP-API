using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Services;

public sealed class HoursPanelService(AppDbContext db, HoursSummaryService summary)
{
    public async Task<HoursPanelResponse> ReadAsync(Guid organizationId, DateOnly from, DateOnly to,
        DateTimeOffset now, CancellationToken ct) =>
        (await ReadSnapshotAsync(organizationId, from, to, now, ct)).Panel;

    public sealed record Snapshot(HoursPanelResponse Panel, HoursSummaryResponse Summary);

    public async Task<Snapshot> ReadSnapshotAsync(Guid organizationId, DateOnly from, DateOnly to,
        DateTimeOffset now, CancellationToken ct)
    {
        var report = await summary.ReadAsync(organizationId, from, to, now, ct);
        var records = await db.WorkforceTimeRecords.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && !x.IsRemoved && x.WorkDate >= from && x.WorkDate <= to)
            .ToListAsync(ct);
        var people = await db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId)
            .Select(x => new { x.Id, x.MondayIdentityId, x.VrMaisIdentityId,
                ProfilesActive = x.MondayIdentity.IsActive && x.VrMaisIdentity.IsActive }).ToDictionaryAsync(x => x.Id, ct);
        var eligible = await db.ActiveNotificationRecipients(organizationId, null).Select(x => x.Id).ToArrayAsync(ct);
        var byIdentity = records.ToLookup(x => x.ExternalIdentityId);
        var panel = new HoursPanelResponse(from, to, now, HoursPercentage.Limit, PersonalOverviewProjection.Periods(now), report.People.Select(person =>
        {
            var identities = people[person.Id];
            var rows = byIdentity[identities.MondayIdentityId].Concat(byIdentity[identities.VrMaisIdentityId]).ToArray();
            var activity = rows.Where(HoursPercentage.HasActivity).Select(x => x.WorkDate).ToHashSet();
            var observed = rows.Where(x => x.State != "missing").Select(x => x.WorkDate).ToHashSet();
            HoursPercentage Percentage(IReadOnlyList<TimeAnalysisDay> days) => HoursPercentage.Calculate(days,
                activity, observed, identities.ProfilesActive, eligible.Contains(person.Id));
            return new HoursPanelPerson(person.Id, person.Name, HoursTotals.Sum(person.Days),
                Percentage(person.Days), person.Days.Select(day =>
                    new HoursPanelDay(day.Day, HoursTotals.Sum([day]), Percentage([day]))).ToArray());
        }).ToArray())
        {
            ClosedThrough = from < TimeAnalysisEngine.LocalDate(now)
                ? (to < TimeAnalysisEngine.LocalDate(now) ? to : TimeAnalysisEngine.LocalDate(now).AddDays(-1)) : null
        };
        return new(panel, report);
    }
}
