using Mosaic.Server.Attachments;

namespace Mosaic.Server.Auth;

/// <summary>Runs bounded cleanup hourly; startup never fails because cleanup failed.</summary>
public sealed class AuthenticationMaintenanceService(
    IAuthenticationHistoryCleanup history,
    IAttachmentStagingStore attachments,
    ILogger<AuthenticationMaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await history.CleanupAsync(stoppingToken).ConfigureAwait(false);
                await attachments.CleanupAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { logger.LogWarning(exception, "periodic cleanup failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
