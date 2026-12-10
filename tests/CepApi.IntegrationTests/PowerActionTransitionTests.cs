using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CepApi.IntegrationTests;

public sealed class PowerActionTransitionTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("shutdown")]
    [InlineData("restart")]
    [InlineData("hibernate")]
    public async Task Both_routes_always_allow_without_reading_sources(string action)
    {
        var user = await fixture.CreateUserAsync(); // No workforce association.
        var source = new FailingSource();
        await using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IExternalWorkforceTimeSource>();
            services.AddSingleton<IExternalWorkforceTimeSource>(source);
        }));
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.GetAsync("/api/v1/me/time-control/power-action-status", Ct)).StatusCode);
        var tokens = await fixture.LoginAsync(client, user.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var post = await client.PostAsJsonAsync("/api/v1/me/time-control/power-action-check", new { action }, Ct);
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var check = (await post.Content.ReadFromJsonAsync<PowerActionCheckResponse>(SecurityFixture.Json, Ct))!;
        using var body = JsonDocument.Parse(await post.Content.ReadAsStringAsync(Ct));
        foreach (var field in new[] { "action", "decision", "code", "message", "analysis", "override", "unlockedUntil" })
            Assert.True(body.RootElement.TryGetProperty(field, out _));
        var status = (await client.GetFromJsonAsync<PowerActionCheckResponse>(
            "/api/v1/me/time-control/power-action-status?action=" + action, SecurityFixture.Json, Ct))!;
        foreach (var result in new[] { check, status })
        {
            Assert.Equal(action, result.Action);
            Assert.Equal("allowed", result.Decision);
            Assert.Equal("transition_allowed", result.Code);
            Assert.Null(result.Analysis);
            Assert.False(result.Override);
            Assert.Null(result.UnlockedUntil);
        }
        Assert.Equal(0, source.CallCount);
        Assert.Contains("no-store", post.Headers.CacheControl!.ToString());
    }

    private sealed class FailingSource : IExternalWorkforceTimeSource
    {
        public ExternalWorkforceSource Source => ExternalWorkforceSource.Monday;
        public int CallCount { get; private set; }
        public Task<ExternalWorkforceTimeSnapshot> FetchAsync(DateOnly from, DateOnly to,
            IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException("Transition endpoint accessed a source.");
        }
    }
}
