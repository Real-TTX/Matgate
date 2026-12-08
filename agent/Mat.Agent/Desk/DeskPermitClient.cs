using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// What the server answered to the permit: the device (Response), or why not (Error: the server's word - permit_invalid, session_ended, unattended_off, not_allowed, too_many_devices,
// too_many_requests, not_supported - or "unreachable" when the server did not answer at all).
public sealed record PermitOutcome(PermitResponse? Response, HttpStatusCode? Status, string? Error)
{
    public bool Ok => Response is not null;
}

// The installer's side of POST /api/desk/permit (docs/thixdesk-plan.md step 11 B): the one-time permit that the server gave the QuickDesk host after the person's yes, traded - in the elevated
// setup, so that nothing exists on the server unless the installation really runs - for the device with the agent's token. Undo: the installation failed after that; the device is taken back.
public static class DeskPermitClient
{
    public static async Task<PermitOutcome> RedeemAsync(Uri server, PermitRequest request, HttpMessageHandler? handler, CancellationToken cancellationToken)
    {
        using var http = Client(handler);
        try
        {
            using var response = await http.PostAsJsonAsync(Address(server, DeskApi.PermitPath), request, DeskApi.Json, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return new PermitOutcome(await response.Content.ReadFromJsonAsync<PermitResponse>(DeskApi.Json, cancellationToken), response.StatusCode, null);
            }

            return new PermitOutcome(null, response.StatusCode, await ErrorOfAsync(response, cancellationToken));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new PermitOutcome(null, null, "unreachable");
        }
    }

    // True when the server took the device back (204).
    public static async Task<bool> UndoAsync(Uri server, PermitUndoRequest request, HttpMessageHandler? handler, CancellationToken cancellationToken)
    {
        using var http = Client(handler);
        try
        {
            using var response = await http.PostAsJsonAsync(Address(server, DeskApi.PermitUndoPath), request, DeskApi.Json, cancellationToken);
            return response.StatusCode == HttpStatusCode.NoContent;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    // The exit code of the setup for an answer that is no device (ElevatedAgent.Setup...).
    public static int ExitCodeOf(PermitOutcome outcome) => outcome.Error switch
    {
        "unreachable" => 6,
        "permit_invalid" => 5,
        "session_ended" => 7,
        "unattended_off" or "not_allowed" or "too_many_devices" or "not_supported" or "too_many_requests" => 8,
        _ => outcome.Status is null ? 6 : 5,
    };

    private static HttpClient Client(HttpMessageHandler? handler) =>
        new(handler ?? new SocketsHttpHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(30) };

    private static Uri Address(Uri server, string path) =>
        new UriBuilder(server) { Path = server.AbsolutePath.TrimEnd('/') + path, Query = "" }.Uri;

    private static async Task<string?> ErrorOfAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(DeskApi.Json, cancellationToken);
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
