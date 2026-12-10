using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Infrastructure.Services;

public sealed class TimeNotificationProcessor(AppDbContext db, IClock clock, FreshTimeAnalysisService freshAnalysis,
    TimeNotificationScheduler scheduler)
{
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        // Session lock survives source calls without holding a long database transaction.
        // Closing the connection releases the lock after a crash. All writes are committed together.
        await db.Database.OpenConnectionAsync(cancellationToken);
        var acquired = false;
        try
        {
            acquired = await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_lock(718930112) AS \"Value\"").SingleAsync(cancellationToken);
            if (!acquired) return;
            await scheduler.EnqueueDueAsync(cancellationToken);
            await PublishDeferredPunchJustificationsAsync(cancellationToken);
            var pending = await db.Set<TimeNotificationDispatch>().Where(x => x.Status == NotificationDispatchStatus.Pending)
                .OrderBy(x => x.CreatedAt).Take(20).ToListAsync(cancellationToken);
            foreach (var dispatch in pending) await ProcessAsync(dispatch, cancellationToken);
        }
        finally
        {
            if (acquired) await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(718930112)", CancellationToken.None);
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task PublishDeferredPunchJustificationsAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var today = TimeAnalysisEngine.LocalDate(now);
        if (today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            await db.Set<TimeControlHoliday>().AnyAsync(x => x.Date == today && x.CountsAsHoliday, cancellationToken))
            return;
        var items = await db.PunchJustifications.Where(x => x.State == PunchJustificationState.NaoAjustada && !x.NoticeCreated &&
                x.Date.DayOfWeek != DayOfWeek.Saturday && x.Date.DayOfWeek != DayOfWeek.Sunday &&
                !db.Set<TimeControlHoliday>().Any(h => h.Date == x.Date && h.CountsAsHoliday))
            .OrderBy(x => x.ResolvedAt).Take(20).ToListAsync(cancellationToken);
        if (items.Count == 0) return;
        var personIds = items.Select(x => x.WorkforcePersonId).Distinct().ToArray();
        var people = await db.WorkforcePeople.AsNoTracking().Where(x => personIds.Contains(x.Id) && x.IsActive &&
            x.UserId != null && db.Users.Any(u => u.Id == x.UserId && u.Status == UserStatus.Active) &&
            db.Organizations.Any(o => o.Id == x.OrganizationId && o.Status == OrganizationStatus.Active))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        foreach (var item in items)
            if (people.TryGetValue(item.WorkforcePersonId, out var person))
                await PunchJustificationNoticePublisher.PublishAsync(db, item, person, settings, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ProcessAsync(TimeNotificationDispatch dispatch, CancellationToken cancellationToken)
    {
        if (!await db.Organizations.AnyAsync(x => x.Id == dispatch.OrganizationId && x.Status == OrganizationStatus.Active, cancellationToken) ||
            dispatch.ActorUserId.HasValue && !await db.Users.AnyAsync(u => u.Id == dispatch.ActorUserId && u.Status == UserStatus.Active &&
                (u.Role == UserRole.SystemAdmin || u.Role == UserRole.OrganizationAdmin && u.OrganizationId == dispatch.OrganizationId), cancellationToken))
        {
            await FailAsync(dispatch, "dispatch_scope_revoked", cancellationToken);
            return;
        }
        if (dispatch.ScheduleId.HasValue && (!await db.Set<TimeControlSettings>().AnyAsync(s => s.AutomaticEnabled, cancellationToken) ||
            !await db.Set<TimeNotificationSchedule>().AnyAsync(s => s.Id == dispatch.ScheduleId && s.IsEnabled && !s.IsDeleted, cancellationToken)))
        {
            await FailAsync(dispatch, "schedule_disabled", cancellationToken);
            return;
        }
        var dispatchDate = TimeAnalysisEngine.LocalDate(dispatch.CreatedAt);
        if (dispatch.ScheduleId.HasValue && (dispatchDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            await db.Set<TimeControlHoliday>().AnyAsync(x => x.Date == dispatchDate && x.CountsAsHoliday, cancellationToken)))
        {
            await FailAsync(dispatch, "non_working_day", cancellationToken);
            return;
        }
        var people = await db.ActiveNotificationRecipients(dispatch.OrganizationId, dispatch.UserId).AsNoTracking()
            .Include(x => x.MondayIdentity).Include(x => x.VrMaisIdentity).ToListAsync(cancellationToken);
        if (dispatch.Kind is NotificationScheduleKind.PreviousDay or NotificationScheduleKind.EndOfDay)
            people = people.Where(x => EmploymentTypeResolver.Resolve(x) == EmploymentType.Clt).ToList();
        if (dispatch.Kind is NotificationScheduleKind.PjPreviousWeek or NotificationScheduleKind.PjWeekProgress)
            people = people.Where(x => EmploymentTypeResolver.Resolve(x) == EmploymentType.Pj).ToList();
        // Captured at enqueue: every recipient and both sources share the same cutoff.
        var window = dispatch.Kind == NotificationScheduleKind.PjPreviousWeek
            ? new AnalysisWindow(TimeAnalysisEngine.LocalDate(dispatch.CreatedAt).AddDays(-7),
                TimeAnalysisEngine.LocalDate(dispatch.CreatedAt).AddDays(-3), dispatch.CreatedAt)
            : TimeAnalysisEngine.ResolvePeriod(dispatch.Period, dispatch.CreatedAt);
        var (snapshots, sourceStates) = await freshAnalysis.FetchAsync(people, window, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (dispatch.ScheduleId.HasValue)
        {
            // Serialize final publication with disabling/deleting a schedule. Source
            // calls happened outside this short transaction and may have taken time.
            var settings = await db.Set<TimeControlSettings>().FromSqlRaw("SELECT * FROM time_control.app_settings WHERE \"Id\" = 1 FOR SHARE")
                .AsNoTracking().SingleAsync(cancellationToken);
            var schedule = await db.Set<TimeNotificationSchedule>().FromSqlInterpolated($"SELECT * FROM time_control.notification_schedules WHERE \"Id\" = {dispatch.ScheduleId.Value} FOR SHARE")
                .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            if (!settings.AutomaticEnabled || schedule is null || !schedule.IsEnabled || schedule.IsDeleted)
            {
                await FailAsync(dispatch, "schedule_disabled", cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            if (await db.Set<TimeControlHoliday>().AnyAsync(x => x.Date == dispatchDate && x.CountsAsHoliday, cancellationToken))
            {
                await FailAsync(dispatch, "non_working_day", cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return;
            }
        }
        var currentSettings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var holidays = await db.Set<TimeControlHoliday>().AsNoTracking().Where(x => x.Date >= window.From && x.Date <= window.To)
            .Select(x => new TimeHoliday(x.Date, x.Name, x.Type, x.CountsAsHoliday)).ToListAsync(cancellationToken);
        var peopleIds = people.Select(x => x.Id).ToArray();
        var justifications = await db.PunchJustifications.AsNoTracking().Where(x =>
            peopleIds.Contains(x.WorkforcePersonId) && x.Date >= window.From && x.Date <= window.To)
            .ToArrayAsync(cancellationToken);
        CreateReports(dispatch, people, window, snapshots, sourceStates,
            currentSettings.Rules() with { ToleranceMinutes = dispatch.ToleranceMinutes }, holidays, justifications);
        dispatch.Status = NotificationDispatchStatus.Completed;
        dispatch.CompletedAt = clock.UtcNow;
        if (people.Any(person =>
            !snapshots.TryGetValue(ExternalWorkforceSource.Monday, out var monday) || !monday.Complete ||
            EmploymentTypeResolver.Resolve(person) == EmploymentType.Clt &&
            (!snapshots.TryGetValue(ExternalWorkforceSource.VrMais, out var vr) || !vr.Complete)))
            dispatch.ErrorCode = "analysis_sources_incomplete";
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private void CreateReports(TimeNotificationDispatch dispatch, IReadOnlyCollection<WorkforcePerson> people,
        AnalysisWindow window, Dictionary<ExternalWorkforceSource, ExternalWorkforceTimeSnapshot> snapshots,
        List<TimeAnalysisSourceResponse> sourceStates, TimeAnalysisRules rules, IReadOnlyList<TimeHoliday> holidays,
        IReadOnlyList<PunchJustification> justifications)
    {
        foreach (var person in people)
        {
            var response = freshAnalysis.Analyze(person, window, dispatch.ToleranceMinutes, dispatch.SettingsVersion, snapshots, sourceStates, rules, holidays,
                justifications.Where(x => x.WorkforcePersonId == person.Id).ToArray());
            var analysis = response;
            var report = new TimeAnalysisReport
            {
                OrganizationId = person.OrganizationId,
                DispatchId = dispatch.Id,
                WorkforcePersonId = person.Id,
                UserId = person.UserId!.Value,
                DisplayName = person.DisplayName,
                Period = dispatch.Period,
                CreatedAt = clock.UtcNow,
                AnalysisJson = TimeAnalysisJson.Write(response)
            };
            db.Add(report);
            var result = TimeAnalysisEngine.Aggregate(window.From, window.To, window.Cutoff, rules, analysis.Days);
            var outcome = TimeNoticeMessage.Create(result, EmploymentTypeResolver.Resolve(person), dispatch.Kind, rules);
            if (dispatch.ReportOnly || outcome is null && dispatch.ActorUserId is null) continue;
            db.Add(new TimeNotification
            {
                OrganizationId = person.OrganizationId,
                UserId = person.UserId.Value,
                Report = report,
                ReportId = report.Id,
                Message = dispatch.ActorUserId.HasValue && dispatch.ScheduleId is null
                    ? dispatch.Message : outcome!,
                CreatedAt = clock.UtcNow
            });
            dispatch.RecipientCount++;
        }
    }

    private async Task FailAsync(TimeNotificationDispatch dispatch, string code, CancellationToken cancellationToken)
    {
        dispatch.Status = NotificationDispatchStatus.Failed;
        dispatch.ErrorCode = code;
        dispatch.CompletedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }
}
