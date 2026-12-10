using CepApi.Api.Services;
using CepApi.Application;
using CepApi.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CepApi.Api.Controllers;

[Route("api/v1/me/time-control/days")]
[Authorize(Roles = nameof(UserRole.User))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PersonalTimeDaysController(LimitsPanelService panel, IClock clock) : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType<PersonalTimeDaysResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PersonalTimeDaysResponse>> Get([FromQuery] DateOnly? from = null,
        [FromQuery] DateOnly? to = null, CancellationToken cancellationToken = default)
    {
        if (CurrentOrganizationId is not { } organizationId)
            return ApiProblem(403, "Organização necessária.", "forbidden");
        var now = clock.UtcNow;
        var today = TimeAnalysisEngine.LocalDate(now);
        var start = from ?? today;
        var end = to ?? today;
        if (start > end || end > today || end.DayNumber - start.DayNumber + 1 > 31)
            return ApiProblem(400, "Use até 31 dias, até hoje.", "invalid_personal_period");
        var result = await panel.ReadPersonalDaysAsync(organizationId, CurrentUserId,
            start, end, now, cancellationToken);
        return result is null ? ApiProblem(403, "Colaborador ativo não encontrado.", "workforce_person_inactive") : Ok(result);
    }
}
