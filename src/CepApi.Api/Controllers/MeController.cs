using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Identity;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Controllers;

[Route("api/v1/me")]
[Authorize]
public sealed class MeController(AppDbContext db, UserManager<ApplicationUser> userManager, IClock clock, IAuditService audit) : ApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<UserResponse>> Get(CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking().Include(x => x.ProductAccesses)
            .SingleAsync(x => x.Id == CurrentUserId, cancellationToken);
        var person = await db.WorkforcePeople.AsNoTracking().Where(x => x.UserId == CurrentUserId)
            .Select(x => new { x.EmploymentType, x.IsActive }).SingleOrDefaultAsync(cancellationToken);
        return Ok(user.ToUserResponse() with
        {
            EmploymentType = person?.EmploymentType,
            WorkforceIsActive = person?.IsActive
        });
    }

    [HttpPatch]
    public async Task<ActionResult<UserResponse>> UpdateProfile(UpdateProfileRequest request, CancellationToken cancellationToken)
    {
        var user = await db.Users.Include(x => x.ProductAccesses)
            .SingleAsync(x => x.Id == CurrentUserId, cancellationToken);
        if (string.IsNullOrWhiteSpace(request.DisplayName))
            return ApiProblem(StatusCodes.Status400BadRequest, "Display name cannot be empty.", "invalid_display_name");

        user.DisplayName = request.DisplayName.Trim();
        user.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync("user.profile_updated", user.OrganizationId, user.Id, user.Id,
            ipAddress: IpAddress, cancellationToken: cancellationToken);
        return Ok(user.ToUserResponse());
    }

    [HttpPut("password")]
    [EnableRateLimiting("account")]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.BeginForUserAsync(CurrentUserId, cancellationToken);
        var user = await userManager.FindByIdAsync(CurrentUserId.ToString());
        if (user is null) return ApiProblem(StatusCodes.Status404NotFound, "User not found.", "user_not_found");

        var result = await userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
            return IdentityProblem(result, "newPassword", "password_change_failed");

        await db.RevokeUserSessionsAsync(user.Id, clock.UtcNow, "password_changed", cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await db.InvalidateResetCodesAsync(user.Id, clock.UtcNow, cancellationToken);
        await audit.WriteAsync("auth.password_changed", user.OrganizationId, user.Id, user.Id, ipAddress: IpAddress, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("sessions")]
    public async Task<ActionResult<IReadOnlyCollection<SessionResponse>>> Sessions(CancellationToken cancellationToken)
    {
        var sessions = await db.RefreshSessions.AsNoTracking()
            .Where(x => x.UserId == CurrentUserId && x.RevokedAt == null && x.ExpiresAt > clock.UtcNow)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new SessionResponse(x.Id, x.ClientType, x.ClientVersion, x.InstallationId, x.IpAddress,
                x.CreatedAt, x.ExpiresAt, x.LastUsedAt)).ToListAsync(cancellationToken);
        return Ok(sessions);
    }

    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> RevokeSession(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.BeginForUserAsync(CurrentUserId, cancellationToken);
        var session = await db.RefreshSessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sessionId && x.UserId == CurrentUserId, cancellationToken);
        if (session is null) return ApiProblem(StatusCodes.Status404NotFound, "Session not found.", "session_not_found");
        if (await db.RevokeFamilyAsync(CurrentUserId, session.FamilyId, clock.UtcNow, "user_revoked", cancellationToken) > 0)
        {
            await audit.WriteAsync("session.revoked", CurrentOrganizationId, CurrentUserId, CurrentUserId,
                new { sessionId }, IpAddress, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

}
