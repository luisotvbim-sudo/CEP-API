using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CepApi.Api.Authorization;
using CepApi.Api.Services;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Controllers;

[Route("api/v1/organization/time-control/hours-panel")]
[Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
[OrganizationScope]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HoursPanelController(AppDbContext db, HoursPanelService panel,
    IClock clock, IAuditService audit) : ApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<HoursPanelResponse>> Get(DateOnly from, DateOnly to,
        [FromQuery] Guid? organizationId, CancellationToken ct)
    {
        if (Invalid(from, to) is { } error) return error;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var result = await panel.ReadAsync(ScopedOrganizationId, from, to, clock.UtcNow, ct);
        await transaction.CommitAsync(ct);
        return Ok(result);
    }

    [HttpPost("preview")]
    public async Task<ActionResult<HoursPanelPreview>> Preview(HoursPanelNoticeRequest request,
        [FromQuery] Guid? organizationId, CancellationToken ct)
    {
        if (InvalidRequest(request) is { } error) return error;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var report = await panel.ReadAsync(ScopedOrganizationId, request.From, request.To, clock.UtcNow, ct);
        var recipients = await Recipients(report, request, ct);
        await transaction.CommitAsync(ct);
        return Ok(new HoursPanelPreview(recipients, report.People.Count - recipients.Length)
        {
            Exclusions = report.People.Where(x => !recipients.Any(r => r.PersonId == x.Id)).Select(person =>
            {
                var percentage = request.Day is { } day ? person.Days.Single(x => x.Day == day).Percentage : person.Percentage;
                var reasons = percentage.NotificationBlockReasons.ToList();
                var value = request.Criterion == "balance" ? percentage.BalancePercent : percentage.DivergencePercent;
                if (value.HasValue && !percentage.Exceeds(request.Criterion)) reasons.Add("below_limit");
                return new HoursPanelExclusion(person.Id, person.Name, reasons.Distinct().ToArray());
            }).ToArray()
        });
    }

    [HttpPost("send")]
    [EnableRateLimiting("account")]
    public async Task<ActionResult<HoursPanelSent>> Send(HoursPanelNoticeRequest request,
        [FromQuery] Guid? organizationId, CancellationToken ct)
    {
        if (InvalidRequest(request) is { } error) return error;
        if (request.RequestId == Guid.Empty) return ApiProblem(400, "RequestId required.", "invalid_request_id");
        var org = ScopedOrganizationId;
        var key = $"hours-panel:{CurrentUserId}:{request.RequestId}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request))));
        // Share the same lock and cooldown as the existing manual dispatch route.
        await db.Database.OpenConnectionAsync(ct);
        var acquired = false;
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({org.ToString()}, 371))", ct);
            acquired = true;
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var existing = await db.Set<TimeNotificationDispatch>().SingleOrDefaultAsync(x =>
                x.OrganizationId == org && x.DeduplicationKey == key, ct);
            if (existing is not null)
                return existing.RequestHash == hash ? Ok(new HoursPanelSent(existing.Id, existing.RecipientCount))
                    : ApiProblem(409, "Request identifier already used.", "notification_request_conflict");
            var now = clock.UtcNow;
            if (!await db.Organizations.AnyAsync(x => x.Id == org && x.Status == OrganizationStatus.Active, ct))
                return ApiProblem(403, "Organization is inactive.", "organization_inactive");
            if (await db.Set<TimeNotificationDispatch>().AnyAsync(x => x.OrganizationId == org &&
                x.ActorUserId != null && x.CreatedAt > now.AddMinutes(-1), ct))
                return ApiProblem(429, "Wait one minute before sending again.", "notification_cooldown");
            var (report, raw) = await panel.ReadSnapshotAsync(org, request.From, request.To, now, ct);
            var recipients = await Recipients(report, request, ct);
            if (recipients.Length == 0) return ApiProblem(400, "No active recipients above the limit.", "notification_scope_empty");
            var people = await db.WorkforcePeople.Where(x => x.OrganizationId == org)
                .ToDictionaryAsync(x => x.Id, ct);
            var settings = await db.Set<TimeControlSettings>().SingleAsync(ct);
            var dispatch = new TimeNotificationDispatch
            {
                OrganizationId = org, ActorUserId = CurrentUserId, DeduplicationKey = key,
                RequestHash = hash, Message = Context(request), Period = request.Day is null ? AnalysisPeriod.Custom : AnalysisPeriod.Daily,
                Status = NotificationDispatchStatus.Completed, CreatedAt = now, CompletedAt = now,
                ToleranceMinutes = settings.ToleranceMinutes, SettingsVersion = settings.Version,
                RecipientCount = recipients.Length
            };
            db.Add(dispatch);
            foreach (var recipient in recipients)
            {
                var person = people[recipient.PersonId];
                var panelPerson = report.People.Single(p => p.Id == person.Id);
                var percentage = request.Day is { } selectedDay
                    ? panelPerson.Days.Single(d => d.Day == selectedDay).Percentage : panelPerson.Percentage;
                var days = raw.People.Single(x => x.Id == person.Id).Days.Where(x =>
                    (request.Day is null || x.Day == request.Day) &&
                    panelPerson.Days.Any(d => d.Day == x.Day && d.Percentage.ComparableDays > 0)).ToArray();
                var totals = HoursTotals.Sum(days);
                var assessment = new HoursPanelAssessment(request.Criterion,
                    (request.Criterion == "balance" ? percentage.BalancePercent : percentage.DivergencePercent)!.Value,
                    HoursPercentage.Limit, percentage.BaseSeconds!.Value, percentage.ExcludedDays);
                var analysis = new TimeAnalysisResponse(request.Day ?? request.From, request.Day ?? request.To,
                    now, settings.ToleranceMinutes, days, totals.ComparableVrSeconds, totals.ComparableMondaySeconds,
                    totals.DeltaSeconds, totals.AbsoluteDivergenceSeconds, true, settings.Version, [], assessment);
                var saved = new TimeAnalysisReport { OrganizationId = org, DispatchId = dispatch.Id,
                    WorkforcePersonId = person.Id, UserId = person.UserId!.Value,
                    DisplayName = person.DisplayName, Period = request.Day is null ? AnalysisPeriod.Custom : AnalysisPeriod.Daily, CreatedAt = now,
                    AnalysisJson = TimeAnalysisJson.Write(analysis) };
                db.Add(saved);
                db.Add(new TimeNotification { OrganizationId = org, UserId = person.UserId.Value,
                    Report = saved, ReportId = saved.Id, Message = recipient.Message, CreatedAt = now });
            }
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("time_control.hours_panel_sent", org, CurrentUserId,
                details: new { dispatch.Id, request.From, request.To, request.Criterion, request.Day, dispatch.RecipientCount },
                cancellationToken: ct);
            await transaction.CommitAsync(ct);
            return Ok(new HoursPanelSent(dispatch.Id, recipients.Length));
        }
        finally
        {
            try
            {
                if (acquired) await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({org.ToString()}, 371))", CancellationToken.None);
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
    }

    private async Task<HoursPanelRecipient[]> Recipients(HoursPanelResponse report, HoursPanelNoticeRequest request, CancellationToken ct)
    {
        var eligible = await db.ActiveNotificationRecipients(ScopedOrganizationId, null)
            .Select(x => x.Id).ToArrayAsync(ct);
        return report.People.Where(person => eligible.Contains(person.Id)).Select(person =>
        {
            var percentage = request.Day is { } day ? person.Days.Single(x => x.Day == day).Percentage : person.Percentage;
            var value = request.Criterion == "balance" ? percentage.BalancePercent : percentage.DivergencePercent;
            return (person, percentage, value);
        }).Where(x => x.percentage.NotificationBlockReasons.Count == 0 && x.percentage.Exceeds(request.Criterion))
          .Select(x => new HoursPanelRecipient(x.person.Id, x.person.Name,
              $"{Context(request)}. Dias úteis fechados até {report.ClosedThrough:dd/MM/yyyy}. Índice apurado: {x.value!.Value.ToString("0.######", CultureInfo.InvariantCulture).Replace('.', ',')}%. Confira seus registros no CEP Horas."))
          .ToArray();
    }

    private static string Context(HoursPanelNoticeRequest request) =>
        $"{(request.Criterion == "balance" ? "Percentual acumulado" : "Percentual de divergência")} acima de 7% — " +
        (request.Day is { } day ? day.ToString("dd/MM/yyyy") : $"{request.From:dd/MM/yyyy} a {request.To:dd/MM/yyyy}");

    private ObjectResult? InvalidRequest(HoursPanelNoticeRequest request)
    {
        if (Invalid(request.From, request.To) is { } error) return error;
        if (request.Criterion is not ("balance" or "divergence") ||
            request.Day is { } day && (day < request.From || day > request.To))
            return ApiProblem(400, "Invalid criterion or day.", "invalid_hours_panel_request");
        return null;
    }

    private ObjectResult? Invalid(DateOnly from, DateOnly to) =>
        from == default || to < from || to > TimeAnalysisEngine.LocalDate(clock.UtcNow) ||
        to.DayNumber - from.DayNumber >= WorkforceHistoryPolicy.RetentionDays
            ? ApiProblem(400, "Use a past period of up to 90 days.", "invalid_history_period") : null;
}
