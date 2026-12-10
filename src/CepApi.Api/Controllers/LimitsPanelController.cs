using CepApi.Api.Authorization;
using CepApi.Api.Services;
using CepApi.Application;
using CepApi.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CepApi.Api.Controllers;

[Route("api/v1/organization/time-control/limits-panel")]
[Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
[OrganizationScope]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class LimitsPanelController(LimitsPanelService panel, IClock clock) : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType<LimitsPanelResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<LimitsPanelResponse>> Get([FromQuery] string? type,
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] string? sort,
        [FromQuery] string? dir, [FromQuery] Guid? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        if (ValidatePeriod(from, to, now) is { } invalid) return invalid;
        if (type is not ("clt" or "pj")) return ApiProblem(400, "Choose clt or pj.", "invalid_employment_type");
        if (dir is not (null or "asc" or "desc")) return ApiProblem(400, "Choose asc or desc.", "invalid_sort_direction");
        if (!ValidSort(sort)) return ApiProblem(400, "Choose a panel column.", "invalid_sort_column");
        return Ok(await panel.ReadAsync(ScopedOrganizationId, type == "clt" ? EmploymentType.Clt : EmploymentType.Pj,
            from, to, now, sort, dir is null or "desc", cancellationToken));
    }

    [HttpGet("{personId:guid}/days")]
    [ProducesResponseType<LimitsPanelDaysResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<LimitsPanelDaysResponse>> Days(Guid personId,
        [FromQuery] DateOnly from, [FromQuery] DateOnly to,
        [FromQuery] Guid? organizationId = null, CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        if (ValidatePeriod(from, to, now) is { } invalid) return invalid;
        var result = await panel.ReadDaysAsync(ScopedOrganizationId, personId, from, to, now, cancellationToken);
        return result is null ? ApiProblem(404, "Person not found.", "person_not_found") : Ok(result);
    }

    private ObjectResult? ValidatePeriod(DateOnly from, DateOnly to, DateTimeOffset now)
    {
        if (from == default || to == default || to < from || to > TimeAnalysisEngine.LocalDate(now))
            return ApiProblem(400, "Use an ordered period ending today or earlier.", "invalid_panel_period");
        if (to.DayNumber - from.DayNumber + 1 > 366)
            return ApiProblem(400, "The period cannot exceed 366 days.", "panel_period_too_large");
        return null;
    }

    private static bool ValidSort(string? sort) => sort is null or "name" or "mondaySeconds" or
        "vrSeconds" or "metaSeconds" or "deltaSeconds" or "saldoPercentual" or
        "divergenciaPercentual" or "acimaSaldo" or "acimaDivergencia" or
        "diasForaDoLimite" or "diasContados" or "folgas" or
        "semPonto" or "diasMortos" or "parciais" or "semanasForaDoLimite";
}
