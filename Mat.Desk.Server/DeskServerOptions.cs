using Mat.Remote.Contracts.Desk;
using Microsoft.AspNetCore.Http;

namespace Mat.Desk.Server;

// What the host program (Matgate, MatDesk) tells the library about itself. Set in AddDeskServer.
public sealed class DeskServerOptions
{
    // What the server calls itself in GET /app/api/desk/info: DeskApi.KindMatgate or DeskApi.KindMatDesk.
    public string Kind { get; set; } = DeskApi.KindMatgate;

    // The name an app shows for this server when the administrator has not set one ("Matgate", "MatDesk").
    public string DefaultName { get; set; } = "Matgate";

    // The version the server reports in GET /app/api/desk/info.
    public Func<string> Version { get; set; } = () => "0";

    // The address a request came from (for the throttles, the journal and the log). A server behind a proxy says here how it finds the real one.
    public Func<HttpContext, string> ClientAddress { get; set; } = context => context.Connection.RemoteIpAddress?.ToString() ?? "";

    // This server's address as the person who loads QuickDesk will reach it - it goes into the name of the file, so it has to be the one the other
    // computer can use (a public address that is set, else the address of the request).
    public Func<HttpContext, Uri> PublicAddress { get; set; } = context => new Uri($"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}");

    // Where the QuickDesk program comes from (docs/thixdesk-plan.md, step 6): a feed - an address or a folder on this machine - with the manifest quickdesk.json and the
    // files of the release. By default the rolling release "quickdesk-latest" of the Matgate repository.
    public string QuickDeskFeed { get; set; } = "https://github.com/Real-TTX/Matgate/releases/download/quickdesk-latest/";

    // Where the checked files of the release are kept (one per system) so that they survive a restart. The default is the temporary folder: a host program that
    // runs in a container puts its data folder here.
    public string QuickDeskCacheFolder { get; set; } = Path.Combine(Path.GetTempPath(), "quickdesk");

    // How long the manifest of the release counts before it is read again.
    public int QuickDeskCacheSeconds { get; set; } = 1800;

    // What a person gets to read when the server's address cannot go into the name of a QuickDesk file because it is not an https address (400). A host program says where
    // that address is set (Matgate: MAT_PUBLIC_URL).
    public string QuickDeskNeedsHttpsMessage { get; set; } = "QuickDesk needs the https address of this server.";

    // GET /api/desk/attach with a token that is not a QuickDesk token (mdq_...): the connection of an installed agent, which only the host program knows
    // how to check. It answers the request (accepts the socket, or sets a status). Without it such a token gets 401.
    public Func<HttpContext, Task>? AttachAgent { get; set; }

    // Step 11 B: how long the person at a PC has to answer the question "permanent access?" before it closes (DeskApi.PermanentAnswerTime). Tests make it short.
    public TimeSpan PermanentAnswerTime { get; set; } = DeskApi.PermanentAnswerTime;
}
