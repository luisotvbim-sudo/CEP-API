using CepApi.Application;
using CepApi.Api.Authorization;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Controllers;

[Route("api/v1/organization/time-control/history")]
[Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)},{nameof(UserRole.User)}")]
[OrganizationScope]
public sealed class WorkforceHistoryController(
    AppDbContext db,
    IClock clock,
    IAuditService audit,
    TimeControlAccessService accessService) : ApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<WorkforceAdminHistoryResponse>> Get(
        [FromQuery] DateOnly from,
        [FromQuery] DateOnly to,
        [FromQuery] Guid? workforcePersonId,
        [FromQuery] ExternalWorkforceSource? source,
        [FromQuery] string? search,
        [FromQuery] Guid? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        if (from == default || to == default || to < from)
            return ApiProblem(StatusCodes.Status400BadRequest, "The history period is invalid.", "invalid_history_period");
        if (to.DayNumber - from.DayNumber + 1 > WorkforceHistoryPolicy.RetentionDays)
            return ApiProblem(StatusCodes.Status400BadRequest,
                $"The history period cannot exceed {WorkforceHistoryPolicy.RetentionDays} days.", "history_period_too_large");

        var scopedOrganizationId = ScopedOrganizationId;
        var access = await accessService.ResolveAsync(
            scopedOrganizationId, CurrentUserId, CurrentRole, cancellationToken);
        var query = db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == scopedOrganizationId && x.IsActive);
        if (!access.HasFullAccess)
        {
            var visibleUserIds = access.VisibleUserIds.Append(CurrentUserId).Distinct().ToArray();
            query = query.Where(x => x.UserId != null && visibleUserIds.Contains(x.UserId.Value));
        }
        if (workforcePersonId is not null) query = query.Where(x => x.Id == workforcePersonId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var value = search.Trim().ToLower();
            query = query.Where(x => x.DisplayName.ToLower().Contains(value) || x.Email.ToLower().Contains(value));
        }
        var people = await query.OrderBy(x => x.DisplayName).Take(200).ToListAsync(cancellationToken);
        var personIds = people.Select(x => x.Id).ToArray();
        var coverage = await db.WorkforceSyncPersonCoverages.AsNoTracking()
            .Where(x => x.OrganizationId == scopedOrganizationId && personIds.Contains(x.WorkforcePersonId) &&
                x.CoverageFrom <= to && x.CoverageTo >= from)
            .ToListAsync(cancellationToken);
        var identityIds = people.SelectMany(x => new Guid?[] { x.MondayIdentityId, x.VrMaisIdentityId })
            .OfType<Guid>().ToArray();
        var recordsQuery = db.WorkforceTimeRecords.AsNoTracking().Where(x => x.OrganizationId == scopedOrganizationId &&
            identityIds.Contains(x.ExternalIdentityId) && x.WorkDate >= from && x.WorkDate <= to && !x.IsRemoved);
        var records = await recordsQuery.OrderBy(x => x.WorkDate).ThenBy(x => x.Source).ThenBy(x => x.StartedAt)
            .ToListAsync(cancellationToken);
        var recordsByIdentity = records.GroupBy(x => x.ExternalIdentityId).ToDictionary(x => x.Key, x => x.ToArray());

        var now = clock.UtcNow;
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var holidays = await db.Set<TimeControlHoliday>().AsNoTracking().Where(x => x.Date >= from && x.Date <= to)
            .Select(x => new TimeHoliday(x.Date, x.Name, x.Type, x.CountsAsHoliday)).ToListAsync(cancellationToken);
        var response = new WorkforceAdminHistoryResponse(from, to, now, people.Select(person =>
        {
            var allRecords = recordsByIdentity.GetValueOrDefault(person.MondayIdentityId, [])
                .Concat(person.VrMaisIdentityId is { } vrId ? recordsByIdentity.GetValueOrDefault(vrId, []) : [])
                .OrderBy(x => x.WorkDate).ThenBy(x => x.Source).ThenBy(x => x.StartedAt)
                .ToArray();
            var personRecords = allRecords.Where(x => x.WorkDate.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                .Where(x => !holidays.Any(h => h.Date == x.WorkDate && h.CountsAsHoliday))
                .Where(x => source is null || x.Source == source).Select(ToResponse).ToArray();
            var days = TimeAnalysisEngine.SummarizeImportedDays(from, to,
                now, settings.ToleranceMinutes, allRecords, EmploymentTypeResolver.Resolve(person), holidays, settings.Rules(),
                vrCovered: day => coverage.Any(x => x.WorkforcePersonId == person.Id &&
                    x.Source == ExternalWorkforceSource.VrMais && x.CoverageFrom <= day && x.CoverageTo >= day));
            var completeCoverage = coverage.Where(x => x.CoverageFrom <= from && x.CoverageTo >= to);
            var mondayAt = completeCoverage.Where(x => x.WorkforcePersonId == person.Id && x.Source == ExternalWorkforceSource.Monday)
                .Select(x => (DateTimeOffset?)x.CompletedAt).Max();
            var vrAt = completeCoverage.Where(x => x.WorkforcePersonId == person.Id && x.Source == ExternalWorkforceSource.VrMais)
                .Select(x => (DateTimeOffset?)x.CompletedAt).Max();
            var updatedAt = person.EmploymentType == EmploymentType.Pj ? mondayAt :
                mondayAt is null || vrAt is null ? null : mondayAt < vrAt ? mondayAt : vrAt;
            return new WorkforcePersonHistoryResponse(person.Id, person.UserId, person.DisplayName, person.Email,
                personRecords, days, updatedAt);
        }).ToArray());

        await audit.WriteAsync("time_control.history_viewed", scopedOrganizationId, CurrentUserId,
            details: new { from, to, workforcePersonId, source = source?.ToString(), searchApplied = !string.IsNullOrWhiteSpace(search), people = people.Count },
            ipAddress: IpAddress, cancellationToken: cancellationToken);
        return Ok(response);
    }

    private static WorkforceTimeRecordResponse ToResponse(WorkforceTimeRecord record)
        => new(record.Id, record.Source, record.ExternalKey, record.WorkDate, record.StartedAt, record.EndedAt,
            record.DurationSeconds, record.State, record.Title, record.Url, record.DetailsJson, record.LastSyncedAt);
}
