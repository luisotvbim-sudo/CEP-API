using System.Net;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class HoursDataIndependentQaEndpointTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    [Fact]
    public async Task Independent_common_base_team_boundary_and_dispatch_snapshot_remain_consistent()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var org = admin.OrganizationId!.Value;
        var member = await fixture.CreateUserAsync(organizationId: org);
        var gapUser = await fixture.CreateUserAsync(organizationId: org);
        var inactiveUser = await fixture.CreateUserAsync(organizationId: org);
        var outsider = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var today = TimeAnalysisEngine.LocalDate(DateTimeOffset.UtcNow);
        var second = today.AddDays(-1);
        while (second.DayOfWeek != DayOfWeek.Thursday) second = second.AddDays(-1);
        var first = second.AddDays(-1);
        Guid eligibleId, gapId, inactiveId, teamId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            WorkforcePerson Person(Guid user, Guid organization, string label)
            {
                var p = new WorkforcePerson { OrganizationId = organization, UserId = user,
                    DisplayName = label, Email = label + "@example.test", CreatedByUserId = user,
                    MondayIdentity = new() { OrganizationId = organization, Source = ExternalWorkforceSource.Monday,
                        DisplayName = label, ExternalId = Guid.NewGuid().ToString("N") },
                    VrMaisIdentity = new() { OrganizationId = organization, Source = ExternalWorkforceSource.VrMais,
                        DisplayName = label, ExternalId = Guid.NewGuid().ToString("N") } };
                db.Add(p);
                return p;
            }
            void Rows(WorkforcePerson p, DateOnly day, int? mondayHours, int vrHours)
            {
                if (mondayHours is { } hours)
                {
                    var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8);
                    db.Add(new WorkforceTimeRecord { OrganizationId = p.OrganizationId, ExternalIdentity = p.MondayIdentity,
                        Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                        WorkDate = day, State = "closed", StartedAt = start, EndedAt = start.AddHours(hours),
                        DurationSeconds = hours * 3600 });
                }
                db.Add(new WorkforceTimeRecord { OrganizationId = p.OrganizationId, ExternalIdentity = p.VrMaisIdentity,
                    Source = ExternalWorkforceSource.VrMais, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = day, State = "reported", DurationSeconds = vrHours * 3600, DetailsJson = "{\"timeCards\":[]}" });
            }
            var eligible = Person(member.Id, org, "qa-eligible"); eligibleId = eligible.Id;
            Rows(eligible, first, 8, 8); Rows(eligible, second, 2, 0);
            var gap = Person(gapUser.Id, org, "qa-gap"); gapId = gap.Id;
            Rows(gap, first, 9, 8); Rows(gap, second, null, 8);
            var inactive = Person(inactiveUser.Id, org, "qa-inactive"); inactiveId = inactive.Id;
            Rows(inactive, first, 9, 8); inactive.VrMaisIdentity.IsActive = false;
            Rows(Person(outsider.Id, outsider.OrganizationId!.Value, "qa-outside"), first, 9, 8);
            var team = new WorkforceTeam { OrganizationId = org, Name = "QA current", NormalizedName = "QA CURRENT" };
            var other = new WorkforceTeam { OrganizationId = org, Name = "QA overlapping", NormalizedName = "QA OVERLAPPING" };
            db.AddRange(team, other); teamId = team.Id;
            foreach (var role in new[] { TeamAssignmentRole.Member, TeamAssignmentRole.Manager })
                db.Add(new TeamAssignment { Team = team, UserId = member.Id, Role = role,
                    EffectiveFrom = second, CreatedByUserId = admin.Id });
            db.Add(new TeamAssignment { Team = other, UserId = member.Id, Role = TeamAssignmentRole.Member,
                EffectiveFrom = first, CreatedByUserId = admin.Id });
            await db.SaveChangesAsync(ct);
        }
        using var client = fixture.Client();
        var tokens = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        const string panelRoute = "/api/v1/organization/time-control/hours-panel";
        var query = $"?from={first:yyyy-MM-dd}&to={second:yyyy-MM-dd}";
        var panel = (await client.GetFromJsonAsync<HoursPanelResponse>(panelRoute + query, SecurityFixture.Json, ct))!;
        Assert.Equal(3, panel.People.Count);
        var good = panel.People.Single(x => x.Id == eligibleId);
        Assert.Equal(25m, good.Percentage.BalancePercent);
        Assert.Equal(2, good.Percentage.ComparableDays);
        Assert.True(good.Percentage.IsNotificationEligible);
        var gapPerson = panel.People.Single(x => x.Id == gapId);
        Assert.Equal(12.5m, gapPerson.Percentage.BalancePercent);
        Assert.False(gapPerson.Percentage.IsNotificationEligible);
        Assert.Equal(16 * 3600, gapPerson.Totals.VrSeconds);
        Assert.Equal(8 * 3600, gapPerson.Totals.ComparableVrSeconds);
        Assert.Equal(12.5m, panel.People.Single(x => x.Id == inactiveId).Percentage.BalancePercent);
        var summary = (await client.GetFromJsonAsync<HoursSummaryResponse>(
            "/api/v1/organization/time-control/hours-summary" + query, SecurityFixture.Json, ct))!;
        Assert.Equal(28 * 3600, summary.Organization.ComparableMondaySeconds);
        Assert.Equal(24 * 3600, summary.Organization.ComparableVrSeconds);
        Assert.Equal(4 * 3600, summary.Organization.DeltaSeconds);
        Assert.Equal(4, summary.Organization.ComparableDays);
        var selectedTeam = summary.Teams.Single(x => x.Id == teamId);
        Assert.Equal(2 * 3600, selectedTeam.Totals.ComparableMondaySeconds);
        Assert.Equal(0, selectedTeam.Totals.ComparableVrSeconds);
        Assert.Equal(second, Assert.Single(Assert.Single(selectedTeam.Members).Days));
        var request = new HoursPanelNoticeRequest(Guid.NewGuid(), first, second, "divergence");
        async Task<HoursPanelPreview> Preview(HoursPanelNoticeRequest r) =>
            (await (await client.PostAsJsonAsync(panelRoute + "/preview", r, SecurityFixture.Json, ct))
                .Content.ReadFromJsonAsync<HoursPanelPreview>(SecurityFixture.Json, ct))!;
        var preview = await Preview(request);
        Assert.Equal(eligibleId, Assert.Single(preview.Recipients).PersonId);
        Assert.Contains(preview.Exclusions, x => x.PersonId == gapId && x.Reasons.Contains("incomplete_activity"));
        Assert.Contains(preview.Exclusions, x => x.PersonId == inactiveId && x.Reasons.Contains("inactive_profile"));
        Assert.Equal(gapId, Assert.Single((await Preview(request with { Day = first })).Recipients).PersonId);
        var zeroBase = (await Preview(request with { Day = second })).Exclusions.Single(x => x.PersonId == eligibleId);
        Assert.Contains("zero_base", zeroBase.Reasons);
        Assert.DoesNotContain("below_limit", zeroBase.Reasons);
        var sentResponse = await client.PostAsJsonAsync(panelRoute + "/send", request, SecurityFixture.Json, ct);
        Assert.Equal(HttpStatusCode.OK, sentResponse.StatusCode);
        var sent = (await sentResponse.Content.ReadFromJsonAsync<HoursPanelSent>(SecurityFixture.Json, ct))!;
        Assert.Equal(1, sent.RecipientCount);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var report = await db.Set<TimeAnalysisReport>().SingleAsync(x => x.DispatchId == sent.Id, ct);
            var analysis = TimeAnalysisJson.Read(report.AnalysisJson);
            Assert.Equal(2, analysis.Days.Count);
            Assert.Equal(10 * 3600, analysis.MondaySeconds);
            Assert.Equal(8 * 3600, analysis.VrSeconds);
            Assert.Equal(2 * 3600, analysis.DeltaSeconds);
            Assert.Equal(25m, analysis.PercentageAssessment!.ValuePercent);
            Assert.Equal(8 * 3600, analysis.PercentageAssessment.BaseSeconds);
            Assert.Single(await db.Set<TimeNotification>().Where(x => x.Report.DispatchId == sent.Id).ToListAsync(ct));
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(panelRoute + query + "&organizationId=" + outsider.OrganizationId, ct)).StatusCode);
        tokens = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(panelRoute + query, ct)).StatusCode);
        var ownTeam = (await client.GetFromJsonAsync<HoursTeamSummaryResponse>(
            $"/api/v1/organization/time-control/teams/{teamId}/hours-summary" + query, SecurityFixture.Json, ct))!;
        Assert.Equal(second, Assert.Single(Assert.Single(ownTeam.People).Days).Day);
    }
}
