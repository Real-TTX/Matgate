using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// The daily clean-up of the Desk-IDs of PCs (docs/thixdesk-plan.md, step 10): an id that nobody used for 90 days expires and is not given to another PC for a year. The registry also
// does this by itself whenever it is asked and a day has passed; this service makes sure it happens on a server nobody asks for days. And it writes what the registry holds back
// (uses, new entries) every few minutes - outside the registry's lock.
public sealed class DeskIdCleanup(DeskRegistry registry, ILogger<DeskIdCleanup> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    // How often what is only in memory is written (the registry holds uses and new entries back; on a quiet server nothing else would write them, and a crash would lose them).
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMinutes(5);

    // What the registry still holds back is written when the server stops - whatever else happens on the way out.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            registry.Flush();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The Desk-IDs could not be written when the server stopped.");
        }
        finally
        {
            await base.StopAsync(cancellationToken);
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(CleanUpAsync(stoppingToken), FlushAsync(stoppingToken));

    // One tick that fails (a store that throws) is logged and the loop goes on: it must not end the timer for the rest of the run.
    private async Task FlushAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    registry.Flush();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError(exception, "The Desk-IDs could not be written; the next try is in {Minutes} minutes.", FlushInterval.TotalMinutes);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CleanUpAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    var expired = registry.Cleanup();
                    if (expired > 0)
                    {
                        logger.LogInformation("Desk-IDs expired after {Days} days without use: {Count}.", (int)Mat.Remote.Contracts.Desk.DeskApi.IdKeepTime.TotalDays, expired);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError(exception, "The clean-up of the Desk-IDs failed; the next try is tomorrow.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
