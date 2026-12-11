using System.Net;
using System.Net.Http.Json;
using CepApi.Api.Controllers;
using CepApi.Api.Services;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CepApi.IntegrationTests;

public sealed class LimitsPanelTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    [Fact]
    public async Task Personal_and_admin_days_return_only_https_monday_task_links()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var day = new DateOnly(2026, 9, 22);
        string?[] urls = ["https://example.monday.com/boards/123/pulses/456",
            "http://example.monday.com/boards/123", "javascript:alert(1)", null, "https://"];
        Guid personId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var person = new WorkforcePerson
            {
                OrganizationId = admin.OrganizationId!.Value, UserId = member.Id,
                CreatedByUserId = admin.Id, DisplayName = member.DisplayName, Email = member.Email!,
                EmploymentType = EmploymentType.Pj,
                MondayIdentity = new()
                {
                    OrganizationId = admin.OrganizationId.Value, Source = ExternalWorkforceSource.Monday,
                    DisplayName = "Monday links", ExternalId = Guid.NewGuid().ToString("N")
                }
            };
            db.Add(person);
            personId = person.Id;
            for (var i = 0; i < urls.Length; i++)
            {
                var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8 + i);
                db.Add(new WorkforceTimeRecord
                {
                    OrganizationId = person.OrganizationId, ExternalIdentity = person.MondayIdentity,
                    Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = day, State = "closed", StartedAt = start, EndedAt = start.AddHours(1),
                    DurationSeconds = 3600, Title = $"Task {i}", Url = urls[i]
                });
            }
            await db.SaveChangesAsync(ct);
        }
        var range = $"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}";
        using var client = fixture.Client();
        var token = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        var adminDays = (await client.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"/api/v1/organization/time-control/limits-panel/{personId}/days?{range}", SecurityFixture.Json, ct))!;
        token = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        var personalDays = (await client.GetFromJsonAsync<PersonalTimeDaysResponse>(
            $"/api/v1/me/time-control/days?{range}", SecurityFixture.Json, ct))!;
        foreach (var result in new[] { adminDays.Days, personalDays.Days })
        {
            var tasks = Assert.Single(result).MondayTasks;
            Assert.Equal(urls.Length, tasks.Count);
            Assert.Equal(urls[0], tasks[0].Url);
            Assert.All(tasks.Skip(1), task => Assert.Null(task.Url));
        }
    }

    [Fact]
    public async Task Today_pj_tasks_stop_at_cutoff_and_sum_to_day_total()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        // Keep every session inside a known business day, regardless of the wall clock.
        var now = new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);
        var day = TimeAnalysisEngine.LocalDate(now);
        await using var factory = WithPanelClock(now);
        Guid personId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var person = new WorkforcePerson
            {
                OrganizationId = admin.OrganizationId!.Value, CreatedByUserId = admin.Id,
                DisplayName = "PJ hoje", Email = Guid.NewGuid() + "@example.test",
                EmploymentType = EmploymentType.Pj,
                MondayIdentity = new ExternalWorkforceIdentity
                {
                    OrganizationId = admin.OrganizationId.Value, Source = ExternalWorkforceSource.Monday,
                    DisplayName = "PJ hoje", ExternalId = Guid.NewGuid().ToString("N")
                }
            };
            db.Add(person);
            personId = person.Id;
            foreach (var start in new[] { now.AddMinutes(-30), now.AddMinutes(30) })
                db.Add(new WorkforceTimeRecord
                {
                    OrganizationId = person.OrganizationId, ExternalIdentity = person.MondayIdentity,
                    Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = day, State = "closed", StartedAt = start, EndedAt = start.AddHours(1),
                    DurationSeconds = 3600
                });
            db.Add(new WorkforceTimeRecord
            {
                OrganizationId = person.OrganizationId, ExternalIdentity = person.MondayIdentity,
                Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                WorkDate = day, State = "running", StartedAt = now.AddMinutes(-17),
                EndedAt = null, DurationSeconds = null, Title = null
            });
            await db.SaveChangesAsync(ct);
        }
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var token = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        var detail = (await client.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"/api/v1/organization/time-control/limits-panel/{personId}/days?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}",
            SecurityFixture.Json, ct))!;
        var today = Assert.Single(detail.Days);
        Assert.Equal(2, today.MondayTasks.Count);
        Assert.All(today.MondayTasks, task => Assert.True(task.Running));
        Assert.Contains(today.MondayTasks, task => task.EndedAt is null && task.DurationSeconds == 1020);
        Assert.Equal(today.MondaySeconds, today.MondayTasks.Sum(x => x.DurationSeconds));
        Assert.Equal(2820, today.MondaySeconds);
    }

    [Fact]
    public async Task Empty_closed_clt_day_is_rest_in_panel_detail_and_personal_days()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = new DateTimeOffset(2026, 12, 11, 3, 44, 0, TimeSpan.Zero);
        var today = TimeAnalysisEngine.LocalDate(now);
        await using var factory = WithPanelClock(now);
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        Guid personId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var person = new WorkforcePerson
            {
                OrganizationId = admin.OrganizationId!.Value, UserId = member.Id,
                DisplayName = member.DisplayName, Email = member.Email!, CreatedByUserId = admin.Id,
                MondayIdentity = new() { OrganizationId = admin.OrganizationId.Value,
                    Source = ExternalWorkforceSource.Monday, DisplayName = "Monday", ExternalId = Guid.NewGuid().ToString("N") },
                VrMaisIdentity = new() { OrganizationId = admin.OrganizationId.Value,
                    Source = ExternalWorkforceSource.VrMais, DisplayName = "VR", ExternalId = Guid.NewGuid().ToString("N") }
            };
            db.Add(person);
            await db.SaveChangesAsync(ct);
            personId = person.Id;
        }
        var day = today.AddDays(-1);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var person = await db.WorkforcePeople.FindAsync([personId], ct);
            db.WorkforceTimeRecords.Add(new WorkforceTimeRecord
            {
                OrganizationId = admin.OrganizationId!.Value, ExternalIdentityId = person!.VrMaisIdentityId!.Value,
                Source = ExternalWorkforceSource.VrMais, ExternalKey = $"vr:{day:yyyy-MM-dd}",
                WorkDate = day, State = "missing", DurationSeconds = null,
                DetailsJson = "{\"timeCards\":[]}"
            });
            await db.SaveChangesAsync(ct);
        }
        var range = $"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}";
        using var adminClient = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var adminToken = await fixture.LoginAsync(adminClient, admin.Email!);
        adminClient.DefaultRequestHeaders.Authorization = new("Bearer", adminToken.AccessToken);
        var unknown = (await adminClient.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"/api/v1/organization/time-control/limits-panel/{personId}/days?{range}", SecurityFixture.Json, ct))!;
        Assert.Equal("incomplete", Assert.Single(unknown.Days).Status);
        Assert.Null(Assert.Single(unknown.Days).VrSeconds);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WorkforceSyncPersonCoverages.Add(new WorkforceSyncPersonCoverage
            {
                OrganizationId = admin.OrganizationId!.Value, WorkforcePersonId = personId,
                Source = ExternalWorkforceSource.VrMais, CoverageFrom = day, CoverageTo = day,
                CompletedAt = now
            });
            await db.SaveChangesAsync(ct);
        }
        var panel = (await adminClient.GetFromJsonAsync<LimitsPanelResponse>(
            $"/api/v1/organization/time-control/limits-panel?type=clt&{range}", SecurityFixture.Json, ct))!;
        var row = Assert.Single(panel.People);
        Assert.Equal(personId, row.Id);
        Assert.Equal(1, row.Folgas);
        Assert.Equal(0, row.DiasContados);
        Assert.Null(row.MondaySeconds);
        Assert.Null(row.DeltaSeconds);
        var detail = (await adminClient.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"/api/v1/organization/time-control/limits-panel/{personId}/days?{range}", SecurityFixture.Json, ct))!;
        var rest = Assert.Single(detail.Days);
        Assert.Equal("folga", rest.Status);
        Assert.False(rest.Partial);
        Assert.False(rest.Counted);
        Assert.Null(rest.DeltaSeconds);
        Assert.Equal(0, rest.VrSeconds);
        var preview = (await (await adminClient.PostAsJsonAsync(
            "/api/v1/organization/time-control/notification-dispatches/panel-preview",
            new PanelNotificationRequest(Guid.Empty, EmploymentType.Clt, day, day, personId, "divergencia", null),
            SecurityFixture.Json, ct)).Content.ReadFromJsonAsync<PanelNoticePreviewResponse>(SecurityFixture.Json, ct))!;
        Assert.Equal(0, preview.RecipientCount);
        Assert.Equal("sem_problema", Assert.Single(preview.Excluded).Reason);

        using var memberClient = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var memberToken = await fixture.LoginAsync(memberClient, member.Email!);
        memberClient.DefaultRequestHeaders.Authorization = new("Bearer", memberToken.AccessToken);
        var personal = (await memberClient.GetFromJsonAsync<PersonalTimeDaysResponse>(
            $"/api/v1/me/time-control/days?{range}", SecurityFixture.Json, ct))!;
        Assert.Equal("folga", Assert.Single(personal.Days).Status);

        var todayRange = $"from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}";
        var beforeCoverage = (await adminClient.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"/api/v1/organization/time-control/limits-panel/{personId}/days?{todayRange}", SecurityFixture.Json, ct))!;
        Assert.Equal("incomplete", Assert.Single(beforeCoverage.Days).Status);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WorkforceSyncPersonCoverages.Add(new WorkforceSyncPersonCoverage
            {
                OrganizationId = admin.OrganizationId!.Value, WorkforcePersonId = personId,
                Source = ExternalWorkforceSource.VrMais, CoverageFrom = today, CoverageTo = today,
                CompletedAt = now
            });
            await db.SaveChangesAsync(ct);
        }
        var afterCoverage = (await adminClient.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"/api/v1/organization/time-control/limits-panel/{personId}/days?{todayRange}", SecurityFixture.Json, ct))!;
        var todayOpen = Assert.Single(afterCoverage.Days);
        Assert.Equal("incomplete", todayOpen.Status);
        Assert.True(todayOpen.Partial);
        Assert.False(todayOpen.Counted);
        Assert.Null(todayOpen.DeltaSeconds);
        Assert.Equal(0, todayOpen.VrSeconds);
        var personalToday = (await memberClient.GetFromJsonAsync<PersonalTimeDaysResponse>(
            $"/api/v1/me/time-control/days?{todayRange}", SecurityFixture.Json, ct))!;
        Assert.Equal("incomplete", Assert.Single(personalToday.Days).Status);
    }

    private WebApplicationFactory<Program> WithPanelClock(DateTimeOffset now) =>
        fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            // Fix only business calculations; authentication keeps its real UTC clock.
            var clock = new FixedClock(now);
            services.AddControllers().AddControllersAsServices();
            services.RemoveAll<LimitsPanelController>();
            services.AddScoped(provider => new LimitsPanelController(
                provider.GetRequiredService<LimitsPanelService>(), clock));
            services.RemoveAll<PersonalTimeDaysController>();
            services.AddScoped(provider => new PersonalTimeDaysController(
                provider.GetRequiredService<LimitsPanelService>(), clock));
            services.RemoveAll<TimeNotificationDispatchesController>();
            services.AddScoped(provider => new TimeNotificationDispatchesController(
                provider.GetRequiredService<AppDbContext>(), clock,
                provider.GetRequiredService<IAuditService>(), provider.GetRequiredService<LimitsPanelService>()));
        }));

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now.ToUniversalTime();
    }

    [Fact]
    public async Task December_eighth_holiday_is_absent_from_clt_and_pj_detail_and_summary()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var org = admin.OrganizationId!.Value;
        var people = new List<WorkforcePerson>();
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var type in new[] { EmploymentType.Clt, EmploymentType.Pj })
            {
                var person = new WorkforcePerson
                {
                    OrganizationId = org, DisplayName = type.ToString(),
                    Email = Guid.NewGuid().ToString("N") + "@example.test",
                    CreatedByUserId = admin.Id, EmploymentType = type,
                    MondayIdentity = new ExternalWorkforceIdentity
                    {
                        OrganizationId = org, Source = ExternalWorkforceSource.Monday,
                        DisplayName = type.ToString(), ExternalId = Guid.NewGuid().ToString("N")
                    }
                };
                db.Add(person);
                var start = TimeAnalysisEngine.StartOfDay(new DateOnly(2026, 12, 8)).AddHours(8);
                db.Add(new WorkforceTimeRecord
                {
                    OrganizationId = org, ExternalIdentity = person.MondayIdentity,
                    Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = new DateOnly(2026, 12, 8), State = "closed",
                    StartedAt = start, EndedAt = start.AddHours(8), DurationSeconds = 8 * 3600
                });
                people.Add(person);
            }
            await db.SaveChangesAsync(ct);
        }
        using var client = fixture.Client();
        var token = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        foreach (var person in people)
        {
            var detail = (await client.GetFromJsonAsync<LimitsPanelDaysResponse>(
                $"/api/v1/organization/time-control/limits-panel/{person.Id}/days?from=2026-12-08&to=2026-12-08",
                SecurityFixture.Json, ct))!;
            Assert.Empty(detail.Days);
            var panel = (await client.GetFromJsonAsync<LimitsPanelResponse>(
                $"/api/v1/organization/time-control/limits-panel?type={person.EmploymentType.ToString().ToLowerInvariant()}&from=2026-12-08&to=2026-12-08",
                SecurityFixture.Json, ct))!;
            var row = Assert.Single(panel.People);
            Assert.Equal(0, row.DiasContados);
            Assert.Equal(0, row.DiasForaDoLimite);
            Assert.Null(row.SaldoPercentual);
            var history = (await client.GetFromJsonAsync<WorkforceAdminHistoryResponse>(
                $"/api/v1/organization/time-control/history?from=2026-12-08&to=2026-12-08&workforcePersonId={person.Id}",
                SecurityFixture.Json, ct))!;
            var personHistory = Assert.Single(history.People);
            Assert.Empty(personHistory.Records);
            Assert.Empty(personHistory.Days);
        }
    }

    [Fact]
    public async Task Persisted_pj_uses_weekly_and_daily_limits_and_removed_person_is_excluded()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var org = admin.OrganizationId!.Value;
        Guid pjId;
        Guid removedId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var pj = new WorkforcePerson
            {
                OrganizationId = org, DisplayName = "PJ", Email = "pj-" + Guid.NewGuid().ToString("N") + "@example.test",
                CreatedByUserId = admin.Id, EmploymentType = EmploymentType.Pj,
                MondayIdentity = new ExternalWorkforceIdentity
                {
                    OrganizationId = org, Source = ExternalWorkforceSource.Monday,
                    DisplayName = "PJ", ExternalId = Guid.NewGuid().ToString("N")
                }
            };
            var removed = new WorkforcePerson
            {
                OrganizationId = org, DisplayName = "Removed", Email = "removed-" + Guid.NewGuid().ToString("N") + "@example.test",
                CreatedByUserId = admin.Id, IsActive = false,
                MondayIdentity = new ExternalWorkforceIdentity
                {
                    OrganizationId = org, Source = ExternalWorkforceSource.Monday,
                    DisplayName = "Removed", ExternalId = Guid.NewGuid().ToString("N")
                }
            };
            db.AddRange(pj, removed);
            pjId = pj.Id;
            removedId = removed.Id;
            foreach (var (day, hours) in new[] { (21, 7), (22, 9), (24, 7), (25, 11) })
            {
                var start = TimeAnalysisEngine.StartOfDay(new DateOnly(2026, 9, day)).AddHours(8);
                db.WorkforceTimeRecords.Add(new WorkforceTimeRecord
                {
                    OrganizationId = org, ExternalIdentity = pj.MondayIdentity,
                    Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = new DateOnly(2026, 9, day), State = "closed",
                    StartedAt = start, EndedAt = start.AddHours(hours), DurationSeconds = hours * 3600
                });
            }
            await db.SaveChangesAsync(ct);
        }

        using var client = fixture.Client();
        var token = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        var result = (await client.GetFromJsonAsync<LimitsPanelResponse>(
            "/api/v1/organization/time-control/limits-panel?type=pj&from=2026-09-21&to=2026-09-25",
            SecurityFixture.Json, ct))!;
        var person = Assert.Single(result.People);
        Assert.Equal(pjId, person.Id);
        Assert.Equal(40 * 3600, person.MetaSeconds);
        Assert.Null(person.VrSeconds);
        Assert.Equal(1, person.DiasMortos);
        Assert.Equal(2, person.DiasForaDoLimite);
        Assert.Equal(1, person.SemanasForaDoLimite);
        var clt = (await client.GetFromJsonAsync<LimitsPanelResponse>(
            "/api/v1/organization/time-control/limits-panel?type=clt&from=2026-09-21&to=2026-09-25",
            SecurityFixture.Json, ct))!;
        Assert.Empty(clt.People);
        Assert.DoesNotContain(result.People, row => row.Name == "Removed");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(
            $"/api/v1/organization/time-control/limits-panel/{removedId}/days?from=2026-09-21&to=2026-09-25", ct)).StatusCode);
        var detail = (await client.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"/api/v1/organization/time-control/limits-panel/{pjId}/days?from=2026-09-21&to=2026-09-25",
            SecurityFixture.Json, ct))!;
        Assert.Contains(detail.Days, day => day.Day == new DateOnly(2026, 9, 23) && day.Status == "dia_morto");
        Assert.All(detail.Days, day => Assert.Null(day.Vr));
        await using var verificationScope = fixture.Factory.Services.CreateAsyncScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var persisted = await verificationDb.WorkforcePeople.FindAsync([pjId], ct);
        Assert.NotNull(persisted);
        var records = verificationDb.WorkforceTimeRecords.Where(x => x.ExternalIdentityId == persisted.MondayIdentityId).ToArray();
        var analysis = TimeAnalysisEngine.Analyze(new DateOnly(2026, 9, 21), new DateOnly(2026, 9, 25),
            DateTimeOffset.UtcNow, 30, records, true, EmploymentTypeResolver.Resolve(persisted));
        Assert.Equal(40 * 3600, analysis.BaseSeconds);
        Assert.Equal(2, analysis.DiasForaDoLimite);
        Assert.Equal(1, analysis.SemanasForaDoLimite);
    }

    [Fact]
    public async Task Panel_includes_clt_people_once_and_excludes_other_organizations()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var org = admin.OrganizationId!.Value;
        var member = await fixture.CreateUserAsync(organizationId: org);
        var unassigned = await fixture.CreateUserAsync(organizationId: org);
        var outsider = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var today = TimeAnalysisEngine.LocalDate(DateTimeOffset.UtcNow);
        var second = today.AddDays(-1);
        while (second.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) second = second.AddDays(-1);
        var first = second.AddDays(-1);
        while (first.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            first == new DateOnly(2026, 12, 8)) first = first.AddDays(-1);
        Guid personId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            WorkforcePerson Person(Guid userId, string name, Guid organizationId)
            {
                var person = new WorkforcePerson
                {
                    OrganizationId = organizationId, UserId = userId, DisplayName = name,
                    Email = name + "@example.test", CreatedByUserId = userId,
                    MondayIdentity = new() { OrganizationId = organizationId, Source = ExternalWorkforceSource.Monday,
                        DisplayName = name, ExternalId = Guid.NewGuid().ToString("N") },
                    VrMaisIdentity = new() { OrganizationId = organizationId, Source = ExternalWorkforceSource.VrMais,
                        DisplayName = name, ExternalId = Guid.NewGuid().ToString("N") }
                };
                db.Add(person);
                return person;
            }
            void AddDay(WorkforcePerson person, DateOnly day, int mondayHours, int? vrHours)
            {
                var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8);
                db.Add(new WorkforceTimeRecord { OrganizationId = person.OrganizationId,
                    Source = ExternalWorkforceSource.Monday, ExternalIdentity = person.MondayIdentity,
                    ExternalKey = Guid.NewGuid().ToString("N"), WorkDate = day, State = "closed",
                    StartedAt = start, EndedAt = start.AddHours(mondayHours), DurationSeconds = mondayHours * 3600 });
                if (vrHours is { } vr)
                    db.Add(new WorkforceTimeRecord { OrganizationId = person.OrganizationId,
                        Source = ExternalWorkforceSource.VrMais, ExternalIdentity = person.VrMaisIdentity,
                        ExternalKey = Guid.NewGuid().ToString("N"), WorkDate = day, State = "reported",
                        DurationSeconds = vr * 3600 });
            }
            var person = Person(member.Id, "member", org);
            personId = person.Id;
            AddDay(person, first, 6, 8);
            AddDay(person, second, 10, 8);
            var unassignedPerson = Person(unassigned.Id, "unassigned", org);
            AddDay(unassignedPerson, first, 2, null);
            db.WorkforceSyncPersonCoverages.Add(new WorkforceSyncPersonCoverage
            {
                OrganizationId = org, WorkforcePersonId = unassignedPerson.Id,
                Source = ExternalWorkforceSource.VrMais, CoverageFrom = first, CoverageTo = first,
                CompletedAt = DateTimeOffset.UtcNow
            });
            AddDay(Person(outsider.Id, "outside", outsider.OrganizationId!.Value), first, 8, 8);

            await db.SaveChangesAsync(ct);
        }

        using var client = fixture.Client();
        var route = $"/api/v1/organization/time-control/limits-panel?type=clt&from={first:yyyy-MM-dd}&to={second:yyyy-MM-dd}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route, ct)).StatusCode);
        var tokens = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route, ct)).StatusCode);
        tokens = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        var result = (await client.GetFromJsonAsync<LimitsPanelResponse>(route, SecurityFixture.Json, ct))!;
        Assert.Equal(2, result.QuantidadeColaboradores);
        var summary = Assert.Single(result.People, x => x.Id == personId);
        Assert.Equal(16 * 3600, summary.MondaySeconds);
        Assert.Equal(16 * 3600, summary.VrSeconds);
        Assert.Equal(0, summary.DeltaSeconds);
        Assert.Equal(2, summary.DiasContados);
        Assert.Equal(0, summary.SaldoPercentual);
        Assert.Equal(25m, summary.DivergenciaPercentual);
        Assert.True(summary.AcimaDivergencia);
        Assert.Equal(1, result.AcimaDivergencia);
        Assert.Equal(1, Assert.Single(result.People, x => x.Name == "unassigned").SemPonto);
        var daysRoute = $"/api/v1/organization/time-control/limits-panel/{personId}/days?from={first:yyyy-MM-dd}&to={second:yyyy-MM-dd}";
        var days = (await client.GetFromJsonAsync<LimitsPanelDaysResponse>(daysRoute, SecurityFixture.Json, ct))!;
        Assert.Equal(2, days.Days.Count);
        Assert.All(days.Days, day => Assert.Single(day.MondayTasks));
        Assert.All(days.Days, day => Assert.NotNull(day.Vr));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route + "&organizationId=" + outsider.OrganizationId, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/api/v1/organization/time-control/limits-panel?type=clt&from={today.AddDays(-366):yyyy-MM-dd}&to={today:yyyy-MM-dd}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(
            $"/api/v1/organization/time-control/limits-panel?type=clt&from={today.AddDays(-365):yyyy-MM-dd}&to={today:yyyy-MM-dd}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/api/v1/organization/time-control/limits-panel?type=clt&from={today:yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route.Replace("type=clt", "type=other"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + "&sort=unknown", ct)).StatusCode);
        var ascending = (await client.GetFromJsonAsync<LimitsPanelResponse>(route + "&sort=name&dir=asc", SecurityFixture.Json, ct))!;
        Assert.Equal(new[] { "member", "unassigned" }, ascending.People.Select(x => x.Name));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(
            $"/api/v1/organization/time-control/limits-panel/{Guid.NewGuid()}/days?from={first:yyyy-MM-dd}&to={second:yyyy-MM-dd}", ct)).StatusCode);
        var pj = (await client.GetFromJsonAsync<LimitsPanelResponse>(route.Replace("type=clt", "type=pj"), SecurityFixture.Json, ct))!;
        Assert.Empty(pj.People);
        var throughToday = (await client.GetFromJsonAsync<LimitsPanelDaysResponse>(
            daysRoute.Replace($"to={second:yyyy-MM-dd}", $"to={today:yyyy-MM-dd}"), SecurityFixture.Json, ct))!;
        if (today.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            Assert.True(Assert.Single(throughToday.Days, x => x.Day == today).Partial);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(
            $"/api/v1/organization/time-control/hours-summary?from={first:yyyy-MM-dd}&to={second:yyyy-MM-dd}", ct)).StatusCode);

        tokens = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(daysRoute, ct)).StatusCode);
    }
}
