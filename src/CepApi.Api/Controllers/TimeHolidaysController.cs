using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CepApi.Api.Controllers;

[Route("api/v1/time-control/holidays")]
[Authorize]
[EnableRateLimiting("account")]
public sealed class TimeHolidaysController(AppDbContext db, IAuditService audit) : ApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TimeHolidayResponse>>> List([FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to, CancellationToken cancellationToken)
    {
        if (from.HasValue != to.HasValue || from > to ||
            (from.HasValue && to!.Value.DayNumber - from.Value.DayNumber >= 366))
            return ApiProblem(400, "Invalid holiday period.", "invalid_holiday_period");
        var query = db.Set<TimeControlHoliday>().AsNoTracking();
        if (from is { } start) query = query.Where(x => x.Date >= start);
        if (to is { } end) query = query.Where(x => x.Date <= end);
        return Ok((await query.OrderBy(x => x.Date).ToListAsync(cancellationToken))
            .Select(ToResponse).ToArray());
    }

    [HttpPost]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public Task<ActionResult<TimeHolidayResponse>> Create(TimeHolidayRequest request, CancellationToken cancellationToken)
        => Save(null, request, cancellationToken);

    [HttpPatch("{id:guid}")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public Task<ActionResult<TimeHolidayResponse>> Update(Guid id, TimeHolidayRequest request, CancellationToken cancellationToken)
        => Save(id, request, cancellationToken);

    private async Task<ActionResult<TimeHolidayResponse>> Save(Guid? id, TimeHolidayRequest request, CancellationToken cancellationToken)
    {
        if (request.Date == default || string.IsNullOrWhiteSpace(request.Name) ||
            request.Type is not ("nacional" or "municipal" or "facultativo"))
            return ApiProblem(400, "Invalid holiday.", "invalid_holiday");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var holiday = id.HasValue ? await db.Set<TimeControlHoliday>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            : new TimeControlHoliday { Name = request.Name.Trim(), Type = request.Type };
        if (holiday is null) return ApiProblem(404, "Holiday not found.", "holiday_not_found");
        if (id.HasValue && holiday.Version != request.Version)
            return ApiProblem(409, "Holiday changed. Reload before saving.", "configuration_conflict");
        var before = id.HasValue ? ToResponse(holiday) : null;
        if (!id.HasValue) db.Add(holiday);
        holiday.Date = request.Date;
        holiday.Name = request.Name.Trim();
        holiday.Type = request.Type;
        holiday.CountsAsHoliday = request.CountsAsHoliday;
        holiday.Version = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await audit.WriteAsync("time_control.global_holiday_saved", actorUserId: CurrentUserId,
                details: new { before, after = ToResponse(holiday) }, ipAddress: IpAddress, cancellationToken: cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        { return ApiProblem(409, "Holiday changed. Reload before saving.", "configuration_conflict"); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return ApiProblem(409, "A holiday already exists on this date.", "holiday_date_conflict"); }
        return Ok(ToResponse(holiday));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] Guid version, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var holiday = await db.Set<TimeControlHoliday>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (holiday is null) return ApiProblem(404, "Holiday not found.", "holiday_not_found");
        if (holiday.Version != version) return ApiProblem(409, "Holiday changed. Reload before saving.", "configuration_conflict");
        db.Remove(holiday);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await audit.WriteAsync("time_control.global_holiday_deleted", actorUserId: CurrentUserId,
                details: new { holidayId = id }, ipAddress: IpAddress, cancellationToken: cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        { return ApiProblem(409, "Holiday changed. Reload before saving.", "configuration_conflict"); }
        return NoContent();
    }

    private static TimeHolidayResponse ToResponse(TimeControlHoliday h)
        => new(h.Id, h.Date, h.Name, h.Type, h.CountsAsHoliday, h.Version);
}
