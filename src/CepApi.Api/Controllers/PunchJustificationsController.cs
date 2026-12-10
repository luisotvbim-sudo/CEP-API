using System.Data;
using System.Globalization;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CepApi.Api.Controllers;

[Route("api/v1/me/time-control/punch-justifications")]
[Authorize(Roles = nameof(UserRole.User))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PunchJustificationsController(AppDbContext db, IClock clock, IAuditService audit) : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PunchJustificationResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PunchJustificationResponse>>> List(CancellationToken ct)
    {
        var person = await OwnPerson(ct);
        if (person is null) return ApiProblem(403, "Colaborador ativo não encontrado.", "workforce_person_inactive");
        var items = await db.PunchJustifications.AsNoTracking().Where(x => x.WorkforcePersonId == person.Id &&
                x.Date.DayOfWeek != DayOfWeek.Saturday && x.Date.DayOfWeek != DayOfWeek.Sunday &&
                !db.Set<TimeControlHoliday>().Any(h => h.Date == x.Date && h.CountsAsHoliday))
            .OrderByDescending(x => x.Date).ThenByDescending(x => x.Time).ToArrayAsync(ct);
        return Ok(items.Select(ToResponse).ToArray());
    }

    [HttpPost]
    [ProducesResponseType<PunchJustificationResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<PunchJustificationResponse>> Create(CreatePunchJustificationRequest request,
        CancellationToken ct)
    {
        var person = await OwnPerson(ct);
        if (person is null) return ApiProblem(403, "Colaborador ativo não encontrado.", "workforce_person_inactive");
        if (EmploymentTypeResolver.Resolve(person) != EmploymentType.Clt)
            return ApiProblem(403, "Justificativa disponível somente para CLT.", "clt_required");
        var now = clock.UtcNow;
        var today = TimeAnalysisEngine.LocalDate(now);
        if (request.Date == default || request.Date > today || request.Date < today.AddDays(-6) ||
            request.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return ApiProblem(400, "Data deve ser dia útil dos últimos 7 dias.", "invalid_justification_date");
        if (!TimeOnly.TryParseExact(request.Time, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time))
            return ApiProblem(400, "Horário deve usar HH:mm.", "invalid_justification_time");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (await db.Set<TimeControlHoliday>().AsNoTracking().AnyAsync(x =>
                x.Date == request.Date && x.CountsAsHoliday, ct))
            return ApiProblem(400, "Data deve ser dia útil dos últimos 7 dias.", "invalid_justification_date");
        var existing = await db.PunchJustifications.Where(x => x.WorkforcePersonId == person.Id && x.Date == request.Date)
            .ToArrayAsync(ct);
        if (existing.Any(x => x.Time == time))
            return ApiProblem(409, "Este horário já foi justificado.", "duplicate_justification");
        if (existing.Length >= 4)
            return ApiProblem(409, "Limite de quatro justificativas no dia.", "justification_day_limit");
        var item = new PunchJustification
        {
            OrganizationId = person.OrganizationId, WorkforcePersonId = person.Id, UserId = CurrentUserId,
            Date = request.Date, Time = time, CreatedAt = now, ExpiresAt = now.AddHours(48)
        };
        db.PunchJustifications.Add(item);
        try
        {
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("time_control.punch_justification_created", person.OrganizationId,
                CurrentUserId, CurrentUserId, new { item.Id, item.Date, item.Time }, IpAddress, ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException pg &&
            pg.SqlState is "23505" or "40001")
        {
            return ApiProblem(409, "Justificativa concorrente; tente novamente.", "justification_conflict");
        }
        return StatusCode(201, ToResponse(item));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var person = await OwnPerson(ct);
        if (person is null) return ApiProblem(403, "Colaborador ativo não encontrado.", "workforce_person_inactive");
        var item = await db.PunchJustifications.SingleOrDefaultAsync(x => x.Id == id &&
            x.WorkforcePersonId == person.Id, ct);
        if (item is null) return ApiProblem(404, "Justificativa não encontrada.", "justification_not_found");
        if (item.State != PunchJustificationState.Pendente || clock.UtcNow >= item.ExpiresAt)
            return ApiProblem(409, "Justificativa não está pendente.", "justification_not_pending");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.PunchJustifications.Remove(item);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync("time_control.punch_justification_deleted", person.OrganizationId,
            CurrentUserId, CurrentUserId, new { item.Id, item.Date, item.Time }, IpAddress, ct);
        await transaction.CommitAsync(ct);
        return NoContent();
    }

    private Task<WorkforcePerson?> OwnPerson(CancellationToken ct) =>
        CurrentOrganizationId is not { } organizationId ? Task.FromResult<WorkforcePerson?>(null) :
        db.WorkforcePeople.AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == organizationId &&
            x.UserId == CurrentUserId && x.IsActive &&
            db.Users.Any(u => u.Id == x.UserId && u.Status == UserStatus.Active), ct);

    internal static PunchJustificationResponse ToResponse(PunchJustification x) =>
        new(x.Id, x.Date, x.Time.ToString("HH:mm", CultureInfo.InvariantCulture), x.State switch
        {
            PunchJustificationState.Pendente => "pendente",
            PunchJustificationState.Ajustada => "ajustada",
            _ => "nao_ajustada"
        }, x.CreatedAt, x.ExpiresAt, x.ResolvedAt);
}
