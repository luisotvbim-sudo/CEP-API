using System.Data;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Services;

public sealed class HoursSummaryService(AppDbContext db)
{
    public async Task<HoursSummaryResponse> ReadAsync(Guid organizationId, DateOnly from, DateOnly to,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var tolerance = await db.Set<TimeControlSettings>().Select(x => x.ToleranceMinutes).SingleAsync(cancellationToken);
        var people = await db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId)
            .OrderBy(x => x.DisplayName).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.DisplayName, x.MondayIdentityId, x.VrMaisIdentityId })
            .ToListAsync(cancellationToken);
        var identityIds = people.SelectMany(x => new[] { x.MondayIdentityId, x.VrMaisIdentityId }).ToArray();
        var personIds = people.Select(x => x.Id).ToArray();
        var coverage = await db.WorkforceSyncPersonCoverages.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && personIds.Contains(x.WorkforcePersonId) &&
                x.CoverageFrom <= from && x.CoverageTo >= to).ToListAsync(cancellationToken);
        var records = await db.WorkforceTimeRecords.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.WorkDate >= from && x.WorkDate <= to &&
                !x.IsRemoved && identityIds.Contains(x.ExternalIdentityId))
            .ToListAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var byIdentity = records.ToLookup(x => x.ExternalIdentityId);
        var summaries = people.Select(person =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, tolerance,
                byIdentity[person.MondayIdentityId].Concat(byIdentity[person.VrMaisIdentityId]));
            var mondayAt = coverage.Where(x => x.WorkforcePersonId == person.Id && x.Source == ExternalWorkforceSource.Monday)
                .Select(x => (DateTimeOffset?)x.CompletedAt).Max();
            var vrAt = coverage.Where(x => x.WorkforcePersonId == person.Id && x.Source == ExternalWorkforceSource.VrMais)
                .Select(x => (DateTimeOffset?)x.CompletedAt).Max();
            var updatedAt = person.VrMaisIdentityId == Guid.Empty ? mondayAt :
                mondayAt is null || vrAt is null ? null : mondayAt < vrAt ? mondayAt : vrAt;
            return new HoursPersonResponse(person.Id, person.DisplayName, HoursTotals.Sum(days), days, updatedAt);
        }).ToArray();
        return new HoursSummaryResponse(from, to, now, tolerance,
            HoursTotals.Sum(summaries.SelectMany(x => x.Days)), summaries);
    }
}
