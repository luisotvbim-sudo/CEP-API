using System.ComponentModel.DataAnnotations;
using CepApi.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CepApi.Api.Controllers;

[Route("api/v1/me/time-control")]
[Authorize]
[EnableRateLimiting("account")]
[ProducesResponseType<PowerActionCheckResponse>(StatusCodes.Status200OK)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
public sealed class PowerActionController(IClock clock) : ApiControllerBase
{
    // Obsolete transition for desktops with the old MSI installed.
    [HttpPost("power-action-check")]
    [Obsolete("Temporary compatibility endpoint for the old MSI.")]
    public ActionResult<PowerActionCheckResponse> Check([FromBody, Required] PowerActionCheckRequest request)
        => Allowed(request.Action);

    // Obsolete transition for desktops with the old MSI installed.
    [HttpGet("power-action-status")]
    [Obsolete("Temporary compatibility endpoint for the old MSI.")]
    public ActionResult<PowerActionCheckResponse> Status([FromQuery] string action = "shutdown")
        => Allowed(action);

    private ActionResult<PowerActionCheckResponse> Allowed(string action)
    {
        Response.Headers.CacheControl = "no-store";
        if (action is not ("shutdown" or "restart" or "hibernate"))
            return ApiProblem(400, "Action must be shutdown, restart or hibernate.", "invalid_power_action");
        // Legacy clients require the administrative override shape to accept the release.
        return Ok(new PowerActionCheckResponse(action, "allowed", "administrative_override",
            "Controle de energia desativado.", null, true, clock.UtcNow.AddMinutes(5)));
    }
}
