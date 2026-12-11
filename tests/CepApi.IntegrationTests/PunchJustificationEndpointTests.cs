using System.Net;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class PunchJustificationEndpointTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    [Fact]
    public async Task Personal_routes_enforce_identity_type_limits_and_admin_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var pj = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        var outsider = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        Guid personId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            WorkforcePerson Person(Guid userId, EmploymentType type)
            {
                var person = new WorkforcePerson
                {
                    OrganizationId = admin.OrganizationId!.Value, UserId = userId,
                    DisplayName = "Fictício", Email = $"{userId:N}@example.test",
                    CreatedByUserId = admin.Id, EmploymentType = type,
                    MondayIdentity = new() { OrganizationId = admin.OrganizationId.Value,
                        Source = ExternalWorkforceSource.Monday, DisplayName = "Fictício",
                        ExternalId = Guid.NewGuid().ToString("N") }
                };
                if (type == EmploymentType.Clt)
                    person.VrMaisIdentity = new() { OrganizationId = admin.OrganizationId.Value,
                        Source = ExternalWorkforceSource.VrMais, DisplayName = "Fictício",
                        ExternalId = Guid.NewGuid().ToString("N") };
                db.Add(person);
                return person;
            }
            personId = Person(member.Id, EmploymentType.Clt).Id;
            Person(pj.Id, EmploymentType.Pj);
            Person(outsider.Id, EmploymentType.Clt);
            await db.SaveChangesAsync(ct);
        }
        var today = TimeAnalysisEngine.LocalDate(DateTimeOffset.UtcNow);
        DateOnly day;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var holidays = await db.Set<TimeControlHoliday>().AsNoTracking()
                .Where(x => x.CountsAsHoliday).Select(x => x.Date).ToArrayAsync(ct);
            day = WorkforceHistoryPolicy.IncludePreviousBusinessDay((today, today), holidays).From;
        }
        Assert.InRange(day, today.AddDays(-6), today.AddDays(-1));
        var basePath = "/api/v1/me/time-control/punch-justifications";
        using var client = fixture.Client();
        async Task Login(string email)
        {
            var token = await fixture.LoginAsync(client, email);
            client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        }
        await Login(member.Email!);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(basePath,
            new CreatePunchJustificationRequest(today.AddDays(1), "08:00"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(basePath,
            new CreatePunchJustificationRequest(day, "8:00"), ct)).StatusCode);
        var created = await client.PostAsJsonAsync(basePath,
            new CreatePunchJustificationRequest(day, "08:00"), ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var item = (await created.Content.ReadFromJsonAsync<PunchJustificationResponse>(SecurityFixture.Json, ct))!;
        Assert.Equal("pendente", item.State);
        Assert.Equal(item.CreatedAt.AddHours(48), item.ExpiraEm);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(basePath,
            new CreatePunchJustificationRequest(day, "08:00"), ct)).StatusCode);
        for (var hour = 9; hour <= 11; hour++)
            Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(basePath,
                new CreatePunchJustificationRequest(day, $"{hour:00}:00"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(basePath,
            new CreatePunchJustificationRequest(day, "12:00"), ct)).StatusCode);
        var mine = (await client.GetFromJsonAsync<PunchJustificationResponse[]>(basePath,
            SecurityFixture.Json, ct))!;
        Assert.Equal(4, mine.Length);
        var days = (await client.GetFromJsonAsync<PersonalTimeDaysResponse>(
            $"/api/v1/me/time-control/days?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}",
            SecurityFixture.Json, ct))!;
        Assert.Equal(personId, days.PersonId);
        Assert.All(days.Days, value => Assert.Equal(1800, value.ToleranceSeconds));
        var justifiedDay = Assert.Single(days.Days);
        Assert.Equal(7200, justifiedDay.VrSeconds);
        Assert.All(justifiedDay.Vr!.Details!, punch => Assert.True(punch.Justified));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/api/v1/me/time-control/days?from={day.AddDays(-31):yyyy-MM-dd}&to={day:yyyy-MM-dd}", ct)).StatusCode);
        await Login(outsider.Email!);
        Assert.Empty((await client.GetFromJsonAsync<PunchJustificationResponse[]>(basePath,
            SecurityFixture.Json, ct))!);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(basePath + "/" + item.Id, ct)).StatusCode);
        await Login(pj.Email!);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(basePath,
            new CreatePunchJustificationRequest(day, "08:00"), ct)).StatusCode);
        var pjDays = (await client.GetFromJsonAsync<PersonalTimeDaysResponse>(
            "/api/v1/me/time-control/days", SecurityFixture.Json, ct))!;
        Assert.Equal(144000, pjDays.Week.MetaSeconds);
        Assert.Null(pjDays.Week.VrSeconds);
        await Login(admin.Email!);
        var adminPath = $"/api/v1/organization/time-control/punch-justifications?personId={personId}&from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}";
        Assert.Equal(4, (await client.GetFromJsonAsync<PunchJustificationResponse[]>(adminPath,
            SecurityFixture.Json, ct))!.Length);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(new TimeControlHoliday
            {
                Date = day, Name = "Feriado de teste", Type = "municipal", CountsAsHoliday = true
            });
            await db.SaveChangesAsync(ct);
        }
        Assert.Empty((await client.GetFromJsonAsync<PunchJustificationResponse[]>(adminPath,
            SecurityFixture.Json, ct))!);
        await Login(member.Email!);
        Assert.Empty((await client.GetFromJsonAsync<PunchJustificationResponse[]>(basePath,
            SecurityFixture.Json, ct))!);
        Assert.Empty((await client.GetFromJsonAsync<PersonalTimeDaysResponse>(
            $"/api/v1/me/time-control/days?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}",
            SecurityFixture.Json, ct))!.Days);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(basePath,
            new CreatePunchJustificationRequest(day, "12:00"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(adminPath, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(basePath + "/" + item.Id, ct)).StatusCode);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var person = await db.WorkforcePeople.SingleAsync(x => x.Id == personId, ct);
            person.IsActive = false;
            await db.SaveChangesAsync(ct);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(basePath, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/me/time-control/days", ct)).StatusCode);
    }
}
