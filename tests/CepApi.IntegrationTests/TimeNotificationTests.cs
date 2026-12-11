using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Identity;
using CepApi.Infrastructure.Persistence;
using CepApi.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class TimeNotificationTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string DispatchRoute = "/api/v1/organization/time-control/notification-dispatches";

    [Fact]
    public async Task Global_configuration_allows_org_admins_but_not_members_and_rejects_stale_writes()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var otherAdmin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync();
        using var client = await Client(admin);
        using var other = await Client(otherAdmin);
        using var user = await Client(member);
        const string path = "/api/v1/time-control/settings";
        var settings = (await client.GetFromJsonAsync<TimeSettingsResponse>(path, SecurityFixture.Json, Ct))!;
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(path, Ct)).StatusCode);
        var changed = await client.PatchAsJsonAsync(path, new UpdateTimeSettingsRequest(settings.Version, 47, false), Ct);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var global = (await other.GetFromJsonAsync<TimeSettingsResponse>(path, SecurityFixture.Json, Ct))!;
        Assert.Equal(47, global.ToleranceMinutes);
        Assert.NotEqual(settings.Version, global.Version);
        Assert.Equal(HttpStatusCode.Conflict, (await other.PatchAsJsonAsync(path, new UpdateTimeSettingsRequest(settings.Version, 12, false), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PatchAsJsonAsync(path, new UpdateTimeSettingsRequest(global.Version, 12, false), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync(path, new UpdateTimeSettingsRequest(global.Version, -1, false), Ct)).StatusCode);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.AuditEvents.AnyAsync(x => x.ActorUserId == admin.Id && x.Action == "time_control.global_settings_changed", Ct));
    }

    [Fact]
    public async Task Manual_send_is_durable_idempotent_rate_limited_and_scoped()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var outsider = await fixture.CreateUserAsync();
        await Associate(admin);
        await Associate(outsider);
        using var client = await Client(admin);
        var request = new SendTimeNotificationRequest(Guid.NewGuid(), null, "Confira suas horas", AnalysisPeriod.Sprint);
        var preview = (await client.GetFromJsonAsync<TimeDispatchPreviewResponse>(
            DispatchRoute + "/preview?period=sprint", SecurityFixture.Json, Ct))!;
        Assert.Equal(1, preview.RecipientCount);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(DispatchRoute, request with { UserId = outsider.Id }, SecurityFixture.Json, Ct)).StatusCode);
        var first = await client.PostAsJsonAsync(DispatchRoute, request, SecurityFixture.Json, Ct);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var saved = (await first.Content.ReadFromJsonAsync<TimeDispatchResponse>(SecurityFixture.Json, Ct))!;
        var retry = await client.PostAsJsonAsync(DispatchRoute, request, SecurityFixture.Json, Ct);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(saved.Id, (await retry.Content.ReadFromJsonAsync<TimeDispatchResponse>(SecurityFixture.Json, Ct))!.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(DispatchRoute, request with { Message = "Changed" }, SecurityFixture.Json, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync(DispatchRoute, request with { RequestId = Guid.NewGuid() }, SecurityFixture.Json, Ct)).StatusCode);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Set<TimeNotificationDispatch>().CountAsync(x => x.OrganizationId == admin.OrganizationId && x.ActorUserId != null, Ct));
    }

    [Fact]
    public async Task Inbox_receipt_is_not_read_and_foreign_identifiers_cannot_be_modified()
    {
        var owner = await fixture.CreateUserAsync();
        var other = await fixture.CreateUserAsync();
        var ownId = await SeedNotification(owner);
        var foreignId = await SeedNotification(other);
        using var client = await Client(owner);
        var pending = (await client.GetFromJsonAsync<PagedResponse<TimeNotificationResponse>>("/api/v1/me/notifications?pendingOnly=true", SecurityFixture.Json, Ct))!;
        Assert.Contains(pending.Items, x => x.Id == ownId);
        Assert.DoesNotContain(pending.Items, x => x.Id == foreignId);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/me/notifications/received", new ReceiveTimeNotificationsRequest([ownId, foreignId]), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/v1/me/notifications/{foreignId}/read", new { }, Ct)).StatusCode);
        var unread = (await client.GetFromJsonAsync<PagedResponse<TimeNotificationResponse>>("/api/v1/me/notifications?unreadOnly=true", SecurityFixture.Json, Ct))!;
        Assert.Contains(unread.Items, x => x.Id == ownId && x.DeliveredAt != null && x.ReadAt == null);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var foreign = await db.Set<TimeNotification>().SingleAsync(x => x.Id == foreignId, Ct);
        Assert.Null(foreign.DeliveredAt);
        Assert.Null(foreign.ReadAt);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/api/v1/me/notifications/{ownId}/read", new { }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Processor_delivers_explicit_manual_message_even_without_analysis_problem()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var person = await Associate(admin);
        var now = DateTimeOffset.Parse("2026-09-29T14:50:00Z");
        var dispatch = new TimeNotificationDispatch
        {
            OrganizationId = admin.OrganizationId!.Value,
            ActorUserId = admin.Id,
            UserId = admin.Id,
            DeduplicationKey = Guid.NewGuid().ToString(),
            RequestHash = "test",
            Message = "Lunch",
            Period = AnalysisPeriod.Daily,
            CreatedAt = now,
            ToleranceMinutes = 30
        };
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Add(dispatch);
        await db.SaveChangesAsync(Ct);
        var processor = CreateProcessor(db, new FixedClock(now), [new FakeSource(ExternalWorkforceSource.Monday), new FakeSource(ExternalWorkforceSource.VrMais)]);
        await processor.TickAsync(Ct);
        await processor.TickAsync(Ct);
        Assert.Equal(NotificationDispatchStatus.Completed, dispatch.Status);
        Assert.Equal(1, dispatch.RecipientCount);
        var report = Assert.Single(await db.Set<TimeAnalysisReport>().Where(x => x.DispatchId == dispatch.Id).ToListAsync(Ct));
        Assert.Equal(person.Id, report.WorkforcePersonId);
        Assert.Equal("Lunch", (await db.Set<TimeNotification>().SingleAsync(x => x.ReportId == report.Id, Ct)).Message);
        var analysis = System.Text.Json.JsonSerializer.Deserialize<TimeAnalysisResponse>(report.AnalysisJson, SecurityFixture.Json)!;
        Assert.Equal(0L, analysis.DeltaSeconds);
        Assert.Equal(13800L, analysis.VrSeconds);
        Assert.False(analysis.HasIssues);
    }

    [Fact]
    public async Task Removed_person_cannot_refresh_and_receives_no_analysis_or_notice()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var person = await Associate(member);
        var now = DateTimeOffset.Parse("2026-09-29T14:50:00Z");
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.WorkforcePeople.Where(x => x.Id == person.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.IsActive, false), Ct);

        using var memberClient = await Client(member);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await memberClient.PostAsync("/api/v1/me/time-control/refresh", null, Ct)).StatusCode);

        var dispatch = new TimeNotificationDispatch
        {
            OrganizationId = admin.OrganizationId!.Value,
            ActorUserId = admin.Id,
            UserId = member.Id,
            DeduplicationKey = Guid.NewGuid().ToString(),
            RequestHash = "removed-person",
            Message = "Review",
            Period = AnalysisPeriod.Daily,
            CreatedAt = now,
            ToleranceMinutes = 30
        };
        db.Add(dispatch);
        await db.SaveChangesAsync(Ct);
        await CreateProcessor(db, new FixedClock(now),
            [new FakeSource(ExternalWorkforceSource.Monday), new FakeSource(ExternalWorkforceSource.VrMais)]).TickAsync(Ct);
        Assert.Equal(0, dispatch.RecipientCount);
        Assert.False(await db.Set<TimeAnalysisReport>().AnyAsync(x => x.DispatchId == dispatch.Id, Ct));
        Assert.False(await db.Set<TimeNotification>().AnyAsync(x => x.UserId == member.Id, Ct));
    }

    [Fact]
    public async Task Schedule_versions_soft_deletion_and_duplicate_times_preserve_the_global_contract()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        using var client = await Client(admin);
        const string path = "/api/v1/time-control/notification-schedules";
        var request = new TimeScheduleRequest(new TimeOnly(9, 37), " Reminder ", NotificationScheduleKind.EndOfDay, false);
        var created = await client.PostAsJsonAsync(path, request, SecurityFixture.Json, Ct);
        created.EnsureSuccessStatusCode();
        var schedule = (await created.Content.ReadFromJsonAsync<TimeScheduleResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal("Reminder", schedule.Message);
        await AdministrationRegressionTests.AssertProblemAsync(await client.PostAsJsonAsync(path, request, SecurityFixture.Json, Ct),
            HttpStatusCode.Conflict, "schedule_time_conflict");
        await AdministrationRegressionTests.AssertProblemAsync(await client.PatchAsJsonAsync($"{path}/{schedule.Id}",
            request with { Version = Guid.NewGuid() }, SecurityFixture.Json, Ct), HttpStatusCode.Conflict, "configuration_conflict");
        var edited = await client.PatchAsJsonAsync($"{path}/{schedule.Id}", request with
        {
            Version = schedule.Version,
            Message = "Updated"
        }, SecurityFixture.Json, Ct);
        edited.EnsureSuccessStatusCode();
        var updated = (await edited.Content.ReadFromJsonAsync<TimeScheduleResponse>(SecurityFixture.Json, Ct))!;
        Assert.NotEqual(schedule.Version, updated.Version);
        await AdministrationRegressionTests.AssertProblemAsync(await client.DeleteAsync($"{path}/{schedule.Id}?version={schedule.Version}", Ct),
            HttpStatusCode.Conflict, "configuration_conflict");
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{path}/{schedule.Id}?version={updated.Version}", Ct)).StatusCode);
        var schedules = (await client.GetFromJsonAsync<TimeScheduleResponse[]>(path, SecurityFixture.Json, Ct))!;
        Assert.DoesNotContain(schedules, x => x.Id == schedule.Id);
        (await client.PostAsJsonAsync(path, request, SecurityFixture.Json, Ct)).EnsureSuccessStatusCode();
        await AdministrationRegressionTests.AssertProblemAsync(await client.PostAsJsonAsync(path,
            request with { LocalTime = new TimeOnly(9, 38, 1) }, SecurityFixture.Json, Ct), HttpStatusCode.BadRequest, "invalid_schedule");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pending_dispatch_is_rejected_if_organization_or_actor_loses_access(bool suspendOrganization)
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await Associate(admin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.Parse("2026-09-29T14:50:00Z");
        var dispatch = new TimeNotificationDispatch
        {
            OrganizationId = admin.OrganizationId!.Value,
            ActorUserId = admin.Id,
            DeduplicationKey = Guid.NewGuid().ToString(),
            RequestHash = "test",
            Message = "Restricted",
            Period = AnalysisPeriod.Daily,
            CreatedAt = now
        };
        db.Add(dispatch);
        await db.SaveChangesAsync(Ct);
        if (suspendOrganization)
            await db.Organizations.Where(x => x.Id == admin.OrganizationId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, OrganizationStatus.Suspended), Ct);
        else
            await db.Users.Where(x => x.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Role, UserRole.User), Ct);
        await CreateProcessor(db, new FixedClock(now),
            [new FakeSource(ExternalWorkforceSource.Monday), new FakeSource(ExternalWorkforceSource.VrMais)]).TickAsync(Ct);
        Assert.Equal(NotificationDispatchStatus.Failed, dispatch.Status);
        Assert.Equal("dispatch_scope_revoked", dispatch.ErrorCode);
        Assert.False(await db.Set<TimeAnalysisReport>().AnyAsync(x => x.DispatchId == dispatch.Id, Ct));
        Assert.Equal(0, dispatch.RecipientCount);
    }

    private async Task<HttpClient> Client(ApplicationUser user)
    {
        var client = fixture.Client();
        var login = await fixture.LoginAsync(client, user.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return client;
    }

    [Fact]
    public async Task Manual_message_is_delivered_even_when_analysis_source_fails()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await Associate(admin);
        var now = DateTimeOffset.Parse("2026-09-29T14:50:00Z");
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var dispatch = new TimeNotificationDispatch
        {
            OrganizationId = admin.OrganizationId!.Value,
            ActorUserId = admin.Id,
            UserId = admin.Id,
            DeduplicationKey = Guid.NewGuid().ToString(),
            RequestHash = "test",
            Message = "Conferência",
            Period = AnalysisPeriod.Daily,
            CreatedAt = now,
            ToleranceMinutes = 30
        };
        db.Add(dispatch);
        await db.SaveChangesAsync(Ct);
        await CreateProcessor(db, new FixedClock(now),
            [new FakeSource(ExternalWorkforceSource.Monday, fail: true), new FakeSource(ExternalWorkforceSource.VrMais)]).TickAsync(Ct);
        Assert.Equal("analysis_sources_incomplete", dispatch.ErrorCode);
        var report = await db.Set<TimeAnalysisReport>().SingleAsync(x => x.DispatchId == dispatch.Id, Ct);
        var result = System.Text.Json.JsonSerializer.Deserialize<TimeAnalysisResponse>(report.AnalysisJson, SecurityFixture.Json)!;
        Assert.Null(result.DeltaSeconds);
        Assert.Contains(result.Sources, x => x.Source == ExternalWorkforceSource.Monday && x.Status == "incomplete");
        Assert.Equal("Conferência", (await db.Set<TimeNotification>().SingleAsync(x => x.ReportId == report.Id, Ct)).Message);
    }

    [Theory]
    [InlineData("2026-09-26T14:50:00Z")]
    [InlineData("2026-09-27T14:50:00Z")]
    public async Task Weekend_creates_no_report_or_automatic_popup(string instant)
    {
        var user = await fixture.CreateUserAsync();
        await Associate(user);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await db.Set<TimeControlSettings>().SingleAsync(Ct);
        var previous = settings.AutomaticEnabled;
        settings.AutomaticEnabled = true;
        await db.SaveChangesAsync(Ct);
        try
        {
            var processor = CreateProcessor(db, new FixedClock(DateTimeOffset.Parse(instant)),
                [new FakeSource(ExternalWorkforceSource.Monday), new FakeSource(ExternalWorkforceSource.VrMais)]);
            await processor.TickAsync(Ct);
            await processor.TickAsync(Ct);
            var dispatches = await db.Set<TimeNotificationDispatch>().Where(x => x.OrganizationId == user.OrganizationId).ToArrayAsync(Ct);
            Assert.Empty(dispatches);
            Assert.Equal(0, await db.Set<TimeAnalysisReport>().CountAsync(x => x.OrganizationId == user.OrganizationId, Ct));
            Assert.Equal(0, await db.Set<TimeNotification>().CountAsync(x => x.OrganizationId == user.OrganizationId, Ct));
        }
        finally { settings.AutomaticEnabled = previous; await db.SaveChangesAsync(Ct); }
    }

    [Fact]
    public async Task Counting_holiday_creates_no_automatic_dispatch()
    {
        var user = await fixture.CreateUserAsync();
        await Associate(user);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await db.Set<TimeControlSettings>().SingleAsync(Ct);
        var previous = settings.AutomaticEnabled;
        var date = new DateOnly(2026, 9, 29);
        var holiday = new TimeControlHoliday { Date = date, Name = "Teste", Type = "municipal", CountsAsHoliday = true };
        settings.AutomaticEnabled = true;
        db.Add(holiday);
        await db.SaveChangesAsync(Ct);
        try
        {
            await CreateProcessor(db, new FixedClock(DateTimeOffset.Parse("2026-09-29T20:00:00Z")),
                [new FakeSource(ExternalWorkforceSource.Monday), new FakeSource(ExternalWorkforceSource.VrMais)])
                .TickAsync(Ct);
            Assert.False(await db.Set<TimeNotificationDispatch>().AnyAsync(x => x.OrganizationId == user.OrganizationId, Ct));
        }
        finally
        {
            settings.AutomaticEnabled = previous;
            db.Remove(holiday);
            await db.SaveChangesAsync(Ct);
        }
    }

    [Fact]
    public async Task Pj_previous_week_receives_40_hour_notice_without_missing_punch_notice()
    {
        var user = await fixture.CreateUserAsync();
        var person = await Associate(user, EmploymentType.Pj);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await db.Set<TimeControlSettings>().SingleAsync(Ct);
        var oldEnabled = settings.AutomaticEnabled;
        var oldUpdatedAt = settings.UpdatedAt;
        settings.AutomaticEnabled = true;
        settings.UpdatedAt = DateTimeOffset.Parse("2026-09-28T03:00:00Z");
        await db.SaveChangesAsync(Ct);
        try
        {
            var processor = CreateProcessor(db, new FixedClock(DateTimeOffset.Parse("2026-09-28T13:05:00Z")),
                [new PjWeekSource(), new FakeSource(ExternalWorkforceSource.VrMais)]);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await processor.TickAsync(Ct);
                if (await db.Set<TimeNotificationDispatch>().AsNoTracking().AnyAsync(x =>
                    x.OrganizationId == user.OrganizationId && x.Kind == NotificationScheduleKind.PjPreviousWeek &&
                    x.Status != NotificationDispatchStatus.Pending, Ct)) break;
            }
            var dispatch = await db.Set<TimeNotificationDispatch>().SingleOrDefaultAsync(x =>
                x.OrganizationId == user.OrganizationId && x.Kind == NotificationScheduleKind.PjPreviousWeek, Ct);
            var schedules = await db.Set<TimeNotificationSchedule>().ToArrayAsync(Ct);
            Assert.True(dispatch is not null,
                $"PJ dispatch absent: enabled={settings.AutomaticEnabled}, updated={settings.UpdatedAt:O}, " +
                $"personActive={person.IsActive}, schedules={string.Join(',', schedules.Select(x => $"{x.Kind}:{x.IsEnabled}:{x.IsDeleted}:{x.LocalTime}"))}");
            Assert.True(dispatch!.Status == NotificationDispatchStatus.Completed,
                $"PJ dispatch status={dispatch.Status}, error={dispatch.ErrorCode}, recipients={dispatch.RecipientCount}");
            var report = await db.Set<TimeAnalysisReport>().SingleAsync(x => x.DispatchId == dispatch!.Id, Ct);
            Assert.Equal(person.Id, report.WorkforcePersonId);
            var analysis = System.Text.Json.JsonSerializer.Deserialize<TimeAnalysisResponse>(report.AnalysisJson, SecurityFixture.Json)!;
            Assert.True(dispatch.RecipientCount == 1,
                $"PJ: {analysis.From}–{analysis.To}, days={analysis.Days.Count}, monday={analysis.MondaySeconds}, error={dispatch.ErrorCode}, statuses={string.Join(',', analysis.Days.Select(x => x.Status))}");
            var notice = await db.Set<TimeNotification>().SingleAsync(x => x.UserId == user.Id, Ct);
            Assert.Contains("40h", notice.Message);
            Assert.DoesNotContain("ponto", notice.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(EmploymentType.Pj, analysis.EmploymentType);
            Assert.Equal(0, analysis.SemPonto);
            Assert.Equal(30 * 3600, analysis.MondaySeconds);
        }
        finally
        {
            settings.AutomaticEnabled = oldEnabled;
            settings.UpdatedAt = oldUpdatedAt;
            await db.SaveChangesAsync(Ct);
        }
    }

    private async Task<WorkforcePerson> Associate(ApplicationUser user, EmploymentType type = EmploymentType.Clt)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var monday = new ExternalWorkforceIdentity { OrganizationId = user.OrganizationId!.Value, Source = ExternalWorkforceSource.Monday, ExternalId = Guid.NewGuid().ToString(), DisplayName = "Monday" };
        var vr = new ExternalWorkforceIdentity { OrganizationId = user.OrganizationId.Value, Source = ExternalWorkforceSource.VrMais, ExternalId = Guid.NewGuid().ToString(), DisplayName = "VR" };
        var person = new WorkforcePerson
        {
            OrganizationId = user.OrganizationId.Value,
            UserId = user.Id,
            DisplayName = user.DisplayName,
            Email = user.Email!,
            MondayIdentity = monday,
            VrMaisIdentity = type == EmploymentType.Clt ? vr : null!,
            EmploymentType = type,
            CreatedByUserId = user.Id
        };
        db.Add(person);
        await db.SaveChangesAsync(Ct);
        return person;
    }

    [Fact]
    public async Task Concurrent_identical_manual_requests_create_one_dispatch()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await Associate(admin);
        using var client = await Client(admin);
        var request = new SendTimeNotificationRequest(Guid.NewGuid(), admin.Id, "Uma entrega", AnalysisPeriod.Weekly);
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            client.PostAsJsonAsync(DispatchRoute, request, SecurityFixture.Json, Ct)));
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Accepted);
        Assert.Equal(5, responses.Count(x => x.StatusCode == HttpStatusCode.OK));
        var ids = new HashSet<Guid>();
        foreach (var response in responses)
        {
            ids.Add((await response.Content.ReadFromJsonAsync<TimeDispatchResponse>(SecurityFixture.Json, Ct))!.Id);
            response.Dispose();
        }
        Assert.Single(ids);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Morning_schedule_considers_only_yesterday_and_only_notifies_confirmed_errors(bool yesterdayError, int expected)
    {
        var user = await fixture.CreateUserAsync();
        var person = await Associate(user);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await db.Set<TimeControlSettings>().SingleAsync(Ct);
        var oldEnabled = settings.AutomaticEnabled;
        var oldUpdatedAt = settings.UpdatedAt;
        settings.AutomaticEnabled = true;
        settings.UpdatedAt = DateTimeOffset.Parse("2026-09-29T03:00:00Z");
        await db.SaveChangesAsync(Ct);
        try
        {
            var now = DateTimeOffset.Parse("2026-09-29T13:00:00Z");
            var processor = CreateProcessor(db, new FixedClock(now),
                [new MorningSource(ExternalWorkforceSource.Monday, yesterdayError), new MorningSource(ExternalWorkforceSource.VrMais, yesterdayError)]);
            await processor.TickAsync(Ct);
            await processor.TickAsync(Ct);
            var dispatch = await db.Set<TimeNotificationDispatch>().SingleAsync(x => x.OrganizationId == user.OrganizationId && x.Kind == NotificationScheduleKind.PreviousDay, Ct);
            Assert.Equal(expected, dispatch.RecipientCount);
            var report = await db.Set<TimeAnalysisReport>().SingleAsync(x => x.DispatchId == dispatch.Id && x.WorkforcePersonId == person.Id, Ct);
            var result = System.Text.Json.JsonSerializer.Deserialize<TimeAnalysisResponse>(report.AnalysisJson, SecurityFixture.Json)!;
            Assert.Equal(new DateOnly(2026, 9, 28), result.From);
            Assert.Equal(result.From, result.To);
            Assert.Single(result.Days);
            Assert.Equal(expected, await db.Set<TimeNotification>().CountAsync(x => x.ReportId == report.Id, Ct));
        }
        finally
        {
            settings.AutomaticEnabled = oldEnabled;
            settings.UpdatedAt = oldUpdatedAt;
            await db.SaveChangesAsync(Ct);
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Delayed_worker_catches_up_once_but_enabling_after_due_does_not_replay(bool enabledAfterDue, int expected)
    {
        var user = await fixture.CreateUserAsync();
        await Associate(user);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await db.Set<TimeControlSettings>().SingleAsync(Ct);
        var oldEnabled = settings.AutomaticEnabled;
        var oldUpdatedAt = settings.UpdatedAt;
        settings.AutomaticEnabled = true;
        settings.UpdatedAt = DateTimeOffset.Parse(enabledAfterDue ? "2026-09-29T16:00:00Z" : "2026-09-29T03:00:00Z");
        await db.SaveChangesAsync(Ct);
        try
        {
            var processor = CreateProcessor(db, new FixedClock(DateTimeOffset.Parse("2026-09-29T16:10:00Z")),
                [new MorningSource(ExternalWorkforceSource.Monday, true), new MorningSource(ExternalWorkforceSource.VrMais, true)]);
            await processor.TickAsync(Ct);
            await processor.TickAsync(Ct);
            var morning = await db.Set<TimeNotificationDispatch>()
                .Where(x => x.OrganizationId == user.OrganizationId && x.Kind == NotificationScheduleKind.PreviousDay)
                .ToArrayAsync(Ct);
            Assert.Equal(expected, morning.Length);
            if (expected == 1)
                Assert.Equal(DateTimeOffset.Parse("2026-09-29T13:00:00Z"), Assert.Single(morning).CreatedAt);
            else
                Assert.False(await db.Set<TimeNotificationDispatch>().AnyAsync(x => x.OrganizationId == user.OrganizationId && x.ScheduleId != null, Ct));
        }
        finally
        {
            settings.AutomaticEnabled = oldEnabled;
            settings.UpdatedAt = oldUpdatedAt;
            await db.SaveChangesAsync(Ct);
        }
    }

    private async Task<Guid> SeedNotification(ApplicationUser user)
    {
        var person = await Associate(user);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var dispatch = new TimeNotificationDispatch { OrganizationId = user.OrganizationId!.Value, DeduplicationKey = Guid.NewGuid().ToString(), RequestHash = "test", Message = "test", Status = NotificationDispatchStatus.Completed, CreatedAt = DateTimeOffset.UtcNow };
        var report = new TimeAnalysisReport { OrganizationId = user.OrganizationId.Value, DispatchId = dispatch.Id, WorkforcePersonId = person.Id, UserId = user.Id, DisplayName = user.DisplayName, AnalysisJson = "{}", CreatedAt = DateTimeOffset.UtcNow };
        var notification = new TimeNotification { OrganizationId = user.OrganizationId.Value, UserId = user.Id, Report = report, Message = "test", CreatedAt = DateTimeOffset.UtcNow };
        db.Add(dispatch); db.Add(notification);
        await db.SaveChangesAsync(Ct);
        return notification.Id;
    }

    [Fact]
    public async Task Empty_individual_panel_dispatch_keeps_default_criterion_and_consulted_period()
    {
        var now = DateTimeOffset.UtcNow;
        var today = TimeAnalysisEngine.LocalDate(now);
        if (today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var person = await Associate(member);
        using var client = await Client(admin);
        var request = new PanelNotificationRequest(Guid.NewGuid(), EmploymentType.Clt,
            today, today, person.Id, null, null);
        var response = await client.PostAsJsonAsync(DispatchRoute + "/panel-send", request,
            SecurityFixture.Json, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sent = (await response.Content.ReadFromJsonAsync<PanelNoticeSendResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(0, sent.RecipientCount);
        Assert.Equal("divergencia", sent.Criterion);
        var history = (await client.GetFromJsonAsync<PagedResponse<TimeDispatchResponse>>(
            DispatchRoute, SecurityFixture.Json, Ct))!;
        var item = Assert.Single(history.Items, x => x.Id == sent.DispatchId);
        Assert.Empty(item.Recipients);
        Assert.Equal("divergencia", item.PanelCriterion);
        Assert.Equal((today, today), (item.PanelFrom, item.PanelTo));
    }

    [Fact]
    public async Task Read_all_marks_only_own_notifications()
    {
        var owner = await fixture.CreateUserAsync();
        var other = await fixture.CreateUserAsync();
        var ownId = await SeedNotification(owner);
        var foreignId = await SeedNotification(other);
        using var client = await Client(owner);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsync("/api/v1/me/notifications/read-all", null, Ct)).StatusCode);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotNull((await db.Set<TimeNotification>().SingleAsync(x => x.Id == ownId, Ct)).ReadAt);
        Assert.Null((await db.Set<TimeNotification>().SingleAsync(x => x.Id == foreignId, Ct)).ReadAt);
    }

    [Fact]
    public async Task Individual_panel_send_returns_and_records_name_criterion_and_day()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var person = await Associate(member);
        var day = TimeAnalysisEngine.LocalDate(DateTimeOffset.UtcNow).AddDays(-1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || day == new DateOnly(2026, 12, 8))
            day = day.AddDays(-1);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8);
            db.Add(new WorkforceTimeRecord
            {
                OrganizationId = person.OrganizationId, ExternalIdentityId = person.MondayIdentityId,
                Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                WorkDate = day, StartedAt = start, EndedAt = start.AddHours(6),
                DurationSeconds = 21600, State = "closed"
            });
            db.Add(new WorkforceTimeRecord
            {
                OrganizationId = person.OrganizationId, ExternalIdentityId = person.VrMaisIdentityId!.Value,
                Source = ExternalWorkforceSource.VrMais, ExternalKey = Guid.NewGuid().ToString("N"),
                WorkDate = day, DurationSeconds = 28800, State = "reported"
            });
            await db.SaveChangesAsync(Ct);
        }
        using var client = await Client(admin);
        var request = new PanelNotificationRequest(Guid.NewGuid(), EmploymentType.Clt,
            day, day, person.Id, "saldo", null);
        var preview = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-preview", request,
            SecurityFixture.Json, Ct)).Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(1, preview.RecipientCount);
        var sent = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-send", request,
            SecurityFixture.Json, Ct)).Content.ReadFromJsonAsync<PanelNoticeSendResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(1, sent.RecipientCount);
        Assert.Equal(new[] { member.DisplayName }, sent.RecipientNames);
        Assert.Equal("saldo", sent.Criterion);
        Assert.Equal((day, day), (sent.From, sent.To));
        var limited = await client.PostAsJsonAsync(DispatchRoute + "/panel-send",
            request with { RequestId = Guid.NewGuid() }, SecurityFixture.Json, Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using (var error = System.Text.Json.JsonDocument.Parse(await limited.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal("limite_de_envios", error.RootElement.GetProperty("code").GetString());
            Assert.True(error.RootElement.TryGetProperty("retryAt", out _));
        }
        var history = (await client.GetFromJsonAsync<PagedResponse<TimeDispatchResponse>>(
            DispatchRoute, SecurityFixture.Json, Ct))!;
        var item = Assert.Single(history.Items, x => x.Id == sent.DispatchId);
        Assert.Equal(person.Id, item.PanelPersonId);
        Assert.Equal("saldo", item.PanelCriterion);
        Assert.Equal((day, day), (item.PanelFrom, item.PanelTo));
        Assert.Equal(member.DisplayName, Assert.Single(item.Recipients).Name);
    }

    [Fact]
    public async Task Panel_preview_does_not_send_and_send_recalculates_current_index()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var first = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var second = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var pendingUser = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var noAccountUser = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var removedUser = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var firstPerson = await Associate(first);
        var secondPerson = await Associate(second);
        var pendingPerson = await Associate(pendingUser);
        var noAccountPerson = await Associate(noAccountUser);
        var removedPerson = await Associate(removedUser);
        var day = TimeAnalysisEngine.LocalDate(DateTimeOffset.UtcNow).AddDays(-1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(-1);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.WorkforcePeople.Where(x => x.Id == firstPerson.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DisplayName, "André Luiz"), Ct);
            void Add(WorkforcePerson p)
            {
                var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8);
                db.Add(new WorkforceTimeRecord { OrganizationId = p.OrganizationId,
                    ExternalIdentityId = p.MondayIdentityId, Source = ExternalWorkforceSource.Monday,
                    ExternalKey = Guid.NewGuid().ToString(), WorkDate = day, State = "closed",
                    StartedAt = start, EndedAt = start.AddHours(6), DurationSeconds = 6 * 3600 });
                db.Add(new WorkforceTimeRecord { OrganizationId = p.OrganizationId,
                    ExternalIdentityId = p.VrMaisIdentityId!.Value, Source = ExternalWorkforceSource.VrMais,
                    ExternalKey = Guid.NewGuid().ToString(), WorkDate = day, State = "reported",
                    DurationSeconds = 8 * 3600 });
            }
            Add(firstPerson); Add(secondPerson);
            Add(pendingPerson); Add(noAccountPerson); Add(removedPerson);
            await db.WorkforcePeople.Where(x => x.Id == pendingPerson.Id || x.Id == noAccountPerson.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.UserId, (Guid?)null), Ct);
            await db.WorkforcePeople.Where(x => x.Id == removedPerson.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), Ct);
            db.Add(new Invitation
            {
                OrganizationId = admin.OrganizationId!.Value, Email = pendingPerson.Email,
                Role = UserRole.User, CodeHash = "test", WorkforcePersonId = pendingPerson.Id,
                CreatedByUserId = admin.Id, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1)
            });
            await db.SaveChangesAsync(Ct);
        }
        using var client = await Client(admin);
        var request = new PanelNotificationRequest(Guid.NewGuid(), EmploymentType.Clt, day, day,
            null, "divergencia", null);
        var preview = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-preview", request,
            SecurityFixture.Json, Ct)).Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(2, preview.RecipientCount);
        Assert.Equal(2, preview.ExcludedCount);
        Assert.Contains(preview.Excluded, x => x.PersonId == pendingPerson.Id && x.Reason == "convite_pendente");
        Assert.Contains(preview.Excluded, x => x.PersonId == noAccountPerson.Id && x.Reason == "sem_conta");
        Assert.All(preview.Recipients, x => Assert.Contains("2h", x.Message));
        var saldoPreview = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-preview",
            request with { Criterion = "saldo" }, SecurityFixture.Json, Ct))
            .Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(2, saldoPreview.RecipientCount); // Negative balance exceeds 7% in magnitude.
        var singlePreview = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-preview",
            request with { PersonId = firstPerson.Id, Criterion = null, ExtraText = "Conferir lançamento" },
            SecurityFixture.Json, Ct)).Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(1, singlePreview.RecipientCount);
        Assert.Equal(0, singlePreview.ExcludedCount);
        foreach (var (person, reason) in new[]
        {
            (pendingPerson, "convite_pendente"), (noAccountPerson, "sem_conta"), (removedPerson, "removido")
        })
        {
            var individual = await client.PostAsJsonAsync(DispatchRoute + "/panel-preview",
                request with { PersonId = person.Id }, SecurityFixture.Json, Ct);
            Assert.Equal(HttpStatusCode.OK, individual.StatusCode);
            var detail = (await individual.Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
            Assert.Equal(0, detail.RecipientCount);
            Assert.Equal(reason, Assert.Single(detail.Excluded).Reason);
        }
        Assert.Contains("Conferir lançamento", Assert.Single(singlePreview.Recipients).Message);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Set<TimeNotification>().AnyAsync(x => x.OrganizationId == admin.OrganizationId, Ct));
            await db.WorkforceTimeRecords.Where(x => x.ExternalIdentityId == secondPerson.MondayIdentityId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DurationSeconds, 8 * 3600)
                    .SetProperty(x => x.EndedAt, TimeAnalysisEngine.StartOfDay(day).AddHours(16)), Ct);
        }
        var currentPreview = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-preview", request,
            SecurityFixture.Json, Ct)).Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(1, currentPreview.RecipientCount);
        Assert.Equal(firstPerson.Id, Assert.Single(currentPreview.Recipients).PersonId);
        var inside = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-preview",
            request with { PersonId = secondPerson.Id, Criterion = "saldo" }, SecurityFixture.Json, Ct))
            .Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(0, inside.RecipientCount);
        Assert.Equal("dentro_do_indice", Assert.Single(inside.Excluded).Reason);
        var noProblem = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-preview",
            request with { PersonId = secondPerson.Id, Criterion = null }, SecurityFixture.Json, Ct))
            .Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal("dentro_do_indice", Assert.Single(noProblem.Excluded).Reason);
        var sent = await client.PostAsJsonAsync(DispatchRoute + "/panel-send", request, SecurityFixture.Json, Ct);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var response = (await sent.Content.ReadFromJsonAsync<PanelNoticeSendResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(currentPreview.RecipientCount, response.RecipientCount);
        Assert.Equal(currentPreview.ExcludedCount, response.ExcludedCount);
        Assert.Equal(currentPreview.Excluded, response.Excluded);
        Assert.Equal(NotificationDispatchStatus.Completed, response.Status);
        Assert.Equal(new[] { "André Luiz" }, response.RecipientNames);
        Assert.Equal("divergencia", response.Criterion);
        Assert.Equal((day, day), (response.From, response.To));
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.WorkforcePeople.Where(x => x.Id == pendingPerson.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.UserId, pendingUser.Id), Ct);
        }
        var retry = (await (await client.PostAsJsonAsync(DispatchRoute + "/panel-send", request,
            SecurityFixture.Json, Ct)).Content.ReadFromJsonAsync<PanelNoticeSendResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(response.DispatchId, retry.DispatchId);
        Assert.Equal(response.RecipientCount, retry.RecipientCount);
        Assert.Equal(response.ExcludedCount, retry.ExcludedCount);
        Assert.Equal(response.Excluded, retry.Excluded);
        Assert.Equal(NotificationDispatchStatus.Completed, retry.Status);
        var history = (await client.GetFromJsonAsync<PagedResponse<TimeDispatchResponse>>(
            DispatchRoute, SecurityFixture.Json, Ct))!;
        var dispatch = Assert.Single(history.Items, x => x.Id == response.DispatchId);
        Assert.Equal(1, dispatch.RecipientCount);
        Assert.Equal(NotificationDispatchStatus.Completed, dispatch.Status);
        Assert.Equal("divergencia", dispatch.PanelCriterion);
        Assert.Equal((day, day), (dispatch.PanelFrom, dispatch.PanelTo));
        var recipient = Assert.Single(dispatch.Recipients);
        Assert.Equal("André Luiz", recipient.Name);
        Assert.Equal((day, day), (recipient.From, recipient.To));
        Assert.Equal(new[] { day }, recipient.Days);
        Assert.Equal(Assert.Single(currentPreview.Recipients).Message, recipient.Message);
        Assert.NotEqual(default, recipient.CreatedAt);
        Assert.Null(recipient.ReadAt);
        Assert.Null(recipient.DeliveredAt);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var notices = await db.Set<TimeNotification>().Where(x => x.OrganizationId == admin.OrganizationId).ToArrayAsync(Ct);
            Assert.Equal(currentPreview.RecipientCount, notices.Length);
            Assert.Equal(Assert.Single(currentPreview.Recipients).Message, Assert.Single(notices).Message);
            Assert.True(await db.Set<TimeNotification>().AnyAsync(x => x.UserId == first.Id, Ct));
            Assert.False(await db.Set<TimeNotification>().AnyAsync(x => x.UserId == second.Id, Ct));
        }
        using var recipientClient = await Client(first);
        var inbox = (await recipientClient.GetFromJsonAsync<PagedResponse<TimeNotificationResponse>>(
            "/api/v1/me/notifications", SecurityFixture.Json, Ct))!;
        var notice = Assert.Single(inbox.Items);
        Assert.Equal(HttpStatusCode.NoContent, (await recipientClient.PostAsJsonAsync(
            "/api/v1/me/notifications/received", new ReceiveTimeNotificationsRequest([notice.Id]),
            SecurityFixture.Json, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await recipientClient.PostAsync(
            $"/api/v1/me/notifications/{notice.Id}/read", null, Ct)).StatusCode);
        history = (await client.GetFromJsonAsync<PagedResponse<TimeDispatchResponse>>(
            DispatchRoute, SecurityFixture.Json, Ct))!;
        recipient = Assert.Single(Assert.Single(history.Items, x => x.Id == response.DispatchId).Recipients);
        Assert.NotNull(recipient.DeliveredAt);
        Assert.NotNull(recipient.ReadAt);
    }

    private static TimeNotificationProcessor CreateProcessor(AppDbContext db, IClock clock, IEnumerable<IExternalWorkforceTimeSource> sources)
        => new(db, clock, new FreshTimeAnalysisService(clock, sources), new TimeNotificationScheduler(db, clock));

    private sealed class FixedClock(DateTimeOffset now) : IClock { public DateTimeOffset UtcNow => now; }
    private sealed class PjWeekSource : IExternalWorkforceTimeSource
    {
        public ExternalWorkforceSource Source => ExternalWorkforceSource.Monday;
        public Task<ExternalWorkforceTimeSnapshot> FetchAsync(DateOnly from, DateOnly to,
            IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            var records = ids.SelectMany(id => Enumerable.Range(0, 5).Select(offset =>
            {
                var day = from.AddDays(offset);
                var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8);
                return new ExternalWorkforceTimeRecordSnapshot(id, $"{id}:{day}", day,
                    start, start.AddHours(6), 6 * 3600, "closed", null, null, null);
            })).ToArray();
            return Task.FromResult(new ExternalWorkforceTimeSnapshot(from, to, records, true));
        }
    }
    private sealed class MorningSource(ExternalWorkforceSource source, bool error) : IExternalWorkforceTimeSource
    {
        public ExternalWorkforceSource Source => source;
        public Task<ExternalWorkforceTimeSnapshot> FetchAsync(DateOnly from, DateOnly to, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            var records = new List<ExternalWorkforceTimeRecordSnapshot>();
            foreach (var id in ids)
            {
                if (source == ExternalWorkforceSource.Monday)
                    records.Add(new(id, $"{id}:yesterday", from, TimeAnalysisEngine.StartOfDay(from).AddHours(8), TimeAnalysisEngine.StartOfDay(from).AddHours(9), 3600, "closed", null, null, null));
                else
                {
                    records.Add(new(id, $"{id}:yesterday", from, null, null, 3600, "reported", null, null,
                        error ? "{\"timeCards\":[\"08:00\"]}" : "{\"timeCards\":[\"08:00\",\"09:00\"]}"));
                    // Old errors must not leak into yesterday's reminder even if an adapter returns them.
                    records.Add(new(id, $"{id}:old", from.AddDays(-1), null, null, null, "unrecognized", null, null, "{\"timeCards\":[\"08:00\"]}"));
                }
            }
            return Task.FromResult(new ExternalWorkforceTimeSnapshot(from, to, records, true));
        }
    }
    private sealed class FakeSource(ExternalWorkforceSource source, bool fail = false) : IExternalWorkforceTimeSource
    {
        public ExternalWorkforceSource Source => source;
        public Task<ExternalWorkforceTimeSnapshot> FetchAsync(DateOnly from, DateOnly to, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            if (fail) throw new ExternalDirectoryException("source_unavailable", "Test failure");
            var records = new List<ExternalWorkforceTimeRecordSnapshot>();
            foreach (var id in ids)
                for (var day = from; day <= to; day = day.AddDays(1))
                    records.Add(source == ExternalWorkforceSource.Monday
                        ? new(id, $"{id}:{day}", day, TimeAnalysisEngine.StartOfDay(day).AddHours(8), null, 0, "running", null, null, null)
                        : new(id, $"{id}:{day}", day, null, null, 0, "reported", null, null, "{\"timeCards\":[\"08:00\"]}"));
            return Task.FromResult(new ExternalWorkforceTimeSnapshot(from, to, records, true));
        }
    }
}
