using System.Net.Http.Json;
using CepApi.Api.Controllers;
using CepApi.Api.Services;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Identity;
using CepApi.Infrastructure.Persistence;
using CepApi.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CepApi.IntegrationTests;

public sealed class CurrentEmptyDayTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-12-11T00:44:00-03:00").ToUniversalTime();
    private static readonly DateOnly Today = new(2026, 12, 11);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(EmploymentType.Clt)]
    [InlineData(EmploymentType.Pj)]
    public async Task Live_overview_does_not_report_regularity_for_an_empty_current_day(EmploymentType type)
    {
        var owner = await fixture.CreateUserAsync();
        await Associate(owner, type, persistEmptyVr: false);
        var monday = new EmptySource(ExternalWorkforceSource.Monday);
        var vr = new EmptySource(ExternalWorkforceSource.VrMais);
        await using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IExternalWorkforceTimeSource>();
            services.AddSingleton<IExternalWorkforceTimeSource>(monday);
            services.AddSingleton<IExternalWorkforceTimeSource>(vr);
            // Fix business calculations while retaining the real authentication clock.
            services.RemoveAll<PersonalOverviewService>();
            services.AddScoped(provider => new PersonalOverviewService(provider.GetRequiredService<AppDbContext>(),
                new Clock(), new FreshTimeAnalysisService(new Clock(), provider.GetServices<IExternalWorkforceTimeSource>())));
        }));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var tokens = await fixture.LoginAsync(client, owner.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);

        var overview = (await client.GetFromJsonAsync<PersonalOverviewResponse>(
            "/api/v1/me/time-control/overview?period=daily", SecurityFixture.Json, Ct))!;

        Assert.Equal(PersonalOverviewStatus.Incomplete, overview.Status);
        Assert.Empty(overview.MondayTasks);
        var analysis = Assert.IsType<TimeAnalysisResponse>(overview.Analysis);
        var day = Assert.Single(analysis.Days);
        Assert.Equal(Today, day.Day);
        Assert.Equal("incomplete", day.Status);
        Assert.True(day.Partial);
        Assert.False(day.Counted);
        Assert.Null(day.BaseSeconds);
        Assert.Null(day.DeltaSeconds);
        Assert.Null(analysis.DeltaSeconds);
        Assert.Equal(0, analysis.DiasContados);
        Assert.Contains("incomplete", day.Issues);
        Assert.Equal(PersonalOverviewStatus.Incomplete, Assert.Single(overview.AttentionDays).Status);
        Assert.Equal(1, monday.Calls);
        Assert.Equal(type == EmploymentType.Clt ? 1 : 0, vr.Calls);
    }

    [Theory]
    [InlineData(EmploymentType.Clt)]
    [InlineData(EmploymentType.Pj)]
    public async Task Personal_days_keep_today_empty_and_only_classify_closed_pj_as_dead_day(EmploymentType type)
    {
        var owner = await fixture.CreateUserAsync();
        var person = await Associate(owner, type, persistEmptyVr: true);
        await using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            // Replace only this controller's business clock; JWT issuance and validation stay real.
            services.AddControllers().AddControllersAsServices();
            services.RemoveAll<PersonalTimeDaysController>();
            services.AddScoped(provider => new PersonalTimeDaysController(
                provider.GetRequiredService<LimitsPanelService>(), new Clock()));
        }));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var tokens = await fixture.LoginAsync(client, owner.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);

        var result = (await client.GetFromJsonAsync<PersonalTimeDaysResponse>(
            "/api/v1/me/time-control/days?from=2026-12-10&to=2026-12-11", SecurityFixture.Json, Ct))!;

        Assert.Equal(person.Id, result.PersonId);
        Assert.Equal(type, result.Type);
        Assert.False(result.Week.IncludesToday);
        var current = Assert.Single(result.Days, day => day.Day == Today);
        Assert.Equal("incomplete", current.Status);
        Assert.True(current.Partial);
        Assert.False(current.Counted);
        Assert.Null(current.MetaSeconds);
        Assert.Null(current.DeltaSeconds);
        Assert.Empty(current.MondayTasks);
        Assert.Contains("incomplete", current.Issues);
        if (type == EmploymentType.Clt)
        {
            Assert.Equal(0, current.VrSeconds);
            Assert.Empty(current.Vr!.Punches!);
        }
        else
        {
            Assert.Null(current.Vr);
            var closed = Assert.Single(result.Days, day => day.Day == Today.AddDays(-1));
            Assert.Equal("dia_morto", closed.Status);
            Assert.False(closed.Partial);
            Assert.True(closed.Counted);
            Assert.Equal(28800, closed.MetaSeconds);
            Assert.Equal(-28800, closed.DeltaSeconds);
        }
    }

    private async Task<WorkforcePerson> Associate(ApplicationUser owner, EmploymentType type, bool persistEmptyVr)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var organizationId = owner.OrganizationId!.Value;
        var person = new WorkforcePerson
        {
            OrganizationId = organizationId, UserId = owner.Id, EmploymentType = type,
            DisplayName = "Empty day fixture", Email = owner.Email!, CreatedByUserId = owner.Id,
            MondayIdentity = new() { OrganizationId = organizationId, Source = ExternalWorkforceSource.Monday,
                ExternalId = Guid.NewGuid().ToString("N"), DisplayName = "Monday fixture", IsActive = true }
        };
        if (type == EmploymentType.Clt)
        {
            person.VrMaisIdentity = new() { OrganizationId = organizationId, Source = ExternalWorkforceSource.VrMais,
                ExternalId = Guid.NewGuid().ToString("N"), DisplayName = "VR fixture", IsActive = true };
            if (persistEmptyVr)
                db.WorkforceTimeRecords.Add(new WorkforceTimeRecord
                {
                    OrganizationId = organizationId, ExternalIdentity = person.VrMaisIdentity,
                    Source = ExternalWorkforceSource.VrMais, ExternalKey = "empty:" + person.Id,
                    WorkDate = Today, State = "reported", DurationSeconds = 0,
                    DetailsJson = "{\"timeCards\":[]}", LastSyncedAt = Cutoff
                });
        }
        db.WorkforcePeople.Add(person);
        await db.SaveChangesAsync(Ct);
        return person;
    }

    private sealed class Clock : IClock { public DateTimeOffset UtcNow => Cutoff; }

    private sealed class EmptySource(ExternalWorkforceSource source) : IExternalWorkforceTimeSource
    {
        public ExternalWorkforceSource Source => source;
        public int Calls { get; private set; }

        public Task<ExternalWorkforceTimeSnapshot> FetchAsync(DateOnly from, DateOnly to,
            IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            Calls++;
            IReadOnlyList<ExternalWorkforceTimeRecordSnapshot> records = source == ExternalWorkforceSource.Monday
                ? []
                : [new(ids.Single(), "empty-vr", Today, null, null, 0, "reported", null, null, "{\"timeCards\":[]}")];
            return Task.FromResult(new ExternalWorkforceTimeSnapshot(from, to, records, true));
        }
    }
}
