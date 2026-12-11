using CepApi.Application;
using CepApi.Api.Authorization;
using CepApi.Domain;
using CepApi.Api.Services;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Controllers;

[Route("api/v1/organization/time-control/people")]
[Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)},{nameof(UserRole.User)}")]
[OrganizationScope]
public sealed class WorkforcePeopleController(
    AppDbContext db,
    InvitationService invitations,
    IClock clock,
    IAuditService audit,
    TimeControlAccessService accessService) : ApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PagedResponse<WorkforcePersonResponse>>> List(
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] bool includeRemoved = false,
        [FromQuery] Guid? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        var access = await accessService.ResolveAsync(
            scopedOrganizationId, CurrentUserId, CurrentRole, cancellationToken);
        (page, pageSize) = NormalizePage(page, pageSize, 200);
        var query = db.WorkforcePeople.AsNoTracking()
            .Include(x => x.MondayIdentity).Include(x => x.VrMaisIdentity)
            .Where(x => x.OrganizationId == scopedOrganizationId && (x.IsActive ||
                includeRemoved && access.HasFullAccess));
        if (!access.HasFullAccess)
        {
            var visibleUserIds = access.VisibleUserIds.Append(CurrentUserId).Distinct().ToArray();
            query = query.Where(x => x.UserId != null && visibleUserIds.Contains(x.UserId.Value));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var value = search.Trim().ToLower();
            query = query.Where(x => x.DisplayName.ToLower().Contains(value) || x.Email.ToLower().Contains(value));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var people = await query.OrderBy(x => x.DisplayName).ThenBy(x => x.Id).Page(page, pageSize)
            .ToListAsync(cancellationToken);
        var personIds = people.Select(x => x.Id).ToArray();
        var invitations = await db.Invitations.AsNoTracking().Where(x => x.OrganizationId == scopedOrganizationId && x.WorkforcePersonId != null &&
                personIds.Contains(x.WorkforcePersonId.Value))
            .GroupBy(x => x.WorkforcePersonId).Select(group => group.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).First()).ToListAsync(cancellationToken);
        var latestInvitations = invitations.ToDictionary(x => x.WorkforcePersonId!.Value);

        return Ok(new PagedResponse<WorkforcePersonResponse>(people.Select(person =>
            ToResponse(person, latestInvitations.GetValueOrDefault(person.Id))).ToArray(), page, pageSize, total));
    }

    [HttpPost("invitations")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public async Task<ActionResult<InviteWorkforcePersonResponse>> Invite(
        InviteWorkforcePersonRequest request,
        [FromQuery] Guid? organizationId,
        CancellationToken cancellationToken)
    {
        if (request.EmploymentType is not { } employmentType || !Enum.IsDefined(employmentType))
            return ApiProblem(400, "Employment type is required.", "invalid_employment_type");
        if (request.MondayIdentityId == Guid.Empty ||
            (employmentType == EmploymentType.Clt && (!request.VrMaisIdentityId.HasValue || request.VrMaisIdentityId == Guid.Empty)))
            return ApiProblem(400, "Required external identities are missing.", "external_identities_required");
        if (employmentType == EmploymentType.Pj && request.VrMaisIdentityId is not null)
            return ApiProblem(400, "PJ cannot have a VR identity.", "pj_vr_forbidden");
        if (string.IsNullOrWhiteSpace(request.DisplayName))
            return ApiProblem(StatusCodes.Status400BadRequest, "Display name cannot be empty.", "invalid_display_name");
        await invitations.EnsureAllowedEmailAsync(request.Email, cancellationToken);

        var scopedOrganizationId = ScopedOrganizationId;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.LockOrganizationAsync(scopedOrganizationId, cancellationToken);
        var normalizedEmail = request.Email.Trim().ToUpperInvariant();
        var removed = await db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == scopedOrganizationId &&
                !x.IsActive && x.Email.ToUpper() == normalizedEmail)
            .OrderByDescending(x => x.UpdatedAt).FirstOrDefaultAsync(cancellationToken);
        if (removed is not null)
        {
            var problem = ApiProblems.Create(HttpContext, 409,
                "Esta pessoa foi removida. Reative o cadastro existente.", "pessoa_removida");
            problem.Extensions["personId"] = removed.Id;
            return Conflict(problem);
        }
        var organization = await db.Organizations.SingleAsync(x => x.Id == scopedOrganizationId, cancellationToken);
        if (organization.Status != OrganizationStatus.Active)
            return ApiProblem(StatusCodes.Status403Forbidden, "Organization is not active.", "organization_inactive");

        var identities = await db.ExternalWorkforceIdentities.Where(x => x.OrganizationId == scopedOrganizationId &&
                (x.Id == request.MondayIdentityId || x.Id == request.VrMaisIdentityId))
            .ToListAsync(cancellationToken);
        var monday = identities.SingleOrDefault(x => x.Id == request.MondayIdentityId &&
            x.Source == ExternalWorkforceSource.Monday);
        var vrMais = identities.SingleOrDefault(x => x.Id == request.VrMaisIdentityId &&
            x.Source == ExternalWorkforceSource.VrMais);
        if (monday is null || employmentType == EmploymentType.Clt && vrMais is null)
            return ApiProblem(StatusCodes.Status404NotFound, "An external identity was not found in this organization.", "external_identity_not_found");
        if (!monday.IsActive || vrMais is { IsActive: false })
            return ApiProblem(StatusCodes.Status409Conflict, "Inactive external identities cannot be invited.", "external_identity_inactive");
        if (await db.WorkforcePeople.AnyAsync(x => x.IsActive && (x.MondayIdentityId == monday.Id ||
            vrMais != null && x.VrMaisIdentityId == vrMais.Id), cancellationToken))
            return ApiProblem(StatusCodes.Status409Conflict, "An external identity is already associated.", "external_identity_already_mapped");

        normalizedEmail = await invitations.ReserveEmailAsync(request.Email, cancellationToken);

        var now = clock.UtcNow;
        var person = new WorkforcePerson
        {
            OrganizationId = scopedOrganizationId,
            DisplayName = request.DisplayName.Trim(),
            Email = normalizedEmail,
            EmploymentType = employmentType,
            MondayIdentityId = monday.Id,
            VrMaisIdentityId = vrMais?.Id,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedByUserId = CurrentUserId
        };
        db.WorkforcePeople.Add(person);
        var invitation = invitations.Create(organization, request.Email, normalizedEmail, UserRole.User,
            [], CurrentUserId, person.Id);
        await audit.WriteAsync("time_control.workforce_person_invited", scopedOrganizationId, CurrentUserId,
            details: new
            {
                workforcePersonId = person.Id,
                invitationId = invitation.Id,
                mondayIdentityId = monday.Id,
                vrMaisIdentityId = vrMais?.Id,
                person.Email
            }, ipAddress: IpAddress, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var invitationResponse = invitation.ToInvitationResponse();
        return CreatedAtAction(nameof(List), new { organizationId = scopedOrganizationId }, new InviteWorkforcePersonResponse(
            ToResponse(person, invitation, monday, vrMais), invitationResponse));
    }

    [HttpPost("{personId:guid}/reactivate")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    [ProducesResponseType<WorkforcePersonResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<WorkforcePersonResponse>> Reactivate(Guid personId,
        [FromQuery] Guid? organizationId, CancellationToken cancellationToken)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.LockOrganizationAsync(scopedOrganizationId, cancellationToken);
        var person = await db.WorkforcePeople.Include(x => x.MondayIdentity).Include(x => x.VrMaisIdentity)
            .SingleOrDefaultAsync(x => x.Id == personId && x.OrganizationId == scopedOrganizationId, cancellationToken);
        if (person is null) return ApiProblem(404, "Person not found.", "workforce_person_not_found");
        if (!await db.Organizations.AnyAsync(x => x.Id == scopedOrganizationId && x.Status == OrganizationStatus.Active, cancellationToken))
            return ApiProblem(403, "Organization is inactive.", "organization_inactive");
        if (!person.MondayIdentity.IsActive || person.EmploymentType == EmploymentType.Clt &&
            (person.VrMaisIdentity is null || !person.VrMaisIdentity.IsActive))
            return ApiProblem(409, "External identity is inactive.", "external_identity_inactive");
        if (await db.WorkforcePeople.AnyAsync(x => x.Id != personId && x.IsActive &&
            (x.MondayIdentityId == person.MondayIdentityId ||
                person.VrMaisIdentityId != null && x.VrMaisIdentityId == person.VrMaisIdentityId), cancellationToken))
            return ApiProblem(409, "External identity is already associated.", "external_identity_already_mapped");
        var invitation = await db.Invitations.Where(x => x.WorkforcePersonId == personId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (!person.IsActive)
        {
            var now = clock.UtcNow;
            if (person.UserId is { } userId)
            {
                await db.LockUserAsync(userId, cancellationToken);
                var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId &&
                    x.OrganizationId == scopedOrganizationId, cancellationToken);
                if (user is null || user.Status != UserStatus.Archived ||
                    !string.Equals(user.NormalizedEmail, person.Email, StringComparison.OrdinalIgnoreCase))
                    return ApiProblem(409, "Account cannot be reactivated.", "account_reactivation_conflict");
                user.Status = UserStatus.Active;
                user.UpdatedAt = now;
            }
            else
            {
                await invitations.EnsureAllowedEmailAsync(person.Email, cancellationToken);
                var email = await invitations.ReserveEmailAsync(person.Email, cancellationToken);
                var organization = await db.Organizations.SingleAsync(x => x.Id == scopedOrganizationId, cancellationToken);
                invitation = invitations.Create(organization, person.Email, email, UserRole.User,
                    [], CurrentUserId, person.Id);
            }
            person.IsActive = true;
            person.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            await audit.WriteAsync("time_control.workforce_person_reactivated", scopedOrganizationId,
                CurrentUserId, details: new { workforcePersonId = person.Id, person.UserId,
                    person.EmploymentType, invitationId = invitation?.Id }, ipAddress: IpAddress,
                cancellationToken: cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Ok(ToResponse(person, invitation));
    }

    [HttpPatch("{personId:guid}/employment-type")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public async Task<ActionResult<WorkforcePersonResponse>> ChangeEmploymentType(
        Guid personId, ChangeWorkforceEmploymentTypeRequest request, [FromQuery] Guid? organizationId,
        CancellationToken cancellationToken)
    {
        if (request.EmploymentType is not { } employmentType || !Enum.IsDefined(employmentType))
            return ApiProblem(400, "Employment type is required.", "invalid_employment_type");
        if (employmentType == EmploymentType.Pj && request.VrMaisIdentityId is not null)
            return ApiProblem(400, "PJ cannot have a VR identity.", "pj_vr_forbidden");
        if (employmentType == EmploymentType.Clt && (!request.VrMaisIdentityId.HasValue || request.VrMaisIdentityId == Guid.Empty))
            return ApiProblem(400, "CLT requires a VR identity.", "external_identities_required");

        var scopedOrganizationId = ScopedOrganizationId;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.LockOrganizationAsync(scopedOrganizationId, cancellationToken);
        var person = await db.WorkforcePeople.Include(x => x.MondayIdentity).Include(x => x.VrMaisIdentity)
            .SingleOrDefaultAsync(x => x.Id == personId && x.OrganizationId == scopedOrganizationId && x.IsActive, cancellationToken);
        if (person is null) return ApiProblem(404, "Person not found.", "workforce_person_not_found");
        ExternalWorkforceIdentity? vrMais = null;
        if (employmentType == EmploymentType.Clt)
        {
            vrMais = await db.ExternalWorkforceIdentities.SingleOrDefaultAsync(x =>
                x.Id == request.VrMaisIdentityId && x.OrganizationId == scopedOrganizationId &&
                x.Source == ExternalWorkforceSource.VrMais, cancellationToken);
            if (vrMais is null) return ApiProblem(404, "VR identity not found.", "external_identity_not_found");
            if (!vrMais.IsActive) return ApiProblem(409, "VR identity is inactive.", "external_identity_inactive");
            if (await db.WorkforcePeople.AnyAsync(x => x.IsActive && x.Id != personId &&
                x.VrMaisIdentityId == vrMais.Id, cancellationToken))
                return ApiProblem(409, "VR identity is already associated.", "external_identity_already_mapped");
        }
        person.EmploymentType = employmentType;
        person.VrMaisIdentityId = vrMais?.Id;
        person.VrMaisIdentity = vrMais!;
        person.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync("time_control.workforce_employment_changed", scopedOrganizationId, CurrentUserId,
            details: new { workforcePersonId = person.Id, employmentType, vrMaisIdentityId = vrMais?.Id },
            ipAddress: IpAddress, cancellationToken: cancellationToken);
        var invitation = await db.Invitations.Where(x => x.WorkforcePersonId == personId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Ok(ToResponse(person, invitation));
    }

    [HttpDelete("{personId:guid}")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public async Task<IActionResult> Remove(Guid personId, [FromQuery] Guid? organizationId,
        CancellationToken cancellationToken)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.LockOrganizationAsync(scopedOrganizationId, cancellationToken);
        var person = await db.WorkforcePeople.SingleOrDefaultAsync(x => x.Id == personId &&
            x.OrganizationId == scopedOrganizationId, cancellationToken);
        if (person is null) return ApiProblem(404, "Person not found.", "workforce_person_not_found");
        if (!person.IsActive) return NoContent();
        var now = clock.UtcNow;
        if (person.UserId is { } userId)
        {
            await db.LockUserAsync(userId, cancellationToken);
            var user = await db.Users.SingleAsync(x => x.Id == userId, cancellationToken);
            user.Status = UserStatus.Archived;
            user.UpdatedAt = now;
            await db.RevokeUserSessionsAsync(userId, now, "workforce_person_removed", cancellationToken);
            await db.InvalidateResetCodesAsync(userId, now, cancellationToken);
        }
        await db.Invitations.Where(x => x.WorkforcePersonId == personId && x.AcceptedAt == null && x.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, now), cancellationToken);
        person.IsActive = false;
        person.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync("time_control.workforce_person_removed", scopedOrganizationId, CurrentUserId,
            details: new { workforcePersonId = person.Id, person.UserId }, ipAddress: IpAddress,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    private static WorkforcePersonResponse ToResponse(WorkforcePerson person, Invitation? invitation)
        => ToResponse(person, invitation, person.MondayIdentity, person.VrMaisIdentity);

    private static WorkforcePersonResponse ToResponse(
        WorkforcePerson person,
        Invitation? invitation,
        ExternalWorkforceIdentity monday,
        ExternalWorkforceIdentity? vrMais)
        => new(person.Id, person.UserId, person.DisplayName, person.Email,
            ToIdentityResponse(monday, person.Id), vrMais is null ? null : ToIdentityResponse(vrMais, person.Id),
            invitation?.Id, invitation?.ExpiresAt, invitation?.AcceptedAt, person.CreatedAt, person.UpdatedAt,
            person.EmploymentType, person.IsActive);

    private static ExternalWorkforceIdentityResponse ToIdentityResponse(
        ExternalWorkforceIdentity identity,
        Guid workforcePersonId)
        => new(identity.Id, identity.Source, identity.ExternalId, identity.DisplayName, identity.Email,
            identity.IsActive, identity.LastSeenAt, workforcePersonId);

}
