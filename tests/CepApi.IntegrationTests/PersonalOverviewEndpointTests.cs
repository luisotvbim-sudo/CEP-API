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
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CepApi.IntegrationTests;

public sealed class PersonalOverviewEndpointTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    private const string Route = "/api/v1/me/time-control/overview";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-10-05T15:00:00Z");

    [Theory]
    [InlineData(-1800, false, PersonalOverviewStatus.Regular)]
    [InlineData(1801, false, PersonalOverviewStatus.Difference)]
    [InlineData(0, true, PersonalOverviewStatus.Incomplete)]
    public async Task Only_session_owner_is_read_once_per_source_without_persistence(int delta, bool failedVr, PersonalOverviewStatus expected)
    {
        var owner = await fixture.CreateUserAsync();
        var outsider = await fixture.CreateUserAsync();
        var person = await Associate(owner);
        await Associate(outsider);
        var monday = new LiveSource(ExternalWorkforceSource.Monday, delta, false);
        var vr = new LiveSource(ExternalWorkforceSource.VrMais, delta, failedVr);
        await using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IExternalWorkforceTimeSource>();
            services.AddSingleton<IExternalWorkforceTimeSource>(monday);
            services.AddSingleton<IExternalWorkforceTimeSource>(vr);
            // Fix the business cutoff only. Authentication keeps the real clock so
            // this fixture's JWT remains valid regardless of the CI execution date.
            services.RemoveAll<PersonalOverviewService>();
            services.AddScoped(provider => new PersonalOverviewService(provider.GetRequiredService<AppDbContext>(),
                new Clock(), new FreshTimeAnalysisService(new Clock(), provider.GetServices<IExternalWorkforceTimeSource>())));
        }));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var tokens = await fixture.LoginAsync(client, owner.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var response = await client.GetAsync(Route + $"?userId={outsider.Id}&organizationId={outsider.OrganizationId}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var value = (await response.Content.ReadFromJsonAsync<PersonalOverviewResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(expected, value.Status);
        Assert.Equal(Cutoff, value.Cutoff);
        Assert.Equal(1, monday.Calls); Assert.Equal(1, vr.Calls);
        Assert.Equal(new[] { person.MondayIdentity.ExternalId }, monday.Ids);
        Assert.Equal(new[] { person.VrMaisIdentity.ExternalId }, vr.Ids);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal(4, value.Periods.Count);
        Assert.Equal(3600 + delta, Assert.Single(value.MondayTasks).DurationSeconds);
        Assert.Equal("https://example.monday.com/boards/123/pulses/456", Assert.Single(value.MondayTasks).Url);
        if (!failedVr)
            Assert.Equal(value.Analysis!.MondaySeconds, value.MondayTasks.Sum(x => x.DurationSeconds));
        if (failedVr)
        {
            Assert.Null(value.Analysis!.MondaySeconds);
            Assert.Null(value.Analysis.VrSeconds);
            Assert.Null(value.Analysis.DeltaSeconds);
            Assert.Equal(3600, Assert.Single(value.AvailableSourceDays).MondaySeconds);
            Assert.Null(Assert.Single(value.AvailableSourceDays).VrSeconds);
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Set<TimeNotification>().AnyAsync(item => item.UserId == owner.Id, Ct));
        Assert.False(await db.Set<TimeAnalysisReport>().AnyAsync(item => item.UserId == owner.Id, Ct));
        Assert.False(await db.WorkforceTimeRecords.AnyAsync(item => item.OrganizationId == owner.OrganizationId, Ct));
    }

    [Fact]
    public async Task Missing_association_inactive_identity_and_invalid_period_are_explicit()
    {
        var user = await fixture.CreateUserAsync();
        using var client = fixture.Client();
        var tokens = await fixture.LoginAsync(client, user.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        var value = (await client.GetFromJsonAsync<PersonalOverviewResponse>(Route, SecurityFixture.Json, Ct))!;
        Assert.Equal(PersonalOverviewStatus.NotAssociated, value.Status); Assert.Null(value.Analysis);
        await Associate(user, active: false);
        value = (await client.GetFromJsonAsync<PersonalOverviewResponse>(Route, SecurityFixture.Json, Ct))!;
        Assert.Equal(PersonalOverviewStatus.InactiveIdentity, value.Status); Assert.Null(value.Analysis);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Route + "?period=999", Ct)).StatusCode);
        var system = await fixture.CreateUserAsync(UserRole.SystemAdmin);
        tokens = await fixture.LoginAsync(client, system.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route + "?organizationId=" + user.OrganizationId, Ct)).StatusCode);
    }

    [Fact]
    public async Task Live_overview_lists_open_timer_at_same_cutoff_as_total()
    {
        var owner = await fixture.CreateUserAsync();
        await Associate(owner);
        var monday = new LiveSource(ExternalWorkforceSource.Monday, 0, false, running: true);
        var vr = new LiveSource(ExternalWorkforceSource.VrMais, 0, false);
        await using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IExternalWorkforceTimeSource>();
            services.AddSingleton<IExternalWorkforceTimeSource>(monday);
            services.AddSingleton<IExternalWorkforceTimeSource>(vr);
            services.RemoveAll<PersonalOverviewService>();
            services.AddScoped(provider => new PersonalOverviewService(provider.GetRequiredService<AppDbContext>(),
                new Clock(), new FreshTimeAnalysisService(new Clock(), provider.GetServices<IExternalWorkforceTimeSource>())));
        }));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var tokens = await fixture.LoginAsync(client, owner.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var result = (await client.GetFromJsonAsync<PersonalOverviewResponse>(Route, SecurityFixture.Json, Ct))!;
        var task = Assert.Single(result.MondayTasks);
        Assert.True(task.Running);
        Assert.Null(task.EndedAt);
        Assert.Equal(result.Analysis!.MondaySeconds, task.DurationSeconds);
    }

    private async Task<WorkforcePerson> Associate(ApplicationUser user, bool active = true)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = user.OrganizationId!.Value;
        var person = new WorkforcePerson
        {
            OrganizationId = org, UserId = user.Id, DisplayName = "Fixture", Email = user.Email!, CreatedByUserId = user.Id,
            MondayIdentity = new() { OrganizationId = org, Source = ExternalWorkforceSource.Monday, ExternalId = Guid.NewGuid().ToString(), DisplayName = "Fixture", IsActive = active },
            VrMaisIdentity = new() { OrganizationId = org, Source = ExternalWorkforceSource.VrMais, ExternalId = Guid.NewGuid().ToString(), DisplayName = "Fixture" }
        };
        db.Add(person); await db.SaveChangesAsync(Ct); return person;
    }
    private sealed class Clock : IClock { public DateTimeOffset UtcNow => Cutoff; }
    private sealed class LiveSource(ExternalWorkforceSource source, int delta, bool failed, bool running = false) : IExternalWorkforceTimeSource
    {
        public ExternalWorkforceSource Source => source;
        public int Calls { get; private set; }
        public string[] Ids { get; private set; } = [];
        public Task<ExternalWorkforceTimeSnapshot> FetchAsync(DateOnly from, DateOnly to, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            Calls++; Ids = ids.ToArray();
            if (failed) throw new ExternalDirectoryException("source_unavailable", "fixture");
            var rows = new List<ExternalWorkforceTimeRecordSnapshot>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                var start = TimeAnalysisEngine.StartOfDay(day).AddHours(8);
                rows.Add(source == ExternalWorkforceSource.Monday
                    ? new(ids.Single(), "m-" + day, day, start, running ? null : start.AddSeconds(3600 + delta),
                        running ? null : 3600 + delta, running ? "running" : "closed", null,
                        "https://example.monday.com/boards/123/pulses/456", null)
                    : new(ids.Single(), "v-" + day, day, null, null, 3600, "reported", null, null, "{\"timeCards\":[\"08:00\",\"09:00\"]}"));
                rows.Add(new("foreign", "foreign-" + day, day, start, start.AddHours(20), 99999, "closed", null, null, null));
            }
            return Task.FromResult(new ExternalWorkforceTimeSnapshot(from, to, rows, true));
        }
    }
}
