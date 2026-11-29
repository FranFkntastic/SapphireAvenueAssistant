using SapphireAvenueAssistant.Relay;

namespace SapphireAvenueAssistant.Discord;

// Finishes in-game "!sadb pause/resume" commands. Their acceptance is recorded with the
// observation; the Discord permission check happens here, outside the store lock, and the
// mutation, outcome and reply then commit together. Rows still pending after a restart are
// picked up again, and the store seals anything older than Relay:InGameCommandMaxAgeSeconds
// as stale instead of applying it late.
public sealed class InGameCommandWorker(
    RelayStore store,
    IDiscordMemberAuthority memberAuthority,
    TimeProvider timeProvider,
    ILogger<InGameCommandWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim wake = new(0, 1);

    public void Wake()
    {
        try
        {
            wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var pending = await store.ListPendingGameMutationsAsync(10, stoppingToken);
                foreach (var mutation in pending)
                {
                    var authority = await memberAuthority.CheckManageGuildAsync(
                        mutation.DiscordUserId, stoppingToken);
                    await store.CompleteGameMutationAsync(
                        mutation.ObservationId,
                        authority,
                        timeProvider.GetUtcNow(),
                        stoppingToken);
                }

                if (pending.Count > 0)
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "In-game command processing failed; pending commands will be retried.");
            }

            try
            {
                await wake.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
