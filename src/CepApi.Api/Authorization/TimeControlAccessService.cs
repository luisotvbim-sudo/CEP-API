using CepApi.Domain;

namespace CepApi.Api.Authorization;

public sealed record TimeControlAccessScope(bool HasFullAccess, IReadOnlyCollection<Guid> VisibleUserIds);

public sealed class TimeControlAccessService
{
    public Task<TimeControlAccessScope> ResolveAsync(Guid organizationId, Guid userId, UserRole role,
        CancellationToken cancellationToken)
        => Task.FromResult(role is UserRole.OrganizationAdmin or UserRole.SystemAdmin
            ? new TimeControlAccessScope(true, [])
            : new TimeControlAccessScope(false, [userId]));
}
