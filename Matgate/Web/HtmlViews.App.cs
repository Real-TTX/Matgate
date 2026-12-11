using System.Globalization;
using Mat.Desk.Server;
using Matgate.Models;
using Matgate.Services;

namespace Matgate.Web;

// The pages of the app sign-in: "Allow ThixGate on ANNA-PC?" and the devices in Account -> Security.
public sealed partial class HtmlViews
{
    // The fields that go along from the question to its answer, unchanged.
    public sealed record AppAuthorizeRequest(string Client, string RedirectUri, string CodeChallenge, string State, string Device);

    public string AppAuthorize(HttpContext context, MatgateUser user, AppAuthorizeRequest request, string appName)
    {
        var de = Language(context) == "de";
        var who = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName;
        var device = AppDeviceStore.CleanName(request.Device);
        string Hidden(string name, string value) => $"""<input type="hidden" name="{A(name)}" value="{A(value)}">""";
        var fields = Csrf(context)
            + Hidden("client", request.Client)
            + Hidden("redirect_uri", request.RedirectUri)
            + Hidden("code_challenge", request.CodeChallenge)
            + Hidden("state", request.State)
            + Hidden("device", request.Device);
        // ThixGate works with the connections; ThixDesk (remote maintenance, the Desk-API) with the waiting hosts and the devices that are online.
        var permissionsConnections = $$"""<li>{{E(de ? "die Remote-Desktops und Terminals (RDP, VNC, SSH) sehen, mit denen du arbeiten darfst – ohne Passwörter," : "see the remote desktops and terminals (RDP, VNC, SSH) you may work in – without passwords,")}}</li><li>{{E(de ? "sich über Matgate mit genau diesen Verbindungen verbinden." : "connect to exactly these connections through Matgate.")}}</li>""";
        var permissionsDesk = $$"""<li>{{E(de ? "die Rechner sehen, die auf dich warten (QuickDesk mit deiner Einladung) oder die du fernwarten darfst," : "see the machines waiting for you (QuickDesk with your invitation) or that you may maintain,")}}</li><li>{{E(de ? "Einladungen für QuickDesk erzeugen und dich mit einem Rechner verbinden – dort fragt zuerst die Person am Rechner." : "make invitations for QuickDesk and connect to a machine – the person at the machine is asked first.")}}</li>""";
        var body = $$"""
            <div class="conn-page" data-app-authorize>
                <section class="page-head">
                    <div>
                        <p class="eyebrow">{{E(de ? "App-Anmeldung" : "App sign-in")}}</p>
                        <h1>{{E(de ? $"{appName} auf „{device}“ zulassen?" : $"Allow {appName} on \"{device}\"?")}}</h1>
                    </div>
                </section>
                <section class="panel server-form-section">
                    <p>{{E(de
                        ? $"{appName} meldet sich auf diesem Gerät als {who} ({user.UserName}) bei Matgate an. Es darf dann:"
                        : $"{appName} signs in to Matgate on this device as {who} ({user.UserName}). It may then:")}}</p>
                    <ul>
                        {{(request.Client == "thixdesk" ? permissionsDesk : permissionsConnections)}}
                    </ul>
                    <p class="muted">{{E(de
                        ? "Unter Einstellungen → Sicherheit → Geräte meldest du das Gerät jederzeit wieder ab."
                        : "Under Settings → Security → Devices you can sign the device out again at any time.")}}</p>
                </section>
                <section class="panel conn-actions">
                    <form method="post" action="/app/authorize" class="form-actions">
                        {{fields}}
                        <button type="submit" name="decision" value="allow" class="primary" data-app-allow>{{Icon("check")}}{{E(de ? "Zulassen" : "Allow")}}</button>
                        <button type="submit" name="decision" value="deny" data-app-deny>{{Icon("x")}}{{E(de ? "Abbrechen" : "Cancel")}}</button>
                    </form>
                </section>
            </div>
            """;
        return Layout(context, user, de ? "App zulassen" : "Allow app", body);
    }

