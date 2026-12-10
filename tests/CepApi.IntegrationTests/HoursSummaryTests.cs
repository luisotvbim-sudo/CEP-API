using System.Net;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class HoursSummaryTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    [Fact]
    public async Task Persisted_pj_uses_weekly_and_daily_limits_and_dead_day_while_removed_person_is_excluded()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var org = admin.OrganizationId!.Value;
        Guid pjId;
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
        var result = (await client.GetFromJsonAsync<HoursSummaryResponse>(
            "/api/v1/organization/time-control/hours-summary?from=2026-09-21&to=2026-09-25",
            SecurityFixture.Json, ct))!;
        var person = Assert.Single(result.People);
        Assert.Equal(pjId, person.Id);
        Assert.Equal(40 * 3600, person.Totals.BaseSeconds);
        Assert.Equal(1, person.Totals.DiasMortos);
        Assert.Equal(2, person.Totals.DiasForaDoLimite);
        Assert.Contains(person.Days, day => day.Day == new DateOnly(2026, 9, 23) && day.Status == "dia_morto");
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
    public async Task Organization_summary_includes_each_person_once_and_excludes_other_organizations()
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
        while (first.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) first = first.AddDays(-1);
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
            AddDay(person, first, 8, 7);
            AddDay(person, second, 6, 7);
            AddDay(Person(unassigned.Id, "unassigned", org), first, 2, null);
            AddDay(Person(outsider.Id, "outside", outsider.OrganizationId!.Value), first, 8, 8);

            await db.SaveChangesAsync(ct);
        }

        using var client = fixture.Client();
        var route = $"/api/v1/organization/time-control/hours-summary?from={first:yyyy-MM-dd}&to={second:yyyy-MM-dd}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route, ct)).StatusCode);
        var tokens = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route, ct)).StatusCode);
        tokens = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        var result = (await client.GetFromJsonAsync<HoursSummaryResponse>(route, SecurityFixture.Json, ct))!;
        Assert.Equal(2, result.People.Count);
        var summary = Assert.Single(result.People, x => x.Id == personId);
        Assert.Equal(14 * 3600, summary.Totals.MondaySeconds);
        Assert.Equal(0, summary.Totals.DeltaSeconds);
        Assert.Equal(2 * 3600, summary.Totals.AbsoluteDivergenceSeconds);
        Assert.Equal(14 * 3600, result.Organization.MondaySeconds);
        Assert.Equal(1, result.Organization.SemPonto);
        Assert.Equal(14 * 3600, result.Organization.VrSeconds);
        Assert.Equal(0, result.Organization.DeltaSeconds);
        Assert.Equal(2, result.Organization.ComparableDays);
        Assert.Equal(4, result.Organization.PersonDays);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route + "&organizationId=" + outsider.OrganizationId, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/api/v1/organization/time-control/hours-summary?from={today.AddDays(-90):yyyy-MM-dd}&to={today:yyyy-MM-dd}", ct)).StatusCode);

        tokens = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route, ct)).StatusCode);
    }
}
