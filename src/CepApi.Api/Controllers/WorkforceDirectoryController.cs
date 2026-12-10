using CepApi.Application;
using CepApi.Api.Authorization;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Controllers;

[Route("api/v1/organization/time-control")]
[Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)},{nameof(UserRole.User)}")]
[OrganizationScope]
public sealed class WorkforceDirectoryController(
    AppDbContext db,
    IWorkforceDirectorySyncService syncService,
    IAuditService audit) : ApiControllerBase
{
    [HttpGet("external-identities")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public async Task<ActionResult<PagedResponse<ExternalWorkforceIdentityResponse>>> ListExternalIdentities(
        [FromQuery] ExternalWorkforceSource? source,
        [FromQuery] bool activeOnly = true,
        [FromQuery] bool? mapped = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] Guid? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        (page, pageSize) = NormalizePage(page, pageSize, 200);
        var query = db.ExternalWorkforceIdentities.AsNoTracking()
            .Where(x => x.OrganizationId == scopedOrganizationId);
        if (source is not null) query = query.Where(x => x.Source == source);
        if (activeOnly) query = query.Where(x => x.IsActive);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var value = search.Trim().ToLower();
            query = query.Where(x => x.DisplayName.ToLower().Contains(value) ||
                x.Email != null && x.Email.ToLower().Contains(value) || x.ExternalId.ToLower().Contains(value));
        }
        if (mapped is not null)
        {
            query = mapped.Value
                ? query.Where(identity => db.WorkforcePeople.Any(person =>
                    person.IsActive && (person.MondayIdentityId == identity.Id || person.VrMaisIdentityId == identity.Id)))
                : query.Where(identity => !db.WorkforcePeople.Any(person =>
                    person.IsActive && (person.MondayIdentityId == identity.Id || person.VrMaisIdentityId == identity.Id)));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderBy(x => x.Source).ThenBy(x => x.DisplayName).ThenBy(x => x.Id)
            .Page(page, pageSize)
            .Select(identity => new ExternalWorkforceIdentityResponse(
                identity.Id,
                identity.Source,
                identity.ExternalId,
                identity.DisplayName,
                identity.Email,
                identity.IsActive,
                identity.LastSeenAt,
                db.WorkforcePeople.Where(person => person.IsActive && (person.MondayIdentityId == identity.Id ||
                    person.VrMaisIdentityId == identity.Id)).Select(person => (Guid?)person.Id).SingleOrDefault()))
            .ToListAsync(cancellationToken);
        return Ok(new PagedResponse<ExternalWorkforceIdentityResponse>(items, page, pageSize, total));
    }

    [HttpPost("synchronizations")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public async Task<ActionResult<WorkforceSyncResponse>> Synchronize(
        [FromQuery] bool full = false,
        [FromQuery] Guid? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        try
        {
            var batch = await syncService.SynchronizeAsync(
                scopedOrganizationId, CurrentUserId, full, null, cancellationToken);
            await audit.WriteAsync("time_control.directory_synchronized", scopedOrganizationId, CurrentUserId,
                details: new
                {
                    batch.Id,
                    status = batch.Status.ToString(),
                    full,
                    sources = batch.Sources.Select(x => new { source = x.Source.ToString(), status = x.Status.ToString() })
                }, ipAddress: IpAddress, cancellationToken: cancellationToken);
            return Ok(ToResponse(batch));
        }
        catch (ExternalDirectoryException exception) when (exception.Code is "sync_already_running" or "sync_scope_empty")
        {
            return ApiProblem(StatusCodes.Status409Conflict, exception.Message, exception.Code);
        }
    }

    [HttpGet("synchronizations/latest")]
    public async Task<ActionResult<WorkforceSyncResponse>> LatestSynchronization(
        [FromQuery] Guid? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        var query = db.WorkforceSyncBatches.AsNoTracking().Include(x => x.Sources)
            .Where(x => x.OrganizationId == scopedOrganizationId);
        if (CurrentRole == UserRole.User)
            query = query.Where(x => x.RequestedByUserId == CurrentUserId);
        var batch = await query
            .OrderByDescending(x => x.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return batch is null
            ? ApiProblem(StatusCodes.Status404NotFound, "No workforce synchronization has been requested.", "sync_not_found")
            : Ok(ToResponse(batch));
    }

    [HttpGet("sources-status")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public async Task<ActionResult<IReadOnlyCollection<WorkforceSourceStatusResponse>>> SourcesStatus(
        [FromQuery] Guid? organizationId = null, CancellationToken cancellationToken = default)
    {
        var runs = await db.WorkforceSyncSourceRuns.AsNoTracking()
            .Where(x => x.OrganizationId == ScopedOrganizationId)
            .OrderByDescending(x => x.StartedAt).ToListAsync(cancellationToken);
        return Ok(Enum.GetValues<ExternalWorkforceSource>().Select(source =>
        {
            var own = runs.Where(x => x.Source == source).ToArray();
            var latest = own.FirstOrDefault();
            var success = own.FirstOrDefault(x => x.Status == WorkforceSyncStatus.Succeeded);
            var graphqlCode = latest?.ErrorCode?.StartsWith("monday_query_failed:", StringComparison.Ordinal) == true
                ? latest.ErrorCode.Split(':', 2)[1] : null;
            return new WorkforceSourceStatusResponse(source, success?.CompletedAt, latest?.StartedAt,
                latest?.Status, latest?.ErrorCode, latest is null ? null : ReadableError(latest), graphqlCode);
        }).ToArray());
    }

    private static string? ReadableError(WorkforceSyncSourceRun run)
    {
        if (run.ErrorCode is null) return null;
        if (run.ErrorCode.StartsWith("monday_query_failed", StringComparison.Ordinal))
            return run.ErrorMessage;
        return run.ErrorCode switch
        {
            "monday_not_configured" => "A integração Monday não está configurada.",
            "vrmais_not_configured" => "A integração VR Mais não está configurada.",
            "source_sync_timeout" => "A fonte excedeu o tempo limite de consulta.",
            "sync_cancelled" or "sync_interrupted" => "A sincronização foi interrompida; tente novamente.",
            "time_snapshot_unknown_identity" => "A fonte retornou uma pessoa sem associação válida.",
            _ => "A sincronização da fonte falhou. Verifique a configuração e tente novamente."
        };
    }

    [HttpGet("synchronizations/{batchId:guid}")]
    public async Task<ActionResult<WorkforceSyncResponse>> GetSynchronization(
        Guid batchId,
        [FromQuery] Guid? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        var query = db.WorkforceSyncBatches.AsNoTracking().Include(x => x.Sources)
            .Where(x => x.Id == batchId && x.OrganizationId == scopedOrganizationId);
        if (CurrentRole == UserRole.User)
            query = query.Where(x => x.RequestedByUserId == CurrentUserId);
        var batch = await query.SingleOrDefaultAsync(cancellationToken);
        return batch is null
            ? ApiProblem(StatusCodes.Status404NotFound, "Workforce synchronization not found.", "sync_not_found")
            : Ok(ToResponse(batch));
    }

    internal static WorkforceSyncResponse ToResponse(WorkforceSyncBatch batch)
        => new(batch.Id, batch.Status, batch.StartedAt, batch.CompletedAt,
            batch.Sources.OrderBy(x => x.Source).Select(x => new WorkforceSyncSourceResponse(
                x.Source, x.Status, x.ReceivedCount, x.CreatedCount, x.UpdatedCount, x.DeactivatedCount,
                x.TimeRecordReceivedCount, x.TimeRecordCreatedCount, x.TimeRecordUpdatedCount,
                x.TimeRecordRemovedCount, x.CompleteSnapshot, x.CoverageFrom, x.CoverageTo,
                x.ErrorCode, x.ErrorMessage, x.StartedAt, x.CompletedAt)).ToArray());
}
