using System.Net;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using CepApi.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class HoursDataCorrectionTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    [Fact]
    public async Task Partial_projection_notices_and_saved_analysis_share_the_authoritative_common_base()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var org = admin.OrganizationId!.Value;
        var users = new List<ApplicationUser>();
        for (var i = 0; i < 5; i++) users.Add(await fixture.CreateUserAsync(organizationId: org));
        var today = TimeAnalysisEngine.LocalDate(DateTimeOffset.UtcNow);
        var monday = today.AddDays(-1);
        while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(-1);
        var tuesday = monday.AddDays(1);
        Guid eligibleId, incompleteId, inactiveId, oddId, inactiveAccountId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            WorkforcePerson Person(int index)
            {
                var person = new WorkforcePerson
                {
                    OrganizationId = org, UserId = users[index].Id, DisplayName = "Synthetic " + index,
                    Email = "synthetic" + index + "@example.test", CreatedByUserId = admin.Id,
                    MondayIdentity = new() { OrganizationId = org, Source = ExternalWorkforceSource.Monday,
                        DisplayName = "Synthetic", ExternalId = Guid.NewGuid().ToString("N") },
                    VrMaisIdentity = new() { OrganizationId = org, Source = ExternalWorkforceSource.VrMais,
                        DisplayName = "Synthetic", ExternalId = Guid.NewGuid().ToString("N") }
                };
                db.Add(person);
                return person;
            }
            void Monday(WorkforcePerson person, DateOnly day, int seconds)
            {
                var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8);
                db.Add(new WorkforceTimeRecord { OrganizationId = org, ExternalIdentity = person.MondayIdentity,
                    Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = day, State = "closed", StartedAt = start, EndedAt = start.AddSeconds(seconds), DurationSeconds = seconds });
            }
            void Vr(WorkforcePerson person, DateOnly day, int? seconds, string state = "reported", string? cards = null)
                => db.Add(new WorkforceTimeRecord { OrganizationId = org, ExternalIdentity = person.VrMaisIdentity,
                    Source = ExternalWorkforceSource.VrMais, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = day, State = state, DurationSeconds = seconds, DetailsJson = cards });
            var eligible = Person(0); eligibleId = eligible.Id;
            Monday(eligible, monday, 8 * 3600); Vr(eligible, monday, 8 * 3600);
            Monday(eligible, tuesday, 3600); Vr(eligible, tuesday, 0, cards: "{\"timeCards\":[]}");
            Vr(eligible, tuesday.AddDays(1), 0, cards: "{\"timeCards\":[]}");
            Vr(eligible, tuesday.AddDays(2), null, "missing");
            Monday(eligible, today, 3600); Vr(eligible, today, 3600);
            var incomplete = Person(1); incompleteId = incomplete.Id;
            Monday(incomplete, monday, 9 * 3600); Vr(incomplete, monday, 8 * 3600);
            Vr(incomplete, tuesday, 8 * 3600);
            var inactive = Person(2); inactiveId = inactive.Id;
            Monday(inactive, monday, 9 * 3600); Vr(inactive, monday, 8 * 3600);
            inactive.VrMaisIdentity.IsActive = false;
            var odd = Person(3); oddId = odd.Id;
            Monday(odd, monday, 9 * 3600); Vr(odd, monday, 8 * 3600);
            Monday(odd, tuesday, 3600); Vr(odd, tuesday, 0, cards: "{\"timeCards\":[\"08:00\"]}");
            var inactiveAccount = Person(4); inactiveAccountId = inactiveAccount.Id;
            Monday(inactiveAccount, monday, 9 * 3600); Vr(inactiveAccount, monday, 8 * 3600);
            var account = await db.Users.SingleAsync(x => x.Id == users[4].Id, ct);
            account.Status = UserStatus.Suspended;
            await db.SaveChangesAsync(ct);
        }
        using var client = fixture.Client();
        var tokens = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        const string route = "/api/v1/organization/time-control/hours-panel";
        var panel = (await client.GetFromJsonAsync<HoursPanelResponse>(
            $"{route}?from={monday:yyyy-MM-dd}&to={today:yyyy-MM-dd}", SecurityFixture.Json, ct))!;
        var eligiblePerson = panel.People.Single(x => x.Id == eligibleId);
        Assert.Equal(12.5m, eligiblePerson.Percentage.BalancePercent);
        Assert.Equal(2, eligiblePerson.Percentage.ComparableDays);
        Assert.Equal(1, eligiblePerson.Percentage.NoActivityDays);
        Assert.True(eligiblePerson.Percentage.UnobservedDays >= 1);
        Assert.Equal(1, eligiblePerson.Percentage.InProgressDays);
        Assert.True(eligiblePerson.Percentage.IsNotificationEligible);
        Assert.Equal(today.AddDays(-1), panel.ClosedThrough);
        var incompletePerson = panel.People.Single(x => x.Id == incompleteId);
        Assert.Equal(12.5m, incompletePerson.Percentage.BalancePercent);
        Assert.False(incompletePerson.Percentage.IsNotificationEligible);
        Assert.Contains("monday_missing", incompletePerson.Percentage.Reasons);
        Assert.Equal(16 * 3600, incompletePerson.Totals.VrSeconds);
        Assert.Equal(8 * 3600, incompletePerson.Totals.ComparableVrSeconds);
        var inactivePerson = panel.People.Single(x => x.Id == inactiveId);
        Assert.Equal(12.5m, inactivePerson.Percentage.BalancePercent);
        Assert.Contains("inactive_profile", inactivePerson.Percentage.NotificationBlockReasons);
        Assert.Contains("odd_punches", panel.People.Single(x => x.Id == oddId).Percentage.Reasons);
        Assert.Contains("inactive_account", panel.People.Single(x => x.Id == inactiveAccountId).Percentage.NotificationBlockReasons);
        var request = new HoursPanelNoticeRequest(Guid.NewGuid(), monday, today, "balance");
        var previewResponse = await client.PostAsJsonAsync(route + "/preview", request, SecurityFixture.Json, ct);
        var preview = (await previewResponse.Content.ReadFromJsonAsync<HoursPanelPreview>(SecurityFixture.Json, ct))!;
        Assert.Equal(eligibleId, Assert.Single(preview.Recipients).PersonId);
        Assert.Contains(preview.Exclusions, x => x.PersonId == incompleteId && x.Reasons.Contains("incomplete_activity"));
        var todayPreview = await client.PostAsJsonAsync(route + "/preview", request with { Day = today }, SecurityFixture.Json, ct);
        var todayData = (await todayPreview.Content.ReadFromJsonAsync<HoursPanelPreview>(SecurityFixture.Json, ct))!;
        Assert.Empty(todayData.Recipients);
        Assert.All(todayData.Exclusions, x => Assert.DoesNotContain("below_limit", x.Reasons));
        var zeroPreview = await client.PostAsJsonAsync(route + "/preview", request with { Day = tuesday }, SecurityFixture.Json, ct);
        var zeroData = (await zeroPreview.Content.ReadFromJsonAsync<HoursPanelPreview>(SecurityFixture.Json, ct))!;
        var zeroExclusion = zeroData.Exclusions.Single(x => x.PersonId == eligibleId);
        Assert.Contains("zero_base", zeroExclusion.Reasons);
        Assert.DoesNotContain("below_limit", zeroExclusion.Reasons);
        var dailyPreview = await client.PostAsJsonAsync(route + "/preview", request with { Day = monday }, SecurityFixture.Json, ct);
        var daily = (await dailyPreview.Content.ReadFromJsonAsync<HoursPanelPreview>(SecurityFixture.Json, ct))!;
        Assert.Contains(daily.Recipients, x => x.PersonId == incompleteId);
        Assert.Contains(daily.Recipients, x => x.PersonId == oddId);
        Assert.DoesNotContain(daily.Recipients, x => x.PersonId == inactiveId || x.PersonId == inactiveAccountId);
        var sent = await client.PostAsJsonAsync(route + "/send", request, SecurityFixture.Json, ct);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var dispatch = (await sent.Content.ReadFromJsonAsync<HoursPanelSent>(SecurityFixture.Json, ct))!;
        await using var check = fixture.Factory.Services.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await checkDb.Set<TimeAnalysisReport>().SingleAsync(x => x.DispatchId == dispatch.Id, ct);
        var analysis = TimeAnalysisJson.Read(saved.AnalysisJson);
        Assert.Equal(2, analysis.Days.Count);
        Assert.Equal(9 * 3600, analysis.MondaySeconds);
        Assert.Equal(8 * 3600, analysis.VrSeconds);
        Assert.Equal(3600, analysis.DeltaSeconds);
        Assert.Equal(12.5m, analysis.PercentageAssessment!.ValuePercent);
        Assert.Equal(analysis.MondaySeconds - analysis.VrSeconds, analysis.DeltaSeconds);
    }
}
