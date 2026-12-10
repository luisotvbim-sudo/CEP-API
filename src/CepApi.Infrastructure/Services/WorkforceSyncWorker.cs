using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CepApi.Infrastructure.Services;

public static class WorkforceSyncSchedule
{
    public static DateTimeOffset? CurrentSlot(DateTimeOffset utcNow, WorkforceIntegrationOptions options)
    {
        var local = TimeZoneInfo.ConvertTime(utcNow, TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"));
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return null;
        var start = Math.Clamp(options.AutomaticSyncStartHour, 0, 23) * 60;
        var end = Math.Clamp(options.AutomaticSyncEndHour, 0, 23) * 60;
        var elapsed = local.Hour * 60 + local.Minute - start;
        var interval = Math.Clamp(options.AutomaticSyncIntervalMinutes, 1, 1440);
        if (elapsed < 0 || local.Hour * 60 + local.Minute > end || elapsed % interval != 0) return null;
        return utcNow.AddSeconds(-utcNow.Second).AddMilliseconds(-utcNow.Millisecond);
    }
}

internal sealed class WorkforceSyncWorker(IServiceScopeFactory scopes, IClock clock,
    IOptions<WorkforceIntegrationOptions> options, ILogger<WorkforceSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            if (options.Value.AutomaticSyncEnabled &&
                WorkforceSyncSchedule.CurrentSlot(clock.UtcNow, options.Value) is { } slot)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var organizationIds = await db.Organizations.AsNoTracking()
                        .Where(x => x.Status == OrganizationStatus.Active)
                        .Select(x => x.Id).ToArrayAsync(stoppingToken);
                    foreach (var organizationId in organizationIds)
                    {
                        try
                        {
                            await using var runScope = scopes.CreateAsyncScope();
                            await runScope.ServiceProvider.GetRequiredService<IWorkforceDirectorySyncService>()
                                .SynchronizeAsync(organizationId, Guid.Empty, false, null, stoppingToken,
                                    automaticSlot: slot);
                        }
                        catch (ExternalDirectoryException error) when (error.Code is "sync_already_running" or "sync_slot_consumed") { }
                        catch (Exception) when (!stoppingToken.IsCancellationRequested)
                        {
                            logger.LogWarning("Automatic workforce synchronization failed for an organization.");
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    logger.LogWarning("Automatic workforce synchronization tick failed.");
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
