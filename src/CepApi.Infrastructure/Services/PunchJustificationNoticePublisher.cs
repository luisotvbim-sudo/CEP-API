using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Infrastructure.Services;

internal static class PunchJustificationNoticePublisher
{
    public static async Task PublishAsync(AppDbContext db, PunchJustification item, WorkforcePerson person,
        TimeControlSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        if (item.State != PunchJustificationState.NaoAjustada || item.NoticeCreated || !person.IsActive)
            return;
        var today = TimeAnalysisEngine.LocalDate(now);
        if (today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            await db.Set<TimeControlHoliday>().AnyAsync(x => x.Date == today && x.CountsAsHoliday, ct))
            return;

        var message = $"Seu ponto de {item.Date:dd/MM} às {item.Time:HH:mm} não foi ajustado no VR Mais. Peça o ajuste ao RH.";
        var dispatch = new TimeNotificationDispatch
        {
            OrganizationId = item.OrganizationId, UserId = item.UserId,
            DeduplicationKey = $"punch_justification:{item.Id}", RequestHash = new string('0', 64),
            Message = message, Period = AnalysisPeriod.Daily, Kind = NotificationScheduleKind.PunchJustification,
            ToleranceMinutes = settings.ToleranceMinutes, SettingsVersion = settings.Version,
            Status = NotificationDispatchStatus.Completed, CreatedAt = now, CompletedAt = now, RecipientCount = 1
        };
        var analysis = new TimeAnalysisResponse(item.Date, item.Date, now, settings.ToleranceMinutes,
            [], null, null, null, null, false, settings.Version, []);
        var report = new TimeAnalysisReport
        {
            OrganizationId = item.OrganizationId, DispatchId = dispatch.Id, WorkforcePersonId = person.Id,
            UserId = item.UserId, DisplayName = person.DisplayName, Period = AnalysisPeriod.Daily,
            CreatedAt = now, AnalysisJson = TimeAnalysisJson.Write(analysis)
        };
        db.Add(dispatch);
        db.Add(report);
        db.Add(new TimeNotification
        {
            OrganizationId = item.OrganizationId, UserId = item.UserId, Report = report,
            Message = message, CreatedAt = now
        });
        item.NoticeCreated = true;
    }
}
