using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using CepApi.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CepApi.Api.Controllers;

[Route("api/v1/me/time-control/refresh")]
[Authorize(Roles = nameof(UserRole.User))]
public sealed class PersonalTimeRefreshController(AppDbContext db, IClock clock,
    IWorkforceDirectorySyncService sync, IOptions<WorkforceIntegrationOptions> options) : ApiControllerBase
{
    [HttpPost]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<WorkforceSyncResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<WorkforceSyncResponse>> Refresh(CancellationToken cancellationToken)
    {
        if (CurrentOrganizationId is not { } organizationId)
            return ApiProblem(403, "Uma organização é necessária.", "forbidden");
        var personExists = await db.WorkforcePeople.AsNoTracking().AnyAsync(x =>
            x.OrganizationId == organizationId && x.UserId == CurrentUserId && x.IsActive &&
            db.Users.Any(u => u.Id == x.UserId && u.Status == UserStatus.Active), cancellationToken);
        if (!personExists)
            return ApiProblem(403, "Não há colaborador ativo associado a esta conta.", "workforce_person_inactive");
        var cooldown = TimeSpan.FromSeconds(Math.Clamp(options.Value.PersonalRefreshCooldownSeconds, 1, 3600));
        var latest = await db.WorkforceSyncBatches.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.RequestedByUserId == CurrentUserId)
            .OrderByDescending(x => x.StartedAt).Select(x => (DateTimeOffset?)x.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (latest is { } started && clock.UtcNow - started < cooldown)
        {
            Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling((cooldown - (clock.UtcNow - started)).TotalSeconds)).ToString();
            return ApiProblem(429, "Aguarde antes de atualizar novamente.", "personal_refresh_rate_limited");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.PersonalRefreshTimeoutSeconds, 1, 600)));
        try
        {
            // The synchronization service always includes the previous business day as well.
            var batch = await sync.SynchronizeAsync(organizationId, CurrentUserId, false,
                [CurrentUserId], deadline.Token, days: 1);
            return Ok(WorkforceDirectoryController.ToResponse(batch));
        }
        catch (ExternalDirectoryException error) when (error.Code == "sync_already_running")
        {
            Response.Headers.RetryAfter = "5";
            return ApiProblem(429, "Uma atualização já está em andamento.", "sync_already_running");
        }
        catch (ExternalDirectoryException error) when (error.Code == "sync_scope_empty")
        {
            return ApiProblem(409, "A associação Monday não está disponível.", error.Code);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiProblem(503, "A atualização excedeu o tempo limite.", "personal_refresh_timeout");
        }
    }
}
