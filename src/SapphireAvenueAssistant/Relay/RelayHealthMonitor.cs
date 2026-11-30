namespace SapphireAvenueAssistant.Relay;

// Runs the capture-miss sweep. Each pass checks the lines that have just become too old for
// backfill to change, so once a minute keeps every line inside the sweep horizon.
public sealed class RelayHealthMonitor(
    RelayStore store,
    TimeProvider timeProvider,
    ILogger<RelayHealthMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await store.SweepCaptureMissesAsync(timeProvider.GetUtcNow(), stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Relay health: capture-miss sweep failed; retrying in {IntervalSeconds}s.", SweepInterval.TotalSeconds);
            }

            await Task.Delay(SweepInterval, timeProvider, stoppingToken);
        }
    }
}
