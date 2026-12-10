using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Testcontainers.PostgreSql;

namespace CepApi.IntegrationTests;

public sealed class WorkforceEmploymentMigrationTests
{
    [Fact]
    public async Task Existing_people_become_active_clt_and_keep_their_vr_identity()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync(TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new AppDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261008131757_DesktopTelemetryEvents", TestContext.Current.CancellationToken);
        var organization = new Organization { Name = "Migration test", Slug = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Organizations.Add(organization);
        var monday = new ExternalWorkforceIdentity { Organization = organization, Source = ExternalWorkforceSource.Monday,
            ExternalId = "m-1", DisplayName = "Monday" };
        var vr = new ExternalWorkforceIdentity { Organization = organization, Source = ExternalWorkforceSource.VrMais,
            ExternalId = "v-1", DisplayName = "VR" };
        db.ExternalWorkforceIdentities.AddRange(monday, vr);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var personId = Guid.CreateVersion7();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_people ("Id", "OrganizationId", "DisplayName", "Email", "MondayIdentityId",
                "VrMaisIdentityId", "CreatedAt", "UpdatedAt", "CreatedByUserId")
            VALUES ({personId}, {organization.Id}, {"Migration person"}, {"migration@example.test"},
                {monday.Id}, {vr.Id}, {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow}, {Guid.NewGuid()})
            """, TestContext.Current.CancellationToken);

        await migrator.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
        var person = await db.WorkforcePeople.SingleAsync(x => x.Id == personId, TestContext.Current.CancellationToken);
        Assert.Equal(EmploymentType.Clt, person.EmploymentType);
        Assert.True(person.IsActive);
        Assert.Equal(vr.Id, person.VrMaisIdentityId);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
