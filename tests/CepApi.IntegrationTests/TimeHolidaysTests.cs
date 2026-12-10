using System.Net;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;

namespace CepApi.IntegrationTests;

public sealed class TimeHolidaysTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    [Fact]
    public async Task Seed_and_crud_are_global_admin_only_and_versioned()
    {
        var ct = TestContext.Current.CancellationToken;
        const string route = "/api/v1/time-control/holidays";
        using var client = fixture.Client();
        var member = await fixture.CreateUserAsync();
        var token = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + "?from=2026-12-08", ct)).StatusCode);
        var memberHolidays = (await client.GetFromJsonAsync<TimeHolidayResponse[]>(
            route + "?from=2026-12-07&to=2026-12-09", SecurityFixture.Json, ct))!;
        Assert.Contains(memberHolidays, x => x.Date == new DateOnly(2026, 12, 8) && x.CountsAsHoliday);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route,
            new TimeHolidayRequest(new(2030, 2, 5), "Negado", "municipal", true), SecurityFixture.Json, ct)).StatusCode);

        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        token = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        var seeded = (await client.GetFromJsonAsync<TimeHolidayResponse[]>(route, SecurityFixture.Json, ct))!;
        Assert.Equal(47, seeded.Length);
        Assert.All(seeded.Where(x => x.Type == "facultativo"), x => Assert.False(x.CountsAsHoliday));

        const string settingsRoute = "/api/v1/time-control/settings";
        var settings = (await client.GetFromJsonAsync<TimeSettingsResponse>(settingsRoute, SecurityFixture.Json, ct))!;
        Assert.Equal((8, 60, 40, 300, 7m), (settings.PjDailyHours, settings.PjDailyLimitMinutes,
            settings.PjWeeklyHours, settings.PjWeeklyLimitMinutes, settings.LimiteIndice));
        var updatedSettings = await client.PatchAsJsonAsync(settingsRoute,
            new UpdateTimeSettingsRequest(settings.Version, settings.ToleranceMinutes, settings.AutomaticEnabled,
                7, 45, 35, 240, 8), SecurityFixture.Json, ct);
        Assert.Equal(HttpStatusCode.OK, updatedSettings.StatusCode);
        settings = (await updatedSettings.Content.ReadFromJsonAsync<TimeSettingsResponse>(SecurityFixture.Json, ct))!;
        Assert.Equal((7, 45, 35, 240, 8m), (settings.PjDailyHours, settings.PjDailyLimitMinutes,
            settings.PjWeeklyHours, settings.PjWeeklyLimitMinutes, settings.LimiteIndice));

        var request = new TimeHolidayRequest(new(2030, 2, 5), "Dia de teste", "municipal", true);
        var createdResponse = await client.PostAsJsonAsync(route, request, SecurityFixture.Json, ct);
        Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
        var created = (await createdResponse.Content.ReadFromJsonAsync<TimeHolidayResponse>(SecurityFixture.Json, ct))!;
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(route, request, SecurityFixture.Json, ct)).StatusCode);

        var changedResponse = await client.PatchAsJsonAsync($"{route}/{created.Id}",
            request with { CountsAsHoliday = false, Version = created.Version }, SecurityFixture.Json, ct);
        Assert.Equal(HttpStatusCode.OK, changedResponse.StatusCode);
        var changed = (await changedResponse.Content.ReadFromJsonAsync<TimeHolidayResponse>(SecurityFixture.Json, ct))!;
        Assert.False(changed.CountsAsHoliday);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PatchAsJsonAsync($"{route}/{created.Id}",
            request with { Version = created.Version }, SecurityFixture.Json, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{route}/{created.Id}?version={changed.Version}", ct)).StatusCode);
        Assert.DoesNotContain((await client.GetFromJsonAsync<TimeHolidayResponse[]>(route, SecurityFixture.Json, ct))!, x => x.Id == created.Id);
    }
}
