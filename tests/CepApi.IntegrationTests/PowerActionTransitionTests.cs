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
        var beforeCheck = DateTimeOffset.UtcNow;
        var post = await client.PostAsJsonAsync("/api/v1/me/time-control/power-action-check", new { action }, Ct);
        var afterCheck = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var check = (await post.Content.ReadFromJsonAsync<PowerActionCheckResponse>(SecurityFixture.Json, Ct))!;
        using var body = JsonDocument.Parse(await post.Content.ReadAsStringAsync(Ct));
        var beforeStatus = DateTimeOffset.UtcNow;
        var get = await client.GetAsync("/api/v1/me/time-control/power-action-status?action=" + action, Ct);
        var afterStatus = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var status = (await get.Content.ReadFromJsonAsync<PowerActionCheckResponse>(SecurityFixture.Json, Ct))!;
        using var statusBody = JsonDocument.Parse(await get.Content.ReadAsStringAsync(Ct));
        foreach (var response in new[] { body.RootElement, statusBody.RootElement })
        {
            foreach (var field in new[] { "action", "decision", "code", "message", "analysis", "override", "unlockedUntil" })
                Assert.True(response.TryGetProperty(field, out _));
            Assert.True(response.GetProperty("unlockedUntil").TryGetDateTimeOffset(out _));
            Assert.Matches(@"(?:Z|[+-]\d{2}:\d{2})$", response.GetProperty("unlockedUntil").GetString()!);
        }
        foreach (var (result, before, after) in new[] { (check, beforeCheck, afterCheck), (status, beforeStatus, afterStatus) })
        {
            Assert.Equal(action, result.Action);
            Assert.Equal("allowed", result.Decision);
            Assert.Equal("administrative_override", result.Code);
            Assert.Equal("Controle de energia desativado.", result.Message);
            Assert.Null(result.Analysis);
            Assert.True(result.Override);
            Assert.True(result.UnlockedUntil > after);
            Assert.InRange(result.UnlockedUntil!.Value, before.AddMinutes(5).AddSeconds(-10),
                after.AddMinutes(5).AddSeconds(10));
        }
        Assert.Equal(0, source.CallCount);
        Assert.Contains("no-store", post.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task Invalid_action_still_returns_bad_request()
    {
        var user = await fixture.CreateUserAsync();
        using var client = fixture.Client();
        var tokens = await fixture.LoginAsync(client, user.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(
            "/api/v1/me/time-control/power-action-check", new { action = "sleep" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            "/api/v1/me/time-control/power-action-status?action=sleep", Ct)).StatusCode);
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
