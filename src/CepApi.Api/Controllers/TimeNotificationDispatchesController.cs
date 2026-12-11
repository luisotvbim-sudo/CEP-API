using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CepApi.Application;
using CepApi.Api.Services;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Controllers;

[Route("api/v1/organization/time-control/notification-dispatches")]
[Authorize(Roles = $"{nameof(UserRole.SystemAdmin)},{nameof(UserRole.OrganizationAdmin)}")]
[OrganizationScope]
public sealed class TimeNotificationDispatchesController(AppDbContext db, IClock clock, IAuditService audit,
    LimitsPanelService panel) : ApiControllerBase
{
    [HttpPost("panel-preview")]
    public async Task<ActionResult<PanelNoticePreviewResponse>> PanelPreview(PanelNotificationRequest request,
        [FromQuery] Guid? organizationId, CancellationToken cancellationToken)
    {
        if (ValidatePanel(request) is { } invalid) return invalid;
        var now = clock.UtcNow;
        var selection = await panel.NoticeCandidatesAsync(ScopedOrganizationId, request.Type,
            request.From, request.To, now, request.PersonId, request.Criterion, cancellationToken);
        return Ok(new PanelNoticePreviewResponse(request.From, request.To, now, selection.Recipients.Count,
            selection.Recipients.Select(x => new PanelNoticePreviewItem(x.PersonId, x.UserId, x.Name,
                AddExtra(x.Message, request.ExtraText), x.Analysis.Days.Select(d => d.Day).ToArray())).ToArray(),
            selection.Excluded.Count, selection.Excluded));
    }

    [HttpPost("panel-send")]
    [EnableRateLimiting("account")]
    public async Task<ActionResult<PanelNoticeSendResponse>> PanelSend(PanelNotificationRequest request,
        [FromQuery] Guid? organizationId, CancellationToken cancellationToken)
    {
        if (ValidatePanel(request) is { } invalid) return invalid;
        if (request.RequestId == Guid.Empty) return ApiProblem(400, "RequestId is required.", "invalid_request_id");
        var scopedOrganizationId = ScopedOrganizationId;
        var key = $"manual:{CurrentUserId}:{request.RequestId}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request))));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({scopedOrganizationId.ToString()}, 371))", cancellationToken);
        var existing = await db.Set<TimeNotificationDispatch>().SingleOrDefaultAsync(x =>
            x.OrganizationId == scopedOrganizationId && x.DeduplicationKey == key, cancellationToken);
        if (existing is not null)
        {
            if (existing.RequestHash != hash)
                return ApiProblem(409, "Request identifier already used.", "notification_request_conflict");
            var excluded = JsonSerializer.Deserialize<PanelNoticeExcludedItem[]>(existing.ExcludedJson) ?? [];
            var names = await db.Set<TimeAnalysisReport>().AsNoTracking().Where(x => x.DispatchId == existing.Id)
                .OrderBy(x => x.DisplayName).Select(x => x.DisplayName).ToArrayAsync(cancellationToken);
            return Ok(new PanelNoticeSendResponse(existing.Id, existing.RecipientCount, existing.Status,
                excluded.Length, excluded)
            { RecipientNames = names, Criterion = existing.PanelCriterion,
                From = existing.PanelFrom ?? request.From, To = existing.PanelTo ?? request.To });
        }
        if (!await IsNoticeDay(cancellationToken))
            return ApiProblem(400, "Notifications are not sent on weekends or holidays.", "notification_non_working_day");
        if (!await db.Organizations.AnyAsync(x => x.Id == scopedOrganizationId && x.Status == OrganizationStatus.Active, cancellationToken))
            return ApiProblem(403, "Organization is inactive.", "organization_inactive");
        var now = clock.UtcNow;
        var lastManual = await db.Set<TimeNotificationDispatch>().AsNoTracking()
            .Where(x => x.OrganizationId == scopedOrganizationId && x.ActorUserId != null &&
                x.CreatedAt > now.AddMinutes(-1))
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (lastManual is not null)
        {
            var retryAt = lastManual.CreatedAt.AddMinutes(1);
            Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling((retryAt - now).TotalSeconds)).ToString();
            var problem = ApiProblems.Create(HttpContext, 429,
                "Aguarde antes de enviar outro aviso.", "limite_de_envios");
            problem.Extensions["retryAt"] = retryAt;
            return StatusCode(429, problem);
        }
        var selection = await panel.NoticeCandidatesAsync(scopedOrganizationId, request.Type,
            request.From, request.To, now, request.PersonId, request.Criterion, cancellationToken);
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var dispatch = new TimeNotificationDispatch
        {
            OrganizationId = scopedOrganizationId, ActorUserId = CurrentUserId,
            DeduplicationKey = key, RequestHash = hash, Message = "Aviso pelo painel",
            Period = AnalysisPeriod.Custom, Status = NotificationDispatchStatus.Completed,
            CreatedAt = now, CompletedAt = now, ToleranceMinutes = settings.ToleranceMinutes,
            SettingsVersion = settings.Version, RecipientCount = selection.Recipients.Count,
            ExcludedJson = JsonSerializer.Serialize(selection.Excluded),
            PanelPersonId = request.PersonId, PanelCriterion = request.Criterion ?? "divergencia",
            PanelFrom = request.From, PanelTo = request.To
        };
        db.Add(dispatch);
        foreach (var candidate in selection.Recipients)
        {
            var report = new TimeAnalysisReport
            {
                OrganizationId = scopedOrganizationId, DispatchId = dispatch.Id,
                WorkforcePersonId = candidate.PersonId, UserId = candidate.UserId,
                DisplayName = candidate.Name, Period = AnalysisPeriod.Custom, CreatedAt = now,
                AnalysisJson = TimeAnalysisJson.Write(candidate.Analysis)
            };
            db.Add(new TimeNotification
            {
                OrganizationId = scopedOrganizationId, UserId = candidate.UserId,
                Report = report, Message = AddExtra(candidate.Message, request.ExtraText), CreatedAt = now
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync("time_control.panel_notification_sent", scopedOrganizationId, CurrentUserId,
            details: new { dispatch.Id, request.Type, request.From, request.To, request.PersonId, request.Criterion,
                dispatch.RecipientCount, excludedCount = selection.Excluded.Count }, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Ok(new PanelNoticeSendResponse(dispatch.Id, dispatch.RecipientCount, dispatch.Status,
            selection.Excluded.Count, selection.Excluded)
        { RecipientNames = selection.Recipients.Select(x => x.Name).ToArray(),
            Criterion = dispatch.PanelCriterion, From = request.From, To = request.To });
    }

    private ObjectResult? ValidatePanel(PanelNotificationRequest request)
    {
        var today = TimeAnalysisEngine.LocalDate(clock.UtcNow);
        if (!Enum.IsDefined(request.Type) || request.From == default || request.To < request.From ||
            request.To > today || request.To.DayNumber - request.From.DayNumber >= 366)
            return ApiProblem(400, "Invalid panel period or type.", "invalid_panel_notification_period");
        if (request.PersonId is null && request.Criterion is not ("saldo" or "divergencia" or "faltou_lancar"))
            return ApiProblem(400, "Choose a panel criterion.", "invalid_panel_notification_criterion");
        if (request.PersonId is not null && request.Criterion is not (null or "saldo" or "divergencia" or "faltou_lancar"))
            return ApiProblem(400, "Invalid panel criterion.", "invalid_panel_notification_criterion");
        return null;
    }

    private static string AddExtra(string message, string? extra) =>
        string.IsNullOrWhiteSpace(extra) ? message : $"{message}\n{extra.Trim()}";

    private async Task<bool> IsNoticeDay(CancellationToken ct)
    {
        var date = TimeAnalysisEngine.LocalDate(clock.UtcNow);
        return date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            !await db.Set<TimeControlHoliday>().AnyAsync(x => x.Date == date && x.CountsAsHoliday, ct);
    }
    [HttpGet("preview")]
    public async Task<ActionResult<TimeDispatchPreviewResponse>> Preview([FromQuery] AnalysisPeriod period, [FromQuery] Guid? userId, [FromQuery] Guid? organizationId, CancellationToken cancellationToken)
    {
        if (!ValidPeriod(period)) return ApiProblem(400, "Invalid period.", "invalid_analysis_period");
        var scopedOrganizationId = ScopedOrganizationId;
        var window = TimeAnalysisEngine.ResolvePeriod(period, clock.UtcNow);
        return Ok(new TimeDispatchPreviewResponse(window.From, window.To, window.Cutoff, await db.ActiveNotificationRecipients(scopedOrganizationId, userId).CountAsync(cancellationToken)));
    }

    [HttpPost]
    [EnableRateLimiting("account")]
    public async Task<ActionResult<TimeDispatchResponse>> Send(SendTimeNotificationRequest request, [FromQuery] Guid? organizationId, CancellationToken cancellationToken)
    {
        if (!ValidPeriod(request.Period) || request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Message))
            return ApiProblem(400, "Invalid notification request.", "invalid_notification_request");
        var scopedOrganizationId = ScopedOrganizationId;
        var key = $"manual:{CurrentUserId}:{request.RequestId}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request))));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize organization sends across instances and enforce the durable flood limit.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({scopedOrganizationId.ToString()}, 371))", cancellationToken);
        var existing = await db.Set<TimeNotificationDispatch>().SingleOrDefaultAsync(x => x.OrganizationId == scopedOrganizationId && x.DeduplicationKey == key, cancellationToken);
        if (existing is not null)
            return existing.RequestHash == hash ? Ok(ToResponse(existing)) : ApiProblem(409, "Request identifier already used.", "notification_request_conflict");
        if (!await IsNoticeDay(cancellationToken))
            return ApiProblem(400, "Notifications are not sent on weekends or holidays.", "notification_non_working_day");
        if (!await db.Organizations.AnyAsync(x => x.Id == scopedOrganizationId && x.Status == OrganizationStatus.Active, cancellationToken))
            return ApiProblem(403, "Organization is inactive.", "organization_inactive");
        var recipientCount = await db.ActiveNotificationRecipients(scopedOrganizationId, request.UserId).CountAsync(cancellationToken);
        if (recipientCount == 0) return ApiProblem(400, "No active associated recipients in scope.", "notification_scope_empty");
        var now = clock.UtcNow;
        if (await db.Set<TimeNotificationDispatch>().AnyAsync(x => x.OrganizationId == scopedOrganizationId && x.ActorUserId != null && x.CreatedAt > now.AddMinutes(-1), cancellationToken))
            return ApiProblem(429, "Wait one minute before sending another manual notification.", "notification_cooldown");
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var dispatch = new TimeNotificationDispatch
        {
            OrganizationId = scopedOrganizationId,
            ActorUserId = CurrentUserId,
            UserId = request.UserId,
            DeduplicationKey = key,
            RequestHash = hash,
            Message = request.Message.Trim(),
            Period = request.Period,
            CreatedAt = now,
            ToleranceMinutes = settings.ToleranceMinutes,
            SettingsVersion = settings.Version
        };
        db.Add(dispatch);
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync("time_control.notification_requested", scopedOrganizationId, CurrentUserId, details: new { dispatch.Id, request.UserId, request.Period, recipientCount }, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AcceptedAtAction(nameof(List), new { organizationId = scopedOrganizationId }, ToResponse(dispatch));
    }

    [HttpGet]
    public async Task<ActionResult<PagedResponse<TimeDispatchResponse>>> List([FromQuery] Guid? organizationId, [FromQuery] int page = 1, [FromQuery] int pageSize = 30, CancellationToken cancellationToken = default)
    {
        var scopedOrganizationId = ScopedOrganizationId;
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = db.Set<TimeNotificationDispatch>().AsNoTracking().Where(x => x.OrganizationId == scopedOrganizationId && !x.ReportOnly);
        var count = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Page(page, pageSize).ToListAsync(cancellationToken);
        var ids = items.Select(x => x.Id).ToArray();
        var notifications = await db.Set<TimeNotification>().AsNoTracking().Include(x => x.Report)
            .Where(x => x.OrganizationId == scopedOrganizationId && ids.Contains(x.Report.DispatchId))
            .ToListAsync(cancellationToken);
        var recipients = notifications.GroupBy(x => x.Report.DispatchId).ToDictionary(x => x.Key,
            x => (IReadOnlyList<TimeDispatchRecipientResponse>)x.OrderBy(n => n.Report.DisplayName)
                .ThenBy(n => n.Id).Select(n =>
                {
                    var analysis = TimeAnalysisJson.Read(n.Report.AnalysisJson);
                    return new TimeDispatchRecipientResponse(n.Report.WorkforcePersonId, n.UserId,
                        n.Report.DisplayName, analysis.From, analysis.To,
                        analysis.Days.Select(d => d.Day).ToArray(), n.Message, n.CreatedAt,
                        n.DeliveredAt, n.ReadAt);
                }).ToArray());
        return Ok(new PagedResponse<TimeDispatchResponse>(items.Select(x => ToResponse(x) with
        {
            Recipients = recipients.GetValueOrDefault(x.Id, []),
            PanelFrom = x.PanelFrom ?? (x.PanelPersonId.HasValue || x.PanelCriterion is not null
                ? recipients.GetValueOrDefault(x.Id, []).FirstOrDefault()?.From : null),
            PanelTo = x.PanelTo ?? (x.PanelPersonId.HasValue || x.PanelCriterion is not null
                ? recipients.GetValueOrDefault(x.Id, []).FirstOrDefault()?.To : null)
        }).ToArray(), page, pageSize, count));
    }

    private static bool ValidPeriod(AnalysisPeriod period) => period is AnalysisPeriod.Daily or AnalysisPeriod.Weekly or AnalysisPeriod.Sprint;
    private static TimeDispatchResponse ToResponse(TimeNotificationDispatch d) => new(d.Id, d.Status, d.CreatedAt, d.CompletedAt, d.RecipientCount, d.ErrorCode, d.Period, d.Message, d.UserId)
    { PanelPersonId = d.PanelPersonId, PanelCriterion = d.PanelCriterion };
}
