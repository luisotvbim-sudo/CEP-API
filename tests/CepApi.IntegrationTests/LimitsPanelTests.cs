using System.Net;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class LimitsPanelTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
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
            AddDay(person, first, 6, 8);
            AddDay(person, second, 10, 8);
            AddDay(Person(unassigned.Id, "unassigned", org), first, 2, null);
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
        Assert.Empty(pj.People); // T2 supplies the persisted employment type in the join.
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