    // The device sign-in (/app/device): "Allow MatGate on Anna's iPhone?" with the code the app shows, so the person can check it is theirs.
    public string AppDeviceAuthorize(HttpContext context, MatgateUser user, AppDeviceStore.DeviceSignIn signIn, string appName)
    {
        var de = Language(context) == "de";
        var userCode = signIn.UserCode;
        var deviceName = signIn.DeviceName;
        var asked = signIn.StartedAt.ToLocalTime().ToString(de ? "dd.MM.yyyy HH:mm:ss" : "d MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        var from = string.IsNullOrEmpty(signIn.StartAddress) ? "" : (de ? $" von {signIn.StartAddress}" : $" from {signIn.StartAddress}");
        var who = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName;
        var fields = Csrf(context) + $"""<input type="hidden" name="code" value="{A(userCode)}">""";
        var body = $$"""
            <div class="conn-page" data-app-device-authorize>
                <section class="page-head">
                    <div>
                        <p class="eyebrow">{{E(de ? "App-Anmeldung" : "App sign-in")}}</p>
                        <h1>{{E(de ? $"{appName} auf „{deviceName}“ zulassen?" : $"Allow {appName} on \"{deviceName}\"?")}}</h1>
                    </div>
                </section>
                <section class="panel server-form-section">
                    <p>{{E(de ? "Zeigt die App diesen Code?" : "Does the app show this code?")}}</p>
                    <p style="font-size:2rem;font-weight:700;letter-spacing:.12em;font-family:ui-monospace,monospace" data-app-device-code>{{E(userCode)}}</p>
                    <p class="muted" data-app-device-asked>{{E(de ? $"Angefragt am {asked}{from}. Den Gerätenamen hat die App angegeben." : $"Asked on {asked}{from}. The app gave the device name.")}}</p>
                    <p class="muted">{{E(de
                        ? "Nur zulassen, wenn du die Anmeldung gerade selbst auf deinem Gerät gestartet hast. Wer dir einen Code schickt, will an deine Verbindungen."
                        : "Only allow it if you just started the sign-in on your own device yourself. Someone who sends you a code wants your connections.")}}</p>
                    <p>{{E(de
                        ? $"{appName} meldet sich auf diesem Gerät als {who} ({user.UserName}) bei Matgate an. Es darf dann:"
                        : $"{appName} signs in to Matgate on this device as {who} ({user.UserName}). It may then:")}}</p>
                    <ul>{{AppConnectionPermissions(de)}}</ul>
                    <p class="muted">{{E(de
                        ? "Unter Einstellungen → Sicherheit → Geräte meldest du das Gerät jederzeit wieder ab."
                        : "Under Settings → Security → Devices you can sign the device out again at any time.")}}</p>
                </section>
                <section class="panel conn-actions">
                    <form method="post" action="/app/device" class="form-actions">
                        {{fields}}
                        <button type="submit" name="decision" value="allow" class="primary" data-app-allow>{{Icon("check")}}{{E(de ? "Zulassen" : "Allow")}}</button>
                        <button type="submit" name="decision" value="deny" data-app-deny>{{Icon("x")}}{{E(de ? "Ablehnen" : "Refuse")}}</button>
                    </form>
                </section>
            </div>
            """;
        return Layout(context, user, de ? "App zulassen" : "Allow app", body);
    }

    // Without a code (or with one that is wrong, run out or answered already): a field to type the code the app shows.
    public string AppDeviceCode(HttpContext context, MatgateUser user, bool wrong)
    {
        var de = Language(context) == "de";
        var body = $$"""
            <div class="conn-page" data-app-device-code-page>
                <section class="page-head"><div><p class="eyebrow">{{E(de ? "App-Anmeldung" : "App sign-in")}}</p><h1>{{E(de ? "Code der App eingeben" : "Enter the app's code")}}</h1></div></section>
                <section class="panel server-form-section">
                    {{(wrong ? $"""<p class="form-error" data-app-device-wrong>{E(de ? "Diesen Code gibt es nicht (mehr). Starte die Anmeldung in der App neu, wenn er abgelaufen ist." : "There is no such code (any more). Start the sign-in in the app again if it ran out.")}</p>""" : "")}}
                    <form method="get" action="/app/device" class="form-actions">
                        <input name="code" autocomplete="off" autocapitalize="characters" spellcheck="false" placeholder="ABCD-1234" maxlength="12" required aria-label="{{A(de ? "Code" : "Code")}}">
                        <button type="submit" class="primary">{{E(de ? "Weiter" : "Continue")}}</button>
                    </form>
                </section>
            </div>
            """;
        return Layout(context, user, de ? "App-Anmeldung" : "App sign-in", body);
    }

    // After the answer: nothing to send the browser back to - the app notices by itself.
    public string AppDeviceDone(HttpContext context, MatgateUser user, string appName, string deviceName, bool allowed)
    {
        var de = Language(context) == "de";
        var title = allowed
            ? (de ? $"{appName} auf „{deviceName}“ ist angemeldet" : $"{appName} on \"{deviceName}\" is signed in")
            : (de ? "Anmeldung abgelehnt" : "Sign-in refused");
        var text = allowed
            ? (de ? "Du kannst dieses Fenster schließen und zur App zurückkehren." : "You can close this window and go back to the app.")
            : (de ? "Die App wird nicht angemeldet." : "The app is not signed in.");
        var body = $$"""
            <div class="conn-page" data-app-device-done="{{(allowed ? "allowed" : "refused")}}">
                <section class="page-head"><div><p class="eyebrow">{{E(de ? "App-Anmeldung" : "App sign-in")}}</p><h1>{{E(title)}}</h1></div></section>
                <section class="panel"><p>{{E(text)}}</p></section>
            </div>
            """;
        return Layout(context, user, de ? "App-Anmeldung" : "App sign-in", body);
    }

    private static string AppConnectionPermissions(bool de) =>
        $$"""<li>{{E(de ? "die Remote-Desktops und Terminals (RDP, VNC, SSH) sehen, mit denen du arbeiten darfst – ohne Passwörter," : "see the remote desktops and terminals (RDP, VNC, SSH) you may work in – without passwords,")}}</li><li>{{E(de ? "sich über Matgate mit genau diesen Verbindungen verbinden." : "connect to exactly these connections through Matgate.")}}</li>""";

    // After the answer: the browser went back to the app; this page is what stays in the tab.
    public string AppAuthorizeProblem(HttpContext context, MatgateUser user, string message)
    {
        var de = Language(context) == "de";
        var body = $$"""
            <div class="conn-page" data-app-problem>
                <section class="page-head"><div><p class="eyebrow">{{E(de ? "App-Anmeldung" : "App sign-in")}}</p><h1>{{E(de ? "Das hat nicht geklappt" : "That did not work")}}</h1></div></section>
                <section class="panel"><p>{{E(message)}}</p></section>
            </div>
            """;
        return Layout(context, user, de ? "App-Anmeldung" : "App sign-in", body);
    }

    // Account -> Security: the devices an app was allowed on, each with a button that signs it out.
    private static string AppDevicesCard(HttpContext context, MatgateUser user)
    {
        var devices = context.RequestServices.GetService<AppDeviceStore>()?.ForUser(user.Id) ?? [];
        var de = Language(context) == "de";
        string When(DateTimeOffset? when) => when is { } value
            ? value.ToLocalTime().ToString(de ? "dd.MM.yyyy HH:mm" : "d MMM yyyy HH:mm", CultureInfo.InvariantCulture)
            : "–";
        var removeLabel = de ? "Abmelden" : "Sign out";
        var rows = string.Join("", devices.Select(device =>
        {
            var app = AppClients.Allowed.TryGetValue(device.App, out var appName) ? appName : device.App;
            var confirm = de ? $"„{device.Name}“ abmelden? {app} braucht dort danach eine neue Anmeldung." : $"Sign out \"{device.Name}\"? {app} needs a new sign-in there afterwards.";
            return $$"""
                <tr data-app-device="{{A(device.Id)}}">
                    <td>{{E(device.Name)}}</td>
                    <td>{{E(app)}}</td>
                    <td>{{E(When(device.CreatedAt))}}</td>
                    <td>{{E(When(device.LastUsedAt))}}{{(string.IsNullOrEmpty(device.LastAddress) ? "" : $" <span class=\"muted\">{E(device.LastAddress)}</span>")}}</td>
                    <td class="table-actions"><div class="row-actions"><form method="post" action="/account/devices/{{A(device.Id)}}/remove" data-confirm="{{A(confirm)}}" data-confirm-label="{{A(removeLabel)}}">{{Csrf(context)}}<button type="submit" class="icon-button danger-action" title="{{A(removeLabel)}}" aria-label="{{A(removeLabel)}}" data-app-device-remove>{{Icon("x")}}</button></form></div></td>
                </tr>
                """;
        }));
        var headers = $$"""<th>{{(de ? "Gerät" : "Device")}}</th><th>App</th><th>{{(de ? "Zugelassen" : "Allowed")}}</th><th>{{(de ? "Zuletzt" : "Last used")}}</th><th class="table-actions">{{T(context, "Actions")}}</th>""";
        var table = DataTable(
            de ? "Gerät suchen..." : "Search devices...",
            headers,
            rows,
            de ? "Noch kein Gerät. ThixGate oder MatGate erscheint hier, sobald du es zulässt." : "No device yet. ThixGate or MatGate shows up here once you allow it.",
            5);
        return SettingsCard(
            de ? "Geräte" : "Devices",
            table,
            de
                ? "Apps wie ThixGate und MatGate, die du zugelassen hast. Sie sehen deine Verbindungen (ohne Passwörter) und verbinden sich über Matgate."
                : "Apps like ThixGate and MatGate you allowed. They see your connections (without passwords) and connect through Matgate.",
            id: "set-devices",
            attributes: "data-app-devices");
    }
}
