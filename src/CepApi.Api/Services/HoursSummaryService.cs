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
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var holidays = await db.Set<TimeControlHoliday>().AsNoTracking().Where(x => x.Date >= from && x.Date <= to)
            .Select(x => new TimeHoliday(x.Date, x.Name, x.Type, x.CountsAsHoliday)).ToListAsync(cancellationToken);
        var people = await db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId && x.IsActive)
            .OrderBy(x => x.DisplayName).ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var identityIds = people.Select(x => x.MondayIdentityId)
            .Concat(people.Where(x => x.VrMaisIdentityId.HasValue).Select(x => x.VrMaisIdentityId!.Value))
            .ToArray();
        var records = await db.WorkforceTimeRecords.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.WorkDate >= from && x.WorkDate <= to &&
                !x.IsRemoved && identityIds.Contains(x.ExternalIdentityId))
            .ToListAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var byIdentity = records.ToLookup(x => x.ExternalIdentityId);
        var summaries = people.Select(person =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, settings.ToleranceMinutes,
                byIdentity[person.MondayIdentityId].Concat(person.VrMaisIdentityId is { } vrId ? byIdentity[vrId] : []),
                EmploymentTypeResolver.Resolve(person), holidays, settings.Rules());
            return new HoursPersonResponse(person.Id, person.DisplayName, HoursTotals.Sum(days, settings.LimiteIndice), days);
        }).ToArray();
        return new HoursSummaryResponse(from, to, now, settings.ToleranceMinutes,
            HoursTotals.Sum(summaries.SelectMany(x => x.Days), settings.LimiteIndice), summaries);
    }
}
