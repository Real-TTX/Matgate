using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// The daily clean-up of the Desk-IDs of PCs (docs/thixdesk-plan.md, step 10): an id that nobody used for 90 days expires and is not given to another PC for a year. The registry also
// does this by itself whenever it is asked and a day has passed; this service makes sure it happens on a server nobody asks for days.
public sealed class DeskIdCleanup(DeskRegistry registry, ILogger<DeskIdCleanup> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    // The uses the registry still holds back (it writes the table of PCs at most every few minutes) are written when the server stops.
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        registry.Flush();
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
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
