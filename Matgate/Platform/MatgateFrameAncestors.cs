using Matgate.Services;
using MatPlatform;

namespace Matgate.Platform;

// MAT_FRAME_ANCESTORS (MatDesign docs/PLATFORM.md "Shown inside another app") the way Matgate needs it: MatPlatform's own filter writes
// "frame-ancestors 'self' <MatOS>" on every answer, but a website under a host name of its own (MATGATE_WEBSITE_HOST,
// <label>.web.example.com) lives in a frame of Matgate's page - another origin than the site's 'self' - and has to stay framable as
// before (WebsiteSiteService strips the site's own frame headers for that reason). So: the same headers, at the very start of the
// pipeline so they have the last word, for everything but those hosts. Program.cs takes MatPlatform's filter out for this one.
public sealed class MatgateFrameAncestors(IConfiguration configuration, ILoggerFactory loggers) : IStartupFilter
{
    // Whether an answer to this host gets the headers.
    public static bool Applies(HostString host) => WebsiteSiteService.LabelOf(host) is null;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            var origins = MatFrameAncestors.From(configuration);
            var logger = loggers.CreateLogger("Matgate.FrameAncestors");
            if (origins.Count > 0)
            {
                logger.LogInformation("{Variable}: {Origins} may show Matgate in a frame (not its websites under host names of their own)",
                    MatFrameAncestors.Variable, string.Join(' ', origins));
                app.Use((context, nextMiddleware) =>
                {
                    if (Applies(context.Request.Host))
                    {
                        var response = context.Response;
                        response.OnStarting(() =>
                        {
                            MatFrameAncestors.ApplyTo(response.Headers, origins);
                            return Task.CompletedTask;
                        });
                    }

                    return nextMiddleware(context);
                });
            }
            else if (!string.IsNullOrWhiteSpace(configuration[MatFrameAncestors.Variable]))
            {
                logger.LogWarning("{Variable} names no origin (scheme://host[:port]); no other site may show Matgate in a frame", MatFrameAncestors.Variable);
            }

            next(app);
        };
}
