using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CepApi.IntegrationTests;

public sealed class WorkforceEmploymentLifecycleTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    private const string People = "/api/v1/organization/time-control/people";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Removed_person_reactivates_same_account_and_invitation_reports_person_id()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        Guid personId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var monday = new ExternalWorkforceIdentity { OrganizationId = admin.OrganizationId!.Value,
                Source = ExternalWorkforceSource.Monday, ExternalId = Guid.NewGuid().ToString("N"), DisplayName = "Monday" };
            var vr = new ExternalWorkforceIdentity { OrganizationId = admin.OrganizationId.Value,
                Source = ExternalWorkforceSource.VrMais, ExternalId = Guid.NewGuid().ToString("N"), DisplayName = "VR" };
            db.ExternalWorkforceIdentities.AddRange(monday, vr);
            var person = new WorkforcePerson { OrganizationId = admin.OrganizationId.Value,
                UserId = member.Id, DisplayName = member.DisplayName, Email = member.NormalizedEmail!,
                MondayIdentity = monday, VrMaisIdentity = vr, CreatedByUserId = admin.Id };
            db.WorkforcePeople.Add(person);
            await db.SaveChangesAsync(Ct);
            personId = person.Id;
        }
        using var client = fixture.Client();
        var token = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(People + "/" + personId, Ct)).StatusCode);
        var removed = await client.PostAsJsonAsync(People + "/invitations",
            new InviteWorkforcePersonRequest(member.Email!, member.DisplayName, Guid.NewGuid(), null, EmploymentType.Pj), Ct);
        Assert.Equal(HttpStatusCode.Conflict, removed.StatusCode);
        using (var json = System.Text.Json.JsonDocument.Parse(await removed.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal("pessoa_removida", json.RootElement.GetProperty("code").GetString());
            Assert.Equal(personId, json.RootElement.GetProperty("personId").GetGuid());
        }
        var restored = await client.PostAsync(People + "/" + personId + "/reactivate", null, Ct);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var response = (await restored.Content.ReadFromJsonAsync<WorkforcePersonResponse>(SecurityFixture.Json, Ct))!;
        Assert.Equal(personId, response.Id);
        Assert.Equal(member.Id, response.UserId);
        Assert.Equal(EmploymentType.Clt, response.EmploymentType);
        Assert.True(response.IsActive);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(People + "/" + personId + "/reactivate", null, Ct)).StatusCode);
        await using var check = fixture.Factory.Services.CreateAsyncScope();
        var dbCheck = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(UserStatus.Active, (await dbCheck.Users.SingleAsync(x => x.Id == member.Id, Ct)).Status);
        Assert.Equal(1, await dbCheck.WorkforcePeople.CountAsync(x => x.UserId == member.Id, Ct));
        var freshLogin = await fixture.LoginAsync(client, member.Email!);
        Assert.False(string.IsNullOrWhiteSpace(freshLogin.AccessToken));
    }

    [Fact]
    public async Task Pj_clt_changes_and_removal_preserve_records_and_revoke_access()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var member = await fixture.CreateUserAsync(organizationId: admin.OrganizationId);
        Guid mondayId, vrId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var monday = new ExternalWorkforceIdentity { OrganizationId = admin.OrganizationId!.Value,
                Source = ExternalWorkforceSource.Monday, ExternalId = Guid.NewGuid().ToString("N"), DisplayName = "Monday" };
            var vr = new ExternalWorkforceIdentity { OrganizationId = admin.OrganizationId.Value,
                Source = ExternalWorkforceSource.VrMais, ExternalId = Guid.NewGuid().ToString("N"), DisplayName = "VR" };
            db.ExternalWorkforceIdentities.AddRange(monday, vr);
            await db.SaveChangesAsync(Ct);
            mondayId = monday.Id;
            vrId = vr.Id;
        }

        using var client = fixture.Client();
        var adminToken = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(People + "/invitations",
            new InviteWorkforcePersonRequest("bad-clt@example.test", "CLT", mondayId, null, EmploymentType.Clt), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(People + "/invitations",
            new InviteWorkforcePersonRequest("bad-pj@example.test", "PJ", mondayId, vrId, EmploymentType.Pj), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(People + "/invitations",
            new InviteWorkforcePersonRequest("missing-type@example.test", "Missing", mondayId, null, null), Ct)).StatusCode);

        var created = await client.PostAsJsonAsync(People + "/invitations",
            new InviteWorkforcePersonRequest("pj@example.test", "PJ", mondayId, null, EmploymentType.Pj), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var person = (await created.Content.ReadFromJsonAsync<InviteWorkforcePersonResponse>(SecurityFixture.Json, Ct))!.Person;
        Assert.Equal(EmploymentType.Pj, person.EmploymentType);
        Assert.Null(person.VrMais);
        Assert.True(person.IsActive);

        var path = People + "/" + person.Id + "/employment-type";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync(path,
            new ChangeWorkforceEmploymentTypeRequest(EmploymentType.Clt, null), Ct)).StatusCode);
        var toClt = await client.PatchAsJsonAsync(path,
            new ChangeWorkforceEmploymentTypeRequest(EmploymentType.Clt, vrId), Ct);
        Assert.Equal(HttpStatusCode.OK, toClt.StatusCode);
        Assert.Equal(vrId, (await toClt.Content.ReadFromJsonAsync<WorkforcePersonResponse>(SecurityFixture.Json, Ct))!.VrMais!.Id);
        var toPj = await client.PatchAsJsonAsync(path,
            new ChangeWorkforceEmploymentTypeRequest(EmploymentType.Pj, null), Ct);
        Assert.Equal(HttpStatusCode.OK, toPj.StatusCode);
        Assert.Null((await toPj.Content.ReadFromJsonAsync<WorkforcePersonResponse>(SecurityFixture.Json, Ct))!.VrMais);

        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tracked = await db.WorkforcePeople.SingleAsync(x => x.Id == person.Id, Ct);
            tracked.UserId = member.Id;
            db.WorkforceTimeRecords.Add(new WorkforceTimeRecord { OrganizationId = admin.OrganizationId!.Value,
                Source = ExternalWorkforceSource.Monday, ExternalIdentityId = mondayId,
                ExternalKey = "kept-" + person.Id, WorkDate = new DateOnly(2026, 12, 9), State = "closed" });
            await db.SaveChangesAsync(Ct);
        }
        var memberToken = await fixture.LoginAsync(client, member.Email!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberToken.AccessToken);
        var me = (await client.GetFromJsonAsync<UserResponse>("/api/v1/me", SecurityFixture.Json, Ct))!;
        Assert.Equal(EmploymentType.Pj, me.EmploymentType);
        Assert.True(me.WorkforceIsActive);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(People + "/invitations",
            new InviteWorkforcePersonRequest("blocked@example.test", "Blocked", mondayId, null, EmploymentType.Pj), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync(path,
            new ChangeWorkforceEmploymentTypeRequest(EmploymentType.Clt, vrId), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(People + "/" + person.Id, Ct)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(path,
            new ChangeWorkforceEmploymentTypeRequest(EmploymentType.Clt, vrId), Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(People + "/" + person.Id, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(People + "/" + person.Id, Ct)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<PagedResponse<WorkforcePersonResponse>>(People,
            SecurityFixture.Json, Ct))!.Items);
        var removed = (await client.GetFromJsonAsync<PagedResponse<WorkforcePersonResponse>>(People + "?includeRemoved=true",
            SecurityFixture.Json, Ct))!;
        Assert.False(Assert.Single(removed.Items).IsActive);
        var available = (await client.GetFromJsonAsync<PagedResponse<ExternalWorkforceIdentityResponse>>(
            "/api/v1/organization/time-control/external-identities?mapped=false", SecurityFixture.Json, Ct))!;
        Assert.Contains(available.Items, x => x.Id == mondayId);
        Assert.Contains(available.Items, x => x.Id == vrId);
        Assert.Empty((await client.GetFromJsonAsync<WorkforceAdminHistoryResponse>(
            "/api/v1/organization/time-control/history?from=2026-12-09&to=2026-12-09",
            SecurityFixture.Json, Ct))!.People);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(People + "/invitations",
            new InviteWorkforcePersonRequest("replacement@example.test", "Replacement", mondayId, vrId, EmploymentType.Clt), Ct)).StatusCode);
        var identityClaimed = await client.PostAsync(People + "/" + person.Id + "/reactivate", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, identityClaimed.StatusCode);

        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(UserStatus.Archived, (await db.Users.SingleAsync(x => x.Id == member.Id, Ct)).Status);
            Assert.All(await db.RefreshSessions.Where(x => x.UserId == member.Id).ToArrayAsync(Ct),
                session => Assert.NotNull(session.RevokedAt));
            Assert.Equal(1, await db.WorkforceTimeRecords.CountAsync(x => x.ExternalIdentityId == mondayId, Ct));
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberToken.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/refresh",
            new RefreshRequest(memberToken.RefreshToken), Ct)).StatusCode);
    }
}
