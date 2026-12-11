using System.Net.Http.Json;
using System.Text.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class LimitsPanelSummaryTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    [Fact]
    public async Task Summary_uses_panel_effective_days_for_clt_and_pj_and_documents_nullable_hours()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var org = admin.OrganizationId!.Value;
        var now = DateTimeOffset.UtcNow;
        Guid cltId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            WorkforcePerson Person(EmploymentType type) => new()
            {
                OrganizationId = org, CreatedByUserId = admin.Id, EmploymentType = type,
                DisplayName = type.ToString(), Email = Guid.NewGuid() + "@example.test",
                MondayIdentity = new() { OrganizationId = org, Source = ExternalWorkforceSource.Monday,
                    DisplayName = "Monday", ExternalId = Guid.NewGuid().ToString("N") },
                VrMaisIdentity = type != EmploymentType.Clt ? null! : new()
                { OrganizationId = org, Source = ExternalWorkforceSource.VrMais, DisplayName = "VR",
                    ExternalId = Guid.NewGuid().ToString("N") }
            };
            void Monday(WorkforcePerson person, int day, int hours)
            {
                var date = new DateOnly(2026, 9, day);
                var start = TimeAnalysisEngine.StartOfDay(date).AddHours(3);
                db.Add(new WorkforceTimeRecord { OrganizationId = org, ExternalIdentity = person.MondayIdentity,
                    Source = ExternalWorkforceSource.Monday, ExternalKey = Guid.NewGuid().ToString("N"),
                    WorkDate = date, State = "closed", StartedAt = start, EndedAt = start.AddHours(hours),
                    DurationSeconds = hours * 3600 });
            }
            var clt = Person(EmploymentType.Clt);
            var pj = Person(EmploymentType.Pj);
            cltId = clt.Id;
            db.AddRange(clt, pj);
            db.Add(new TimeControlHoliday { Date = new(2026, 9, 23), Name = "Feriado de teste",
                Type = "municipal", CountsAsHoliday = true });
            Monday(clt, 21, 6);
            Monday(clt, 22, 2);
            Monday(clt, 23, 20);
            Monday(clt, 24, 3);
            Monday(clt, 26, 20);
            db.Add(new WorkforceTimeRecord { OrganizationId = org, ExternalIdentity = clt.VrMaisIdentity!,
                Source = ExternalWorkforceSource.VrMais, ExternalKey = Guid.NewGuid().ToString("N"),
                WorkDate = new(2026, 9, 21), State = "reported", DurationSeconds = 8 * 3600 });
            foreach (var hour in new[] { 8, 10 })
                db.Add(new PunchJustification { OrganizationId = org, WorkforcePersonId = clt.Id,
                    UserId = admin.Id, Date = new(2026, 9, 22), Time = new(hour, 0),
                    CreatedAt = now.AddHours(-1), ExpiresAt = now.AddHours(47) });
            db.Add(new WorkforceSyncPersonCoverage { OrganizationId = org, WorkforcePersonId = clt.Id,
                Source = ExternalWorkforceSource.VrMais, CoverageFrom = new(2026, 9, 25),
                CoverageTo = new(2026, 9, 25), CompletedAt = now });
            Monday(pj, 21, 7);
            Monday(pj, 22, 9);
            Monday(pj, 23, 20);
            Monday(pj, 25, 8);
            await db.SaveChangesAsync(ct);
        }

        using var client = fixture.Client();
        var token = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        const string range = "from=2026-09-21&to=2026-09-27";
        const string route = "/api/v1/organization/time-control/limits-panel";
        var cltPanel = (await client.GetFromJsonAsync<LimitsPanelResponse>(
            $"{route}?type=clt&{range}", SecurityFixture.Json, ct))!;
        var cltSummary = cltPanel.Summary;
        Assert.Equal(3, cltSummary.PersonDays);
        Assert.Equal(3, cltSummary.MondayDays);
        Assert.Equal(2, cltSummary.VrDays);
        Assert.Equal(11 * 3600, cltSummary.MondaySeconds);
        Assert.Equal(10 * 3600, cltSummary.VrSeconds);
        Assert.Null(cltSummary.MetaSeconds);
        Assert.Equal(2, cltSummary.ComparableDays);
        Assert.Equal(1, cltSummary.NonComparableDays);
        Assert.Equal(-2 * 3600, cltSummary.DeltaSeconds);
        Assert.Equal(2 * 3600, cltSummary.AbsoluteDivergenceSeconds);
        Assert.Equal(1, cltSummary.AboveToleranceDays);
        var cltRow = Assert.Single(cltPanel.People);
        Assert.Equal(cltRow.DeltaSeconds, cltSummary.DeltaSeconds);
        Assert.Equal(cltRow.DiasContados, cltSummary.ComparableDays);
        Assert.Equal(cltRow.DiasForaDoLimite, cltSummary.AboveToleranceDays);
        Assert.Equal(8 * 3600, cltRow.MondaySeconds);
        var detail = (await client.GetFromJsonAsync<LimitsPanelDaysResponse>(
            $"{route}/{cltId}/days?{range}", SecurityFixture.Json, ct))!;
        Assert.Equal(cltSummary.MondaySeconds, detail.Days.Where(x => x.Status != "folga").Sum(x => x.MondaySeconds));
        Assert.Equal(2 * 3600, Assert.Single(detail.Days, x => x.Day.Day == 22).VrSeconds);

        var pjPanel = (await client.GetFromJsonAsync<LimitsPanelResponse>(
            $"{route}?type=pj&{range}", SecurityFixture.Json, ct))!;
        Assert.Equal(4, pjPanel.Summary.PersonDays);
        Assert.Equal(4, pjPanel.Summary.ComparableDays);
        Assert.Equal(0, pjPanel.Summary.NonComparableDays);
        Assert.Equal(24 * 3600, pjPanel.Summary.MondaySeconds);
        Assert.Equal(32 * 3600, pjPanel.Summary.MetaSeconds);
        Assert.Null(pjPanel.Summary.VrSeconds);
        Assert.Equal(0, pjPanel.Summary.VrDays);
        Assert.Equal(-8 * 3600, pjPanel.Summary.DeltaSeconds);
        Assert.Equal(10 * 3600, pjPanel.Summary.AbsoluteDivergenceSeconds);
        Assert.Equal(1, pjPanel.Summary.AboveToleranceDays);
        Assert.Equal(pjPanel.Summary.MetaSeconds, Assert.Single(pjPanel.People).MetaSeconds);

        using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json", ct));
        var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.Contains("summary", schemas.GetProperty("LimitsPanelResponse").GetProperty("required")
            .EnumerateArray().Select(x => x.GetString()));
        var schema = schemas.GetProperty("LimitsPanelSummaryResponse");
        Assert.Equal(12, schema.GetProperty("required").GetArrayLength());
        Assert.True(schema.GetProperty("properties").GetProperty("mondaySeconds").GetProperty("nullable").GetBoolean());
    }
}
