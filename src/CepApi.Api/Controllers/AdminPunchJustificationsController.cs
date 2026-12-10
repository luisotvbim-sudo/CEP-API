using CepApi.Api.Authorization;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Controllers;

[Route("api/v1/organization/time-control/punch-justifications")]
[Authorize(Roles = $"{nameof(UserRole.OrganizationAdmin)},{nameof(UserRole.SystemAdmin)}")]
[OrganizationScope]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminPunchJustificationsController(AppDbContext db, IClock clock) : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PunchJustificationResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PunchJustificationResponse>>> List(
        [FromQuery] Guid personId, [FromQuery] DateOnly from, [FromQuery] DateOnly to,
        [FromQuery] string? state = null, [FromQuery] Guid? organizationId = null,
        CancellationToken ct = default)
    {
        if (personId == default || from == default || to == default || from > to ||
            to > TimeAnalysisEngine.LocalDate(clock.UtcNow) || to.DayNumber - from.DayNumber + 1 > 366)
            return ApiProblem(400, "Pessoa e período de até 366 dias são necessários.", "invalid_justification_period");
        if (state is not (null or "pendente" or "ajustada" or "nao_ajustada"))
            return ApiProblem(400, "Estado inválido.", "invalid_justification_state");
        if (!await db.WorkforcePeople.AsNoTracking().AnyAsync(x => x.Id == personId &&
                x.OrganizationId == ScopedOrganizationId && x.IsActive, ct))
            return ApiProblem(404, "Pessoa não encontrada.", "person_not_found");
        var query = db.PunchJustifications.AsNoTracking().Where(x => x.OrganizationId == ScopedOrganizationId &&
            x.WorkforcePersonId == personId && x.Date >= from && x.Date <= to &&
            x.Date.DayOfWeek != DayOfWeek.Saturday && x.Date.DayOfWeek != DayOfWeek.Sunday &&
            !db.Set<TimeControlHoliday>().Any(h => h.Date == x.Date && h.CountsAsHoliday));
        if (state is { } filter)
        {
            var value = filter switch
            {
                "pendente" => PunchJustificationState.Pendente,
                "ajustada" => PunchJustificationState.Ajustada,
                _ => PunchJustificationState.NaoAjustada
            };
            query = query.Where(x => x.State == value);
        }
        var items = await query.OrderByDescending(x => x.Date).ThenByDescending(x => x.Time).ToArrayAsync(ct);
        return Ok(items.Select(PunchJustificationsController.ToResponse).ToArray());
    }
}
