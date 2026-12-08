using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// The daily clean-up of the Desk-IDs of PCs (docs/thixdesk-plan.md, step 10): an id that nobody used for 90 days expires and is not given to another PC for a year. The registry also
// does this by itself whenever it is asked and a day has passed; this service makes sure it happens on a server nobody asks for days.
public sealed class DeskIdCleanup(DeskRegistry registry, ILogger<DeskIdCleanup> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    // How often a use that is only in memory is written (the registry holds uses back; on a quiet server nothing else would write them, and a crash would lose them).
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMinutes(5);

    // The uses the registry still holds back (it writes the table of PCs at most every few minutes) are written when the server stops.
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        registry.Flush();
        return base.StopAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(CleanUpAsync(stoppingToken), FlushAsync(stoppingToken));

    private async Task FlushAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                registry.Flush();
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
                var expired = registry.Cleanup();
                if (expired > 0)
                {
                    logger.LogInformation("Desk-IDs expired after {Days} days without use: {Count}.", (int)Mat.Remote.Contracts.Desk.DeskApi.IdKeepTime.TotalDays, expired);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
