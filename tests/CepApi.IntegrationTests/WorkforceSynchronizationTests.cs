using System.Net.Http.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using CepApi.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CepApi.IntegrationTests;

public sealed class WorkforceSynchronizationTests(SecurityFixture fixture) : IClassFixture<SecurityFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repeated_snapshots_count_only_changes_and_restore_removed_rows_without_affecting_another_organization()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        var foreign = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var clock = new TestClock();
        var sources = Sources();
        var service = Service(db, clock, sources);
        Task<WorkforceSyncBatch> Sync() => service.SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, Ct);
        await service.SynchronizeAsync(foreign.OrganizationId!.Value, foreign.Id, true, null, Ct);
        var created = await Sync();
        Assert.All(created.Sources, run => { Assert.Equal(1, run.CreatedCount); Assert.Equal(1, run.TimeRecordCreatedCount); });
        var ids = await db.WorkforceTimeRecords.Where(x => x.OrganizationId == owner.OrganizationId)
            .OrderBy(x => x.Source).Select(x => x.Id).ToArrayAsync(Ct);
        var firstSeen = clock.UtcNow;

        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        var unchanged = await Sync();
        Assert.All(unchanged.Sources, run =>
        {
            Assert.Equal(0, run.CreatedCount + run.UpdatedCount + run.TimeRecordCreatedCount + run.TimeRecordUpdatedCount);
            Assert.Equal(WorkforceSyncStatus.Succeeded, run.Status);
        });
        var identity = await db.ExternalWorkforceIdentities.FirstAsync(x => x.OrganizationId == owner.OrganizationId, Ct);
        Assert.Equal(firstSeen, identity.FirstSeenAt);
        Assert.Equal(clock.UtcNow, identity.LastSeenAt);

        foreach (var source in sources)
        {
            source.Identities = [new("42", "Changed", "new@example.test", true)];
            source.Title = "Changed activity";
        }
        var changed = await Sync();
        Assert.All(changed.Sources, run => { Assert.Equal(1, run.UpdatedCount); Assert.Equal(1, run.TimeRecordUpdatedCount); });
        foreach (var source in sources) { source.EmitRecords = false; source.TimeComplete = false; }
        var incomplete = await Sync();
        Assert.All(incomplete.Sources, run => { Assert.False(run.CompleteSnapshot); Assert.Equal(0, run.TimeRecordRemovedCount); });
        foreach (var source in sources) source.TimeComplete = true;
        var removed = await Sync();
        Assert.All(removed.Sources, run => Assert.Equal(1, run.TimeRecordRemovedCount));
        foreach (var source in sources) source.EmitRecords = true;
        var restored = await Sync();
        Assert.All(restored.Sources, run => { Assert.Equal(0, run.TimeRecordCreatedCount); Assert.Equal(1, run.TimeRecordUpdatedCount); });
        db.ChangeTracker.Clear();
        var records = await db.WorkforceTimeRecords.Where(x => x.OrganizationId == owner.OrganizationId).OrderBy(x => x.Source).ToArrayAsync(Ct);
        Assert.Equal(ids, records.Select(x => x.Id));
        Assert.All(records, record => { Assert.False(record.IsRemoved); Assert.Equal("Changed activity", record.Title); });
        var foreignRecords = await db.WorkforceTimeRecords.Where(x => x.OrganizationId == foreign.OrganizationId).ToArrayAsync(Ct);
        Assert.Equal(2, foreignRecords.Length);
        Assert.All(foreignRecords, record => { Assert.False(record.IsRemoved); Assert.Equal("Original activity", record.Title); });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_source_failure_preserves_the_other_source_and_reports_partial_progress(bool directoryFails)
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sources = Sources();
        sources[0].DirectoryFails = directoryFails;
        sources[0].TimeFails = !directoryFails;
        var batch = await Service(db, new TestClock(), sources)
            .SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, Ct);
        Assert.Equal(WorkforceSyncStatus.PartiallySucceeded, batch.Status);
        var monday = Assert.Single(batch.Sources, x => x.Source == ExternalWorkforceSource.Monday);
        Assert.Equal(directoryFails ? WorkforceSyncStatus.Failed : WorkforceSyncStatus.PartiallySucceeded, monday.Status);
        Assert.Equal(directoryFails ? "test_directory_failure" : "test_time_failure", monday.ErrorCode);
        Assert.Equal(directoryFails ? 0 : 1, monday.ReceivedCount);
        Assert.NotNull(monday.CompletedAt);
        Assert.Equal(WorkforceSyncStatus.Succeeded, Assert.Single(batch.Sources, x => x.Source == ExternalWorkforceSource.VrMais).Status);
        Assert.Equal(1, await db.WorkforceTimeRecords.CountAsync(x => x.OrganizationId == owner.OrganizationId, Ct));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Only_complete_directories_deactivate_missing_identities(bool complete, int expectedDeactivations)
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sources = Sources();
        foreach (var source in sources) source.Identities = [new("42", "Kept", null, true), new("84", "Missing later", null, true)];
        var service = Service(db, new TestClock(), sources);
        await service.SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, Ct);
        foreach (var source in sources) { source.Identities = [new("42", "Kept", null, true)]; source.DirectoryComplete = complete; }
        var batch = await service.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct);
        Assert.All(batch.Sources, run => Assert.Equal(expectedDeactivations, run.DeactivatedCount));
        var missing = await db.ExternalWorkforceIdentities.Where(x => x.OrganizationId == owner.OrganizationId && x.ExternalId == "84").ToArrayAsync(Ct);
        Assert.All(missing, identity => Assert.Equal(!complete, identity.IsActive));
    }

    [Fact]
    public async Task Active_batch_blocks_a_second_run_and_stale_batch_is_finalized_before_retry()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var clock = new TestClock();
        var batch = new WorkforceSyncBatch
        {
            OrganizationId = owner.OrganizationId!.Value,
            RequestedByUserId = owner.Id,
            StartedAt = clock.UtcNow,
            Sources = [new() { OrganizationId = owner.OrganizationId.Value, Source = ExternalWorkforceSource.Monday, StartedAt = clock.UtcNow }]
        };
        db.Add(batch);
        await db.SaveChangesAsync(Ct);
        var service = Service(db, clock, Sources());
        var exception = await Assert.ThrowsAsync<ExternalDirectoryException>(() =>
            service.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct));
        Assert.Equal("sync_already_running", exception.Code);
        Assert.False(await db.ExternalWorkforceIdentities.AnyAsync(x => x.OrganizationId == owner.OrganizationId, Ct));
        clock.UtcNow = clock.UtcNow.AddHours(3);
        var retried = await service.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct);
        Assert.Equal(WorkforceSyncStatus.Succeeded, retried.Status);
        Assert.Equal(WorkforceSyncStatus.Failed, batch.Status);
        Assert.Equal("sync_interrupted", Assert.Single(batch.Sources).ErrorCode);
        Assert.Equal(clock.UtcNow, batch.CompletedAt);
    }

    private static WorkforceDirectorySyncService Service(AppDbContext db, IClock clock, TestSource[] sources)
        => new(db, sources, sources, new WorkforceSnapshotWriter(db, clock), clock);

    [Fact]
    public async Task Pj_skips_vr_time_and_removed_person_skips_both_sources()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sources = Sources();
        var service = Service(db, new TestClock(), sources);
        await service.SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, Ct);
        var monday = await db.ExternalWorkforceIdentities.SingleAsync(x => x.OrganizationId == owner.OrganizationId &&
            x.Source == ExternalWorkforceSource.Monday, Ct);
        var person = new WorkforcePerson { OrganizationId = owner.OrganizationId.Value, UserId = owner.Id,
            DisplayName = "PJ", Email = owner.Email!, CreatedByUserId = owner.Id,
            EmploymentType = EmploymentType.Pj, MondayIdentityId = monday.Id };
        db.WorkforcePeople.Add(person);
        await db.SaveChangesAsync(Ct);

        await service.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct);
        Assert.Equal(2, sources[0].TimeFetchCount);
        Assert.Equal(1, sources[1].TimeFetchCount);
        person.IsActive = false;
        await db.SaveChangesAsync(Ct);
        await service.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct);
        Assert.Equal(2, sources[0].TimeFetchCount);
        Assert.Equal(1, sources[1].TimeFetchCount);
    }

    [Fact]
    public async Task Normal_admin_retry_bootstraps_a_directory_missing_after_a_partial_first_run()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var clock = new TestClock();
        var sources = Sources();
        sources[1].DirectoryFails = true;
        var service = Service(db, clock, sources);
        var partial = await service.SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, false, null, Ct);
        Assert.Equal(WorkforceSyncStatus.PartiallySucceeded, partial.Status);
        Assert.Equal(1, await db.ExternalWorkforceIdentities.CountAsync(x => x.OrganizationId == owner.OrganizationId, Ct));
        sources[1].DirectoryFails = false;
        var retried = await service.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, false, null, Ct);
        Assert.Equal(WorkforceSyncStatus.Succeeded, retried.Status);
        Assert.Equal(2, await db.ExternalWorkforceIdentities.CountAsync(x => x.OrganizationId == owner.OrganizationId, Ct));
        Assert.All(retried.Sources, run => Assert.Equal(1, run.ReceivedCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_deadline_finishes_the_batch_without_discarding_the_other_source(bool directoryWaits)
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var clock = new TestClock();
        var sources = Sources();
        await Service(db, clock, sources).SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, Ct);
        if (directoryWaits) sources[0].WaitForDirectory = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        else sources[0].WaitForTime = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        var service = new WorkforceDirectorySyncService(db, sources, sources, new WorkforceSnapshotWriter(db, clock), clock,
            Options.Create(new WorkforceIntegrationOptions { SynchronizationSourceTimeoutSeconds = 1 }));
        var result = await service.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct)
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(WorkforceSyncStatus.PartiallySucceeded, result.Status);
        Assert.Equal("source_sync_timeout", Assert.Single(result.Sources,
            source => source.Source == ExternalWorkforceSource.Monday).ErrorCode);
        Assert.Equal(WorkforceSyncStatus.Succeeded, Assert.Single(result.Sources,
            source => source.Source == ExternalWorkforceSource.VrMais).Status);
        Assert.Equal(2, await db.WorkforceTimeRecords.CountAsync(x => x.OrganizationId == owner.OrganizationId, Ct));
    }

    [Fact]
    public async Task Vr_directory_and_records_are_persisted_while_monday_is_waiting()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sources = Sources();
        var mondayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMonday = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sources[0].WaitForTime = async token =>
        {
            mondayStarted.TrySetResult();
            await releaseMonday.Task.WaitAsync(token);
        };
        var synchronization = Service(db, new TestClock(), sources)
            .SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, Ct);
        try
        {
            await mondayStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await using var check = fixture.Factory.Services.CreateAsyncScope();
            var checkDb = check.ServiceProvider.GetRequiredService<AppDbContext>();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            while (!await checkDb.WorkforceSyncSourceRuns.AsNoTracking().AnyAsync(x =>
                x.OrganizationId == owner.OrganizationId && x.Source == ExternalWorkforceSource.VrMais &&
                x.Status == WorkforceSyncStatus.Succeeded, deadline.Token))
                await Task.Delay(20, deadline.Token);
            Assert.Equal(1, await checkDb.WorkforceTimeRecords.CountAsync(x =>
                x.OrganizationId == owner.OrganizationId && x.Source == ExternalWorkforceSource.VrMais, Ct));
        }
        finally
        {
            releaseMonday.TrySetResult();
            await synchronization;
        }
    }

    [Fact]
    public async Task Cancelled_request_finalizes_running_sources_and_allows_an_immediate_retry()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sources = Sources();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sources[0].WaitForTime = async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var synchronization = Service(db, new TestClock(), sources)
            .SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => synchronization);
        await using var check = fixture.Factory.Services.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<AppDbContext>();
        var batch = await checkDb.WorkforceSyncBatches.AsNoTracking().Include(x => x.Sources)
            .SingleAsync(x => x.OrganizationId == owner.OrganizationId, Ct);
        Assert.NotEqual(WorkforceSyncStatus.Running, batch.Status);
        Assert.NotNull(batch.CompletedAt);
        Assert.All(batch.Sources, source => Assert.NotEqual(WorkforceSyncStatus.Running, source.Status));
        Assert.Equal("sync_cancelled", Assert.Single(batch.Sources, x => x.Source == ExternalWorkforceSource.Monday).ErrorCode);
        sources[0].WaitForTime = null;
        var retry = await Service(db, new TestClock(), sources)
            .SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct);
        Assert.Equal(WorkforceSyncStatus.Succeeded, retry.Status);
    }

    [Fact]
    public async Task Personal_sync_fetches_only_its_owner_and_excludes_removed_people_and_disabled_accounts()
    {
        var owner = await fixture.CreateUserAsync();
        var removed = await fixture.CreateUserAsync(organizationId: owner.OrganizationId);
        var suspended = await fixture.CreateUserAsync(organizationId: owner.OrganizationId);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var (user, externalId) in new[] { (owner, "42"), (removed, "84"), (suspended, "126") })
        {
            db.WorkforcePeople.Add(new WorkforcePerson
            {
                OrganizationId = owner.OrganizationId!.Value, UserId = user.Id,
                DisplayName = externalId, Email = user.Email!, CreatedByUserId = owner.Id,
                IsActive = user.Id != removed.Id,
                MondayIdentity = new() { OrganizationId = owner.OrganizationId.Value,
                    Source = ExternalWorkforceSource.Monday, ExternalId = externalId, DisplayName = externalId },
                VrMaisIdentity = new() { OrganizationId = owner.OrganizationId.Value,
                    Source = ExternalWorkforceSource.VrMais, ExternalId = externalId, DisplayName = externalId }
            });
        }
        db.Users.Single(x => x.Id == suspended.Id).Status = UserStatus.Suspended;
        await db.SaveChangesAsync(Ct);
        var sources = Sources();
        var service = Service(db, new TestClock(), sources);
        await service.SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, false, [owner.Id], Ct, 1);
        Assert.All(sources, source => Assert.Equal(["42"], source.RequestedIds));
        await service.SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, false, null, Ct);
        Assert.All(sources, source => Assert.Equal(["42"], source.RequestedIds));
        Assert.Equal(4, await db.WorkforceSyncPersonCoverages.CountAsync(x =>
            x.OrganizationId == owner.OrganizationId, Ct));
    }

    [Theory]
    [InlineData(false, "2026-12-11T03:44:00Z", "2026-12-10")]
    [InlineData(false, "2026-12-14T03:44:00Z", "2026-12-11")]
    [InlineData(false, "2026-12-09T03:44:00Z", "2026-12-07")]
    [InlineData(true, "2026-12-09T10:00:20Z", "2026-12-07")]
    public async Task Personal_refresh_and_first_automatic_slot_reprocess_previous_business_day(
        bool automatic, string nowText, string previousText)
    {
        var owner = await fixture.CreateUserAsync();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var clock = new TestClock { UtcNow = DateTimeOffset.Parse(nowText) };
        var today = TimeControlCalendar.Today(clock.UtcNow);
        var previous = DateOnly.Parse(previousText);
        var person = new WorkforcePerson
        {
            OrganizationId = owner.OrganizationId!.Value, UserId = owner.Id,
            DisplayName = "member", Email = owner.Email!, CreatedByUserId = owner.Id,
            MondayIdentity = new() { OrganizationId = owner.OrganizationId.Value,
                Source = ExternalWorkforceSource.Monday, ExternalId = "42", DisplayName = "member" },
            VrMaisIdentity = new() { OrganizationId = owner.OrganizationId.Value,
                Source = ExternalWorkforceSource.VrMais, ExternalId = "42", DisplayName = "member" }
        };
        db.WorkforcePeople.Add(person);
        var oldSnapshot = new WorkforceTimeRecord
        {
            OrganizationId = owner.OrganizationId.Value, Source = ExternalWorkforceSource.VrMais,
            ExternalIdentity = person.VrMaisIdentity, ExternalKey = "record:42", WorkDate = previous,
            State = "unrecognized", DurationSeconds = null,
            DetailsJson = "{\"timeCards\":[\"08:45:00\",\"12:33:00\",\"13:39:00\",\"18:14:00\"]}",
            LastSyncedAt = TimeAnalysisEngine.StartOfDay(previous).AddHours(22).AddMinutes(18)
        };
        db.WorkforceTimeRecords.Add(oldSnapshot);
        await db.SaveChangesAsync(Ct);
        var originalId = oldSnapshot.Id;
        var sources = Sources();
        foreach (var source in sources)
        {
            source.RecordDate = previous;
            source.DurationSeconds = 8 * 3600 + 23 * 60;
        }
        sources[1].State = "reported";
        sources[1].DetailsJson = oldSnapshot.DetailsJson;

        var slot = automatic ? WorkforceSyncSchedule.CurrentSlot(clock.UtcNow, new()) : null;
        if (automatic) Assert.NotNull(slot);
        var batch = await Service(db, clock, sources).SynchronizeAsync(owner.OrganizationId.Value,
            automatic ? Guid.Empty : owner.Id, false, automatic ? null : [owner.Id], Ct,
            days: automatic ? null : 1, automaticSlot: slot);

        var expectedFrom = automatic ? today.AddDays(1 - WorkforceHistoryPolicy.ManualSyncDays) : previous;
        Assert.Equal(WorkforceSyncStatus.Succeeded, batch.Status);
        Assert.All(sources, source =>
        {
            Assert.Equal(expectedFrom, source.RequestedFrom);
            Assert.Equal(today, source.RequestedTo);
            Assert.Equal(["42"], source.RequestedIds);
        });
        Assert.All(batch.Sources, run =>
        {
            Assert.Equal(expectedFrom, run.CoverageFrom);
            Assert.Equal(today, run.CoverageTo);
        });
        db.ChangeTracker.Clear();
        var reprocessed = await db.WorkforceTimeRecords.SingleAsync(x => x.Id == originalId, Ct);
        Assert.Equal("reported", reprocessed.State);
        Assert.Equal(30180, reprocessed.DurationSeconds);
        Assert.Equal(clock.UtcNow, reprocessed.LastSyncedAt);
        Assert.False(reprocessed.IsRemoved);
        var coverage = await db.WorkforceSyncPersonCoverages.Where(x => x.WorkforcePersonId == person.Id)
            .ToArrayAsync(Ct);
        Assert.Equal(2, coverage.Length);
        Assert.All(coverage, entry =>
        {
            Assert.Equal(expectedFrom, entry.CoverageFrom);
            Assert.Equal(today, entry.CoverageTo);
        });
    }

    [Fact]
    public async Task Persisted_pj_without_vr_is_synchronized_only_from_monday()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = new WorkforcePerson
        {
            OrganizationId = owner.OrganizationId!.Value, DisplayName = "PJ",
            Email = "pj-" + Guid.NewGuid().ToString("N") + "@example.test",
            CreatedByUserId = owner.Id, EmploymentType = EmploymentType.Pj,
            MondayIdentity = new ExternalWorkforceIdentity
            {
                OrganizationId = owner.OrganizationId.Value, Source = ExternalWorkforceSource.Monday,
                ExternalId = "pj-" + Guid.NewGuid().ToString("N"), DisplayName = "PJ"
            }
        };
        db.WorkforcePeople.Add(person);
        await db.SaveChangesAsync(Ct);

        var sources = Sources();
        var batch = await Service(db, new TestClock(), sources)
            .SynchronizeAsync(owner.OrganizationId.Value, owner.Id, false, null, Ct);
        Assert.Equal([person.MondayIdentity.ExternalId], sources[0].RequestedIds);
        Assert.Equal(0, sources[1].TimeFetchCount);
        Assert.Equal(WorkforceSyncStatus.Succeeded, batch.Status);
        Assert.Single(await db.WorkforceSyncPersonCoverages.Where(x => x.WorkforcePersonId == person.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task Concurrent_instances_use_one_postgres_sync_lock()
    {
        var owner = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using var firstScope = fixture.Factory.Services.CreateAsyncScope();
        await using var secondScope = fixture.Factory.Services.CreateAsyncScope();
        var sources = Sources();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sources[0].WaitForTime = async token =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var first = Service(firstScope.ServiceProvider.GetRequiredService<AppDbContext>(), new TestClock(), sources)
            .SynchronizeAsync(owner.OrganizationId!.Value, owner.Id, true, null, Ct);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var second = Service(secondScope.ServiceProvider.GetRequiredService<AppDbContext>(), new TestClock(), sources);
            var error = await Assert.ThrowsAsync<ExternalDirectoryException>(() =>
                second.SynchronizeAsync(owner.OrganizationId.Value, owner.Id, true, null, Ct));
            Assert.Equal("sync_already_running", error.Code);
        }
        finally
        {
            release.TrySetResult();
            await first;
        }
    }

    [Fact]
    public async Task Personal_refresh_returns_429_and_retry_after_during_cooldown()
    {
        var owner = await fixture.CreateUserAsync();
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WorkforcePeople.Add(new WorkforcePerson
            {
                OrganizationId = owner.OrganizationId!.Value, UserId = owner.Id,
                DisplayName = "member", Email = owner.Email!, CreatedByUserId = owner.Id,
                MondayIdentity = new() { OrganizationId = owner.OrganizationId.Value,
                    Source = ExternalWorkforceSource.Monday, ExternalId = "m", DisplayName = "member" },
                VrMaisIdentity = new() { OrganizationId = owner.OrganizationId.Value,
                    Source = ExternalWorkforceSource.VrMais, ExternalId = "v", DisplayName = "member" }
            });
            db.WorkforceSyncBatches.Add(new WorkforceSyncBatch
            {
                OrganizationId = owner.OrganizationId.Value, RequestedByUserId = owner.Id,
                Status = WorkforceSyncStatus.Succeeded, StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }
        using var client = fixture.Client();
        var tokens = await fixture.LoginAsync(client, owner.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        var response = await client.PostAsync("/api/v1/me/time-control/refresh", null, Ct);
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.True(int.Parse(response.Headers.RetryAfter!.ToString()) > 0);
    }

    [Fact]
    public async Task Sources_status_exposes_safe_graphql_code_and_readable_failure()
    {
        var admin = await fixture.CreateUserAsync(UserRole.OrganizationAdmin);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WorkforceSyncBatches.Add(new WorkforceSyncBatch
            {
                OrganizationId = admin.OrganizationId!.Value, RequestedByUserId = admin.Id,
                Status = WorkforceSyncStatus.Failed, StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Sources = [new WorkforceSyncSourceRun
                {
                    OrganizationId = admin.OrganizationId.Value, Source = ExternalWorkforceSource.Monday,
                    Status = WorkforceSyncStatus.Failed, StartedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow,
                    ErrorCode = "monday_query_failed:IP_RATE_LIMIT_EXCEEDED",
                    ErrorMessage = "Monday atingiu o limite de consultas; tente novamente mais tarde."
                }]
            });
            await db.SaveChangesAsync(Ct);
        }
        using var client = fixture.Client();
        var tokens = await fixture.LoginAsync(client, admin.Email!);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);
        var status = await client.GetFromJsonAsync<WorkforceSourceStatusResponse[]>(
            "/api/v1/organization/time-control/sources-status", SecurityFixture.Json, Ct);
        var monday = Assert.Single(status!, x => x.Source == ExternalWorkforceSource.Monday);
        Assert.Equal("IP_RATE_LIMIT_EXCEEDED", monday.GraphqlCode);
        Assert.Contains("limite de consultas", monday.ErrorMessage);
    }

    private static TestSource[] Sources() => [new(ExternalWorkforceSource.Monday), new(ExternalWorkforceSource.VrMais)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_vr_sync_resolves_expired_punches_and_sends_one_notice(bool holiday)
    {
        var member = await fixture.CreateUserAsync();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var clock = new TestClock();
        var day = TimeAnalysisEngine.LocalDate(clock.UtcNow);
        var person = new WorkforcePerson
        {
            OrganizationId = member.OrganizationId!.Value, UserId = member.Id,
            DisplayName = "Fictício", Email = member.Email!, CreatedByUserId = member.Id,
            MondayIdentity = new() { OrganizationId = member.OrganizationId.Value,
                Source = ExternalWorkforceSource.Monday, ExternalId = "42", DisplayName = "Fictício" },
            VrMaisIdentity = new() { OrganizationId = member.OrganizationId.Value,
                Source = ExternalWorkforceSource.VrMais, ExternalId = "42", DisplayName = "Fictício" }
        };
        TimeControlHoliday? holidayRow = null;
        if (holiday)
        {
            holidayRow = new TimeControlHoliday { Date = day, Name = "Feriado de teste", Type = "municipal", CountsAsHoliday = true };
            db.Add(holidayRow);
        }
        db.Add(person);
        db.PunchJustifications.AddRange(new PunchJustification
        {
            OrganizationId = member.OrganizationId.Value, WorkforcePersonId = person.Id,
            UserId = member.Id, Date = day, Time = new TimeOnly(8, 0),
            CreatedAt = clock.UtcNow.AddHours(-49), ExpiresAt = clock.UtcNow.AddHours(-1)
        }, new PunchJustification
        {
            OrganizationId = member.OrganizationId.Value, WorkforcePersonId = person.Id,
            UserId = member.Id, Date = day, Time = new TimeOnly(12, 0),
            CreatedAt = clock.UtcNow.AddHours(-49), ExpiresAt = clock.UtcNow.AddHours(-1)
        });
        await db.SaveChangesAsync(Ct);
        var sources = Sources();
        sources[1].DetailsJson = "{\"timeCards\":[\"08:30:00\",\"17:00:00\"]}";
        var service = Service(db, clock, sources);
        await service.SynchronizeAsync(member.OrganizationId.Value, member.Id, true, null, Ct);
        db.ChangeTracker.Clear();
        var items = await db.PunchJustifications.Where(x => x.WorkforcePersonId == person.Id)
            .OrderBy(x => x.Time).ToArrayAsync(Ct);
        Assert.Equal(holiday ? PunchJustificationState.Pendente : PunchJustificationState.Ajustada, items[0].State);
        Assert.Equal(holiday ? PunchJustificationState.Pendente : PunchJustificationState.NaoAjustada, items[1].State);
        Assert.Equal(holiday ? 0 : 1, await db.Set<TimeNotification>().CountAsync(x => x.UserId == member.Id, Ct));
        if (!holiday)
            Assert.Equal(NotificationScheduleKind.PunchJustification,
                await db.Set<TimeNotificationDispatch>().Where(x => x.OrganizationId == member.OrganizationId &&
                        x.DeduplicationKey.StartsWith("punch_justification:"))
                    .Select(x => x.Kind).SingleAsync(Ct));
        await service.SynchronizeAsync(member.OrganizationId.Value, member.Id, true, null, Ct);
        Assert.Equal(holiday ? 0 : 1, await db.Set<TimeNotification>().CountAsync(x => x.UserId == member.Id, Ct));
        using (var client = fixture.Client())
        {
            var token = await fixture.LoginAsync(client, member.Email!);
            client.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
            var inbox = await client.GetFromJsonAsync<PagedResponse<TimeNotificationResponse>>(
                "/api/v1/me/notifications", SecurityFixture.Json, Ct);
            var notices = inbox!.Items.Where(x => x.Type == "punch_justification").ToArray();
            if (holiday) Assert.Empty(notices);
            else Assert.Equal([day], Assert.Single(notices).AffectedDates);
        }
        if (holidayRow is not null)
        {
            db.Remove(holidayRow);
            await db.SaveChangesAsync(Ct);
        }
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class TestSource(ExternalWorkforceSource source) : IExternalWorkforceDirectorySource, IExternalWorkforceTimeSource
    {
        public ExternalWorkforceSource Source => source;
        public ExternalWorkforceIdentitySnapshot[] Identities { get; set; } = [new("42", "Original", null, true)];
        public bool DirectoryComplete { get; set; } = true;
        public bool TimeComplete { get; set; } = true;
        public bool DirectoryFails { get; set; }
        public bool TimeFails { get; set; }
        public bool EmitRecords { get; set; } = true;
        public string Title { get; set; } = "Original activity";
        public string? DetailsJson { get; set; }
        public DateOnly? RecordDate { get; set; }
        public string State { get; set; } = "closed";
        public int DurationSeconds { get; set; } = 3600;
        public int TimeFetchCount { get; private set; }
        public Func<CancellationToken, Task>? WaitForTime { get; set; }
        public Func<CancellationToken, Task>? WaitForDirectory { get; set; }
        public string[] RequestedIds { get; private set; } = [];
        public DateOnly? RequestedFrom { get; private set; }
        public DateOnly? RequestedTo { get; private set; }

        public async Task<ExternalWorkforceDirectorySnapshot> FetchAsync(CancellationToken cancellationToken)
        {
            if (WaitForDirectory is not null) await WaitForDirectory(cancellationToken);
            if (DirectoryFails) throw new ExternalDirectoryException("test_directory_failure", "Directory failed");
            return new ExternalWorkforceDirectorySnapshot(Identities, DirectoryComplete);
        }

        public async Task<ExternalWorkforceTimeSnapshot> FetchAsync(DateOnly from, DateOnly to, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            TimeFetchCount++;
            RequestedIds = ids.ToArray();
            RequestedFrom = from;
            RequestedTo = to;
            if (WaitForTime is not null) await WaitForTime(cancellationToken);
            if (TimeFails) throw new ExternalDirectoryException("test_time_failure", "Time source failed");
            return new ExternalWorkforceTimeSnapshot(from, to, EmitRecords
                    ? ids.Select(id => new ExternalWorkforceTimeRecordSnapshot(id, $"record:{id}", RecordDate ?? to,
                        TimeAnalysisEngine.StartOfDay(RecordDate ?? to).AddHours(9),
                        TimeAnalysisEngine.StartOfDay(RecordDate ?? to).AddHours(9).AddSeconds(DurationSeconds),
                        DurationSeconds, State, Title, null, DetailsJson)).ToArray() : [], TimeComplete);
        }
    }
}
