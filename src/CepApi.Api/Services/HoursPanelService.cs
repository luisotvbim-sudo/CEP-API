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
            .Select(x => new { x.ExternalIdentityId, x.WorkDate }).Distinct().ToListAsync(ct);
        var people = await db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId)
            .Select(x => new { x.Id, x.MondayIdentityId, x.VrMaisIdentityId }).ToDictionaryAsync(x => x.Id, ct);
        var dates = records.ToLookup(x => x.ExternalIdentityId, x => x.WorkDate);
        var panel = new HoursPanelResponse(from, to, now, HoursPercentage.Limit, PersonalOverviewProjection.Periods(now), report.People.Select(person =>
        {
            var identities = people[person.Id];
            var recorded = dates[identities.MondayIdentityId].Concat(dates[identities.VrMaisIdentityId]).ToHashSet();
            var included = person.Days.Where(day => HoursPercentage.Includes(day, recorded)).ToArray();
            return new HoursPanelPerson(person.Id, person.Name, HoursTotals.Sum(included),
                HoursPercentage.Calculate(person.Days, recorded), person.Days.Select(day =>
                    new HoursPanelDay(day.Day, HoursTotals.Sum(included.Where(x => x.Day == day.Day)),
                        HoursPercentage.Calculate([day], recorded))).ToArray());
        }).ToArray());
        return new(panel, report);
    }
}
