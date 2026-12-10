using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CepApi.Infrastructure.Services;

internal sealed class WorkforceDirectorySyncService(
    AppDbContext db,
    IEnumerable<IExternalWorkforceDirectorySource> directorySources,
    IEnumerable<IExternalWorkforceTimeSource> timeSources,
    WorkforceSnapshotWriter snapshotWriter,
    IClock clock,
    IOptions<WorkforceIntegrationOptions>? options = null,
    ILogger<WorkforceDirectorySyncService>? logger = null) : IWorkforceDirectorySyncService
{
    private readonly IReadOnlyDictionary<ExternalWorkforceSource, IExternalWorkforceDirectorySource> directorySourcesByType =
        directorySources.ToDictionary(x => x.Source);
    private readonly IReadOnlyDictionary<ExternalWorkforceSource, IExternalWorkforceTimeSource> timeSourcesByType =
        timeSources.ToDictionary(x => x.Source);

    public async Task<WorkforceSyncBatch> SynchronizeAsync(
        Guid organizationId,
        Guid requestedByUserId,
        bool fullRefresh,
        IReadOnlyCollection<Guid>? visibleUserIds,
        CancellationToken cancellationToken,
        int? days = null,
        DateTimeOffset? automaticSlot = null)
    {
        // A session lock serializes every API instance, including manual and worker runs.
        await db.Database.OpenConnectionAsync(cancellationToken);
        var acquired = false;
        try
        {
            acquired = await db.Database.SqlQueryRaw<bool>(
                "SELECT pg_try_advisory_lock(718930113) AS \"Value\"").SingleAsync(cancellationToken);
            if (!acquired) throw AlreadyRunning();
            return await SynchronizeLockedAsync(organizationId, requestedByUserId, fullRefresh,
                visibleUserIds, cancellationToken, days, automaticSlot);
        }
        finally
        {
            if (acquired)
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(718930113)", CancellationToken.None);
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<WorkforceSyncBatch> SynchronizeLockedAsync(
        Guid organizationId, Guid requestedByUserId, bool fullRefresh,
        IReadOnlyCollection<Guid>? visibleUserIds, CancellationToken cancellationToken, int? days,
        DateTimeOffset? automaticSlot)
    {
        if (requestedByUserId == Guid.Empty)
        {
            var slot = automaticSlot ?? WorkforceSyncSchedule.CurrentSlot(clock.UtcNow, options?.Value ?? new());
            if (slot is null || await db.WorkforceSyncBatches.AsNoTracking().AnyAsync(x =>
                    x.OrganizationId == organizationId && x.RequestedByUserId == Guid.Empty &&
                    x.StartedAt >= slot.Value, cancellationToken))
                throw new ExternalDirectoryException("sync_slot_consumed", "The current automatic synchronization slot was already processed.");
        }
        var bootstrap = !fullRefresh && visibleUserIds is null &&
            !await db.WorkforcePeople.AnyAsync(x => x.OrganizationId == organizationId, cancellationToken) &&
            await db.ExternalWorkforceIdentities.AsNoTracking()
                .Where(x => x.OrganizationId == organizationId).Select(x => x.Source).Distinct()
                .CountAsync(cancellationToken) < Enum.GetValues<ExternalWorkforceSource>().Length;
        var refreshDirectory = fullRefresh || bootstrap;
        var targetIds = refreshDirectory
            ? null
            : await LoadTargetExternalIdsAsync(organizationId, visibleUserIds, cancellationToken);
        if (targetIds is not null && targetIds[ExternalWorkforceSource.Monday].Length == 0 && visibleUserIds is not null)
            throw new ExternalDirectoryException("sync_scope_empty",
                "An associated active Monday identity is required for this synchronization.");

        await CompleteInterruptedBatchesAsync(organizationId, cancellationToken);
        var batch = await StartBatchAsync(organizationId, requestedByUserId, cancellationToken);

        var period = WorkforceHistoryPolicy.SyncPeriod(clock.UtcNow, refreshDirectory);
        if (days is > 0 and <= WorkforceHistoryPolicy.ManualSyncDays)
            period.From = period.To.AddDays(1 - days.Value);
        using var fetchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var budgets = batch.Sources.ToDictionary(run => run.Source, _ =>
        {
            var budget = CancellationTokenSource.CreateLinkedTokenSource(fetchCancellation.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(
                options?.Value.SynchronizationSourceTimeoutSeconds ?? 120, 1, 120)));
            return budget;
        });
        var pending = new Dictionary<WorkforceSyncSourceRun, Task<SourceFetchOutcome>>();
        var allFetches = new List<Task<SourceFetchOutcome>>();
        var idsBySource = new Dictionary<ExternalWorkforceSource, string[]>();
        try
        {
            foreach (var run in batch.Sources.OrderBy(x => x.Source))
            {
                if (!refreshDirectory)
                {
                    idsBySource[run.Source] = targetIds![run.Source];
                    run.CompleteSnapshot = true;
                    if (idsBySource[run.Source].Length == 0)
                    {
                        run.Status = WorkforceSyncStatus.Succeeded;
                        run.CompletedAt = clock.UtcNow;
                        await db.SaveChangesAsync(cancellationToken);
                        continue;
                    }
                }
                StartFetch(run, refreshDirectory);
            }
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending.Values);
                var run = pending.First(item => item.Value == completed).Key;
                pending.Remove(run);
                var outcome = await completed;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (outcome.Error is { } error) throw error;
                    if (outcome.Directory is { } directory)
                    {
                        // Only the coordinator accesses this scoped DbContext; network fetches run independently.
                        await snapshotWriter.ApplyDirectoryAsync(organizationId, run, directory, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                        idsBySource[run.Source] = directory.Identities.Where(x => x.IsActive)
                            .Select(x => x.ExternalId.Trim()).Distinct(StringComparer.Ordinal).ToArray();
                        if (await db.WorkforcePeople.AnyAsync(x => x.OrganizationId == organizationId, cancellationToken))
                        {
                            var mapped = await LoadTargetExternalIdsAsync(organizationId, visibleUserIds, cancellationToken);
                            idsBySource[run.Source] = idsBySource[run.Source]
                                .Intersect(mapped[run.Source], StringComparer.Ordinal).ToArray();
                        }
                        if (idsBySource[run.Source].Length == 0)
                        {
                            run.Status = WorkforceSyncStatus.Succeeded;
                            run.CompletedAt = clock.UtcNow;
                            await db.SaveChangesAsync(cancellationToken);
                            continue;
                        }
                        StartFetch(run, directory: false);
                        continue;
                    }
                    await snapshotWriter.ApplyTimeAsync(organizationId, run, outcome.Time!,
                        idsBySource[run.Source], cancellationToken);
                    run.Status = WorkforceSyncStatus.Succeeded;
                    if (outcome.Time!.Complete)
                    {
                        await RecordCoverageAsync(organizationId, run.Source, idsBySource[run.Source],
                            outcome.Time.From, outcome.Time.To, visibleUserIds, cancellationToken);
                        if (run.Source == ExternalWorkforceSource.VrMais)
                        {
                            await db.SaveChangesAsync(cancellationToken);
                            await ReconcileJustificationsAsync(organizationId, idsBySource[run.Source],
                                outcome.Time.From, outcome.Time.To, cancellationToken);
                        }
                    }
                }
                catch (ExternalDirectoryException error)
                {
                    MarkFailed(run, error.SourceErrorCode is null ? error.Code :
                        $"{error.Code}:{error.SourceErrorCode}", error.Message, run.ReceivedCount > 0);
                    logger?.LogWarning("Workforce source {Source} failed with {Code}", run.Source, error.Code);
                }
                run.CompletedAt = clock.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }
            batch.Status = CalculateBatchStatus(batch.Sources);
            batch.CompletedAt = clock.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return batch;
        }
        catch
        {
            await fetchCancellation.CancelAsync();
            try { await Task.WhenAll(allFetches); }
            catch (Exception) { /* Observe every fetch before disposing its budget. */ }
            await FinalizeInterruptedBatchAsync(batch.Id, cancellationToken.IsCancellationRequested
                ? "sync_cancelled" : "sync_interrupted");
            throw;
        }
        finally
        {
            foreach (var budget in budgets.Values) budget.Dispose();
        }

        void StartFetch(WorkforceSyncSourceRun run, bool directory)
        {
            var task = FetchSourceAsync(run.Source, directory, period.From, period.To,
                directory ? [] : idsBySource[run.Source], budgets[run.Source].Token, fetchCancellation.Token);
            pending.Add(run, task);
            allFetches.Add(task);
        }
    }

    private async Task CompleteInterruptedBatchesAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var staleBefore = clock.UtcNow.AddHours(-2);
        var staleBatches = await db.WorkforceSyncBatches.Include(x => x.Sources).Where(x =>
            x.OrganizationId == organizationId && x.Status == WorkforceSyncStatus.Running &&
            x.StartedAt < staleBefore).ToListAsync(cancellationToken);

        foreach (var batch in staleBatches)
        {
            batch.Status = WorkforceSyncStatus.Failed;
            batch.CompletedAt = clock.UtcNow;
            foreach (var source in batch.Sources.Where(x => x.Status == WorkforceSyncStatus.Running))
            {
                source.Status = WorkforceSyncStatus.Failed;
                source.ErrorCode = "sync_interrupted";
                source.ErrorMessage = "The synchronization was interrupted before completion.";
                source.CompletedAt = clock.UtcNow;
            }
        }

        if (staleBatches.Count > 0)
            await db.SaveChangesAsync(cancellationToken);

        if (await HasRunningBatchAsync(organizationId, cancellationToken))
            throw AlreadyRunning();
    }

    private async Task<WorkforceSyncBatch> StartBatchAsync(
        Guid organizationId,
        Guid requestedByUserId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var batch = new WorkforceSyncBatch
        {
            OrganizationId = organizationId,
            RequestedByUserId = requestedByUserId,
            StartedAt = now,
            Sources = Enum.GetValues<ExternalWorkforceSource>().Select(source => new WorkforceSyncSourceRun
            {
                OrganizationId = organizationId,
                Source = source,
                StartedAt = now
            }).ToList()
        };
        db.WorkforceSyncBatches.Add(batch);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return batch;
        }
        catch (DbUpdateException exception)
        {
            if (await HasRunningBatchAsync(organizationId, cancellationToken))
                throw AlreadyRunning(exception);
            throw;
        }
    }

    private async Task<SourceFetchOutcome> FetchSourceAsync(
        ExternalWorkforceSource source,
        bool directory,
        DateOnly from,
        DateOnly to,
        string[] activeExternalIds,
        CancellationToken sourceToken,
        CancellationToken requestToken)
    {
        try
        {
            if (directory)
            {
                if (!directorySourcesByType.TryGetValue(source, out var provider))
                    throw new ExternalDirectoryException("source_not_registered", $"{source} integration is not registered.");
                return new(await provider.FetchAsync(sourceToken), null, null);
            }
            if (!timeSourcesByType.TryGetValue(source, out var timeSource))
                throw new ExternalDirectoryException("time_source_not_registered", $"{source} time integration is not registered.");
            return new(null, await timeSource.FetchAsync(from, to, activeExternalIds, sourceToken), null);
        }
        catch (OperationCanceledException) when (!requestToken.IsCancellationRequested && sourceToken.IsCancellationRequested)
        {
            return new(null, null, new ExternalDirectoryException("source_sync_timeout",
                $"{source} synchronization exceeded its time limit. Previously imported records were preserved."));
        }
        catch (ExternalDirectoryException exception)
        {
            return new(null, null, exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, null, new ExternalDirectoryException(directory ? "source_sync_failed" : "time_sync_failed",
                $"{source} synchronization failed.", exception));
        }
    }

    private async Task FinalizeInterruptedBatchAsync(Guid batchId, string code)
    {
        // Discard changes that were not committed. The aborted HTTP token must not prevent cleanup.
        db.ChangeTracker.Clear();
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var stored = await db.WorkforceSyncBatches.Include(x => x.Sources)
                .SingleAsync(x => x.Id == batchId, cleanup.Token);
            foreach (var run in stored.Sources.Where(x => x.Status == WorkforceSyncStatus.Running))
            {
                MarkFailed(run, code, "The synchronization was interrupted before completion.", run.ReceivedCount > 0);
                run.CompletedAt = clock.UtcNow;
            }
            stored.Status = CalculateBatchStatus(stored.Sources);
            stored.CompletedAt = clock.UtcNow;
            await db.SaveChangesAsync(cleanup.Token);
        }
        catch (Exception)
        {
            logger?.LogError("Workforce synchronization cleanup failed; interrupted-run recovery remains necessary");
        }
    }

    private async Task<Dictionary<ExternalWorkforceSource, string[]>> LoadTargetExternalIdsAsync(
        Guid organizationId,
        IReadOnlyCollection<Guid>? visibleUserIds,
        CancellationToken cancellationToken)
    {
        var people = db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId && x.IsActive &&
            (x.UserId == null || db.Users.Any(u => u.Id == x.UserId && u.Status == UserStatus.Active)));
        if (visibleUserIds is not null)
        {
            var userIds = visibleUserIds.ToArray();
            people = people.Where(x => x.UserId != null && userIds.Contains(x.UserId.Value));
        }

        var mondayIds = people.Select(x => x.MondayIdentityId);
        var vrMaisIds = people.Where(x => x.EmploymentType == EmploymentType.Clt && x.VrMaisIdentityId != null)
            .Select(x => x.VrMaisIdentityId!.Value);
        var activeIdentities = await db.ExternalWorkforceIdentities.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.IsActive &&
                (x.Source == ExternalWorkforceSource.Monday && mondayIds.Contains(x.Id) ||
                 x.Source == ExternalWorkforceSource.VrMais && vrMaisIds.Contains(x.Id)))
            .Select(x => new { x.Source, x.ExternalId })
            .ToArrayAsync(cancellationToken);

        return Enum.GetValues<ExternalWorkforceSource>().ToDictionary(
            source => source,
            source => activeIdentities.Where(x => x.Source == source).Select(x => x.ExternalId)
                .Distinct(StringComparer.Ordinal).ToArray());
    }

    private async Task RecordCoverageAsync(Guid organizationId, ExternalWorkforceSource source,
        string[] externalIds, DateOnly from, DateOnly to, IReadOnlyCollection<Guid>? visibleUserIds,
        CancellationToken cancellationToken)
    {
        var people = db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId && x.IsActive &&
            (x.UserId == null || db.Users.Any(u => u.Id == x.UserId && u.Status == UserStatus.Active)));
        if (visibleUserIds is not null)
        {
            var ids = visibleUserIds.ToArray();
            people = people.Where(x => x.UserId != null && ids.Contains(x.UserId.Value));
        }
        people = source == ExternalWorkforceSource.Monday
            ? people.Where(x => externalIds.Contains(x.MondayIdentity.ExternalId))
            : people.Where(x => x.EmploymentType == EmploymentType.Clt && x.VrMaisIdentityId != null &&
                externalIds.Contains(x.VrMaisIdentity.ExternalId));
        var personIds = await people.Select(x => x.Id).ToArrayAsync(cancellationToken);
        foreach (var personId in personIds)
            db.WorkforceSyncPersonCoverages.Add(new WorkforceSyncPersonCoverage
            {
                OrganizationId = organizationId, WorkforcePersonId = personId, Source = source,
                CoverageFrom = from, CoverageTo = to, CompletedAt = clock.UtcNow
            });
    }

    private async Task ReconcileJustificationsAsync(Guid organizationId, string[] externalIds,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var items = await db.PunchJustifications.Where(x => x.OrganizationId == organizationId &&
            x.State == PunchJustificationState.Pendente && x.ExpiresAt <= now &&
            x.Date >= from && x.Date <= to).ToListAsync(ct);
        if (items.Count == 0) return;
        var personIds = items.Select(x => x.WorkforcePersonId).Distinct().ToArray();
        var people = await db.WorkforcePeople.AsNoTracking().Include(x => x.VrMaisIdentity)
            .Where(x => personIds.Contains(x.Id) && x.VrMaisIdentityId != null)
            .ToDictionaryAsync(x => x.Id, ct);
        var identityIds = people.Values.Where(x => externalIds.Contains(x.VrMaisIdentity.ExternalId))
            .Select(x => x.VrMaisIdentityId!.Value).ToArray();
        var records = await db.WorkforceTimeRecords.AsNoTracking().Where(x =>
            x.OrganizationId == organizationId && x.Source == ExternalWorkforceSource.VrMais &&
            identityIds.Contains(x.ExternalIdentityId) && x.WorkDate >= from && x.WorkDate <= to && !x.IsRemoved)
            .ToArrayAsync(ct);
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(ct);
        foreach (var item in items)
        {
            if (!people.TryGetValue(item.WorkforcePersonId, out var person) ||
                !identityIds.Contains(person.VrMaisIdentityId!.Value)) continue;
            var punchTimes = records.Where(x => x.ExternalIdentityId == person.VrMaisIdentityId && x.WorkDate == item.Date)
                .SelectMany(x => PunchJustificationRules.ParseVrPunches(x.DetailsJson) ?? []).ToArray();
            item.State = PunchJustificationRules.MatchesVr(item, punchTimes)
                ? PunchJustificationState.Ajustada : PunchJustificationState.NaoAjustada;
            item.ResolvedAt = now;
            db.AuditEvents.Add(new AuditEvent
            {
                OrganizationId = organizationId, TargetUserId = item.UserId,
                Action = "time_control.punch_justification_state_changed",
                DetailsJson = System.Text.Json.JsonSerializer.Serialize(new { item.Id, state = item.State.ToString() }),
                CreatedAt = now
            });
            if (item.State != PunchJustificationState.NaoAjustada || item.NoticeCreated || !person.IsActive)
                continue;
            var key = $"punch_justification:{item.Id}";
            var message = $"Seu ponto de {item.Date:dd/MM} às {item.Time:HH:mm} não foi ajustado no VR Mais. Peça o ajuste ao RH.";
            var dispatch = new TimeNotificationDispatch
            {
                OrganizationId = organizationId, UserId = item.UserId, DeduplicationKey = key,
                RequestHash = new string('0', 64), Message = message, Period = AnalysisPeriod.Daily,
                ToleranceMinutes = settings.ToleranceMinutes, SettingsVersion = settings.Version,
                Status = NotificationDispatchStatus.Completed, CreatedAt = now, CompletedAt = now,
                RecipientCount = 1
            };
            var analysis = new TimeAnalysisResponse(item.Date, item.Date, now, settings.ToleranceMinutes,
                [], null, null, null, null, false, settings.Version, []);
            var report = new TimeAnalysisReport
            {
                OrganizationId = organizationId, DispatchId = dispatch.Id, WorkforcePersonId = person.Id,
                UserId = item.UserId, DisplayName = person.DisplayName, Period = AnalysisPeriod.Daily,
                CreatedAt = now, AnalysisJson = TimeAnalysisJson.Write(analysis)
            };
            db.Add(dispatch);
            db.Add(report);
            db.Add(new TimeNotification
            {
                OrganizationId = organizationId, UserId = item.UserId, Report = report,
                Message = message, CreatedAt = now
            });
            item.NoticeCreated = true;
        }
    }

    private Task<bool> HasRunningBatchAsync(Guid organizationId, CancellationToken cancellationToken)
        => db.WorkforceSyncBatches.AsNoTracking().AnyAsync(
            x => x.OrganizationId == organizationId && x.Status == WorkforceSyncStatus.Running,
            cancellationToken);

    private static void MarkFailed(
        WorkforceSyncSourceRun run,
        string code,
        string message,
        bool partiallySucceeded = false)
    {
        run.Status = partiallySucceeded ? WorkforceSyncStatus.PartiallySucceeded : WorkforceSyncStatus.Failed;
        run.ErrorCode = code;
        run.ErrorMessage = Truncate(message, 500);
    }

    private static WorkforceSyncStatus CalculateBatchStatus(ICollection<WorkforceSyncSourceRun> sources)
    {
        var successful = sources.Count(x => x.Status == WorkforceSyncStatus.Succeeded);
        if (successful == sources.Count) return WorkforceSyncStatus.Succeeded;

        var useful = sources.Any(x =>
            x.Status is WorkforceSyncStatus.Succeeded or WorkforceSyncStatus.PartiallySucceeded);
        return useful ? WorkforceSyncStatus.PartiallySucceeded : WorkforceSyncStatus.Failed;
    }

    private static ExternalDirectoryException AlreadyRunning(Exception? innerException = null)
        => new("sync_already_running", "A workforce synchronization is already running.", innerException);

    private static string Truncate(string value, int maxLength)
        => value[..Math.Min(value.Length, maxLength)];

    private sealed record SourceFetchOutcome(
        ExternalWorkforceDirectorySnapshot? Directory,
        ExternalWorkforceTimeSnapshot? Time,
        ExternalDirectoryException? Error);
}
