using Mat.Remote.Contracts.Desk;
using Matgate.Models;

namespace Matgate.Web;

// Administration -> Remote maintenance (the Desk-API, docs/thixdesk-plan.md): how this server treats QuickDesk, what an app calls it, and the
// journal of desk sessions (who looked at which machine, when, and what the person at the machine said).
public sealed partial class HtmlViews
{
    private static string DeskAdminPanel(HttpContext context, DeskAdminData desk, bool de)
    {
        string When(DateTimeOffset at) => at.ToLocalTime().ToString(de ? "dd.MM.yyyy HH:mm" : "yyyy-MM-dd HH:mm");

        string Outcome(string outcome) => outcome switch
        {
            "accepted" => de ? "Zugelassen" : "Allowed",
            "declined" => de ? "Abgelehnt" : "Declined",
            "password" => de ? "Kennwort falsch" : "Wrong password",
            "busy" => de ? "Besetzt" : "Busy",
            "timeout" => de ? "Keine Antwort" : "No answer",
            "gone" => de ? "Rechner weg" : "Machine gone",
            "view_unsupported" => de ? "Nur ansehen nicht möglich (alter Rechner)" : "View only not possible (older program)",
            _ => de ? "Ohne Antwort beendet" : "Ended without an answer",
        };

        // Step 13: why the server ended a session (only the ones it ended itself are worth a word).
        string? EndReason(string? reason) => reason switch
        {
            "time_limit" => de ? "Zeitlimit" : "time limit",
            "admin" => de ? "vom Administrator beendet" : "ended by the administrator",
            _ => null,
        };

        string ModeName(string mode) => mode switch
        {
            DeskModes.View => de ? "Nur ansehen" : "View only",
            DeskModes.Control => de ? "Steuern" : "Control",
            _ => "",
        };

        string ModeOf(Mat.Desk.Server.DeskLogEntry entry) => ModeName(entry.Mode ?? "") is { Length: > 0 } name
            ? name + (entry.ControlGranted ? (de ? " → Steuern erlaubt" : " → control granted") : "")
            : "";

        // The journal also holds what happened to a person's installed devices; those lines are no sessions and say what they are instead of an answer that never came.
        string? DeviceEvent(Mat.Desk.Server.DeskLogEntry entry) => entry.Kind switch
        {
            "Desk device registered" => de ? "Gerät eingerichtet" : "Device set up",
            "Desk device renewed" => de ? "Gerät erneuert" : "Device renewed",
            "Desk device removed" => de ? "Gerät entfernt" : "Device removed",
            "Desk permanent access offered" => de ? "Dauerhaften Zugriff angeboten" : "Permanent access offered",
            "Desk permanent access granted" => de ? "Dauerhafter Zugriff erlaubt (am Rechner)" : "Permanent access allowed (at the machine)",
            "Desk permanent access declined" => de ? "Dauerhafter Zugriff abgelehnt (am Rechner)" : "Permanent access declined (at the machine)",
            "Desk permanent access timeout" => de ? "Dauerhafter Zugriff: keine Antwort" : "Permanent access: no answer",
            "Desk permanent access cancelled" => de ? "Dauerhafter Zugriff: Angebot zurückgezogen" : "Permanent access: offer withdrawn",
            "Desk permanent access installed" => de ? "Dauerhafter Zugriff eingerichtet" : "Permanent access set up",
            "Desk permanent access failed" => de ? "Dauerhafter Zugriff fehlgeschlagen (" + entry.Outcome + ")" : "Permanent access failed (" + entry.Outcome + ")",
            "Desk permanent access refused" => de ? "Dauerhaftes Angebot nicht weitergegeben (" + entry.Outcome + ")" : "Permanent offer not passed on (" + entry.Outcome + ")",
            _ => null,
        };

        string Mode(string value, string label, string hint) =>
            $$"""<label class="check"><input type="radio" name="quickDesk" value="{{A(value)}}"{{Checked(desk.Settings.QuickDesk == value)}}> <span>{{E(label)}} <span class="muted">– {{E(hint)}}</span></span></label>""";

        var settings = $$"""
            <form method="post" action="/admin/desk/settings" class="bf-card is-on" data-desk-settings>
                {{Csrf(context)}}
                <div class="bf-card-head">
                    <div>
                        <h3>{{(de ? "Fernwartung (ThixDesk, QuickDesk)" : "Remote maintenance (ThixDesk, QuickDesk)")}}</h3>
                        <p class="muted">{{(de
                            ? "Apps wie ThixDesk verbinden sich hier mit Rechnern, die sich über QuickDesk melden. Das Kennwort der Sitzung kennt der Rechner allein, und die Person am Rechner wird immer gefragt."
                            : "Apps like ThixDesk connect here to machines that sign in through QuickDesk. Only the machine knows the session password, and the person at the machine is always asked.")}}</p>
                    </div>
                </div>
                <div class="bf-card-body">
                    <fieldset class="settings-group">
                        <legend>{{(de ? "QuickDesk ohne Installation" : "QuickDesk without installation")}}</legend>
                        {{Mode(DeskApi.QuickOn, de ? "An" : "On", de ? "mit oder ohne Einladung" : "with or without an invitation")}}
                        {{Mode(DeskApi.QuickInvite, de ? "Nur mit Einladung" : "Only with an invitation", de ? "nur Programme, die ein Benutzer mit seiner Einladung erzeugt hat" : "only programs a user made with their invitation")}}
                        {{Mode(DeskApi.QuickOff, de ? "Aus" : "Off", de ? "kein Rechner bekommt eine ID" : "no machine gets an ID")}}
                    </fieldset>
                    <fieldset class="settings-group">
                        <legend>{{(de ? "Dauerhafter Zugriff" : "Permanent access")}}</legend>
                        <label class="check"><input type="checkbox" name="quickDeskUnattended" value="on"{{Checked(desk.Settings.QuickDeskUnattended)}}> <span>{{(de ? "Dauerhafter Zugriff aus QuickDesk" : "Permanent access from QuickDesk")}} <span class="muted">– {{(de ? "ein Supporter darf in einer laufenden Sitzung anbieten, dass dieser Rechner künftig ohne Nachfrage erreichbar ist; der Kunde entscheidet am Rechner" : "a supporter may offer, in a running session, that the machine stays reachable without asking; the customer decides at the machine")}}</span></span></label>
                        <label class="bf-field"><span>{{(de ? "Geräte je Konto (höchstens)" : "Devices per account (at most)")}}</span><input type="number" name="maxDevices" min="1" max="{{DeskApi.MaxDevicesPerAccountLimit}}" value="{{desk.Settings.MaxDevicesPerAccount}}" data-desk-max-devices><small class="muted">{{(de ? "Gilt für den unbeaufsichtigten Zugriff aus ThixDesk und den dauerhaften Zugriff aus QuickDesk." : "Applies to unattended access from ThixDesk and permanent access from QuickDesk.")}}</small></label>
                    </fieldset>
                    <fieldset class="settings-group">
                        <legend>{{(de ? "Anonyme Verbindungen" : "Anonymous connections")}}</legend>
                        <label class="check"><input type="checkbox" name="anonymousConnections" value="on"{{Checked(desk.Settings.AnonymousConnections)}} data-desk-anonymous> <span>{{(de ? "Anonyme Verbindungen" : "Anonymous connections")}} <span class="muted">– {{(de ? "wer kein Konto hat, darf sich mit ID und Kennwort mit einem QuickDesk-Rechner verbinden – nie mit einem Gerät, immer mit Nachfrage am Rechner, der „ANONYME VERBINDUNG“ zeigt, und höchstens 15 Minuten je Verbindung" : "a viewer without an account may connect to a QuickDesk machine with its ID and password - never to a device, always with the question at the machine, which shows \"ANONYMOUS CONNECTION\", and at most 15 minutes per connection")}}</span></span></label>
                    </fieldset>
                    <div class="bf-fields">
                        <label class="bf-field"><span>{{(de ? "Anzeigename" : "Display name")}}</span><input type="text" name="displayName" value="{{A(desk.Settings.DisplayName)}}" maxlength="60" placeholder="Matgate" autocomplete="off"><small class="muted">{{(de ? "So nennen die Apps diesen Server, und so sieht ihn die Person am Rechner („… möchte zugreifen“)." : "What the apps call this server, and what the person at the machine sees (\"... wants to access\").")}}</small></label>
                    </div>
                </div>
                <div class="bf-card-foot"><button type="submit" class="primary">{{Icon("save")}}{{T(context, "Save")}}</button></div>
            </form>
            """;

        var rows = string.Join("", desk.Recent.Select(entry => $$"""
            <tr>
                <td data-sort-value="{{entry.Started.UtcDateTime:O}}">{{E(When(entry.Started))}}{{(entry.Ended is { } ended ? " – " + E(ended.ToLocalTime().ToString("HH:mm")) : "")}}</td>
                <td>{{E(entry.UserName)}}{{(entry.Anonymous ? " <span class=\"badge\" data-desk-log-anonymous>" + (de ? "anonym" : "anonymous") + "</span> <span class=\"muted\">" + E(entry.Address ?? "") + "</span>" : "")}}{{(entry.Node is { } node ? " <span class=\"badge\">" + E((de ? "über " : "via ") + node) + "</span>" : "")}}</td>
                <td>{{E(entry.HostName)}} <span class="muted">{{E(DeskApi.FormatId(entry.DeskId))}}</span></td>
                <td><span class="badge">{{E(entry.HostKind == "device" ? (de ? "Gerät" : "Device") : "QuickDesk")}}</span></td>
                <td>{{E(ModeOf(entry))}}</td>
                <td>{{E(DeviceEvent(entry) ?? Outcome(entry.Outcome))}}{{(EndReason(entry.EndReason) is { } why ? " <span class=\"muted\">(" + E(why) + ")</span>" : "")}}</td>
            </tr>
            """));
        var headers = $$"""<th data-sortable>{{(de ? "Zeit" : "Time")}}</th><th data-sortable>{{(de ? "Wer" : "Who")}}</th><th data-sortable>{{(de ? "Rechner" : "Machine")}}</th><th data-sortable>{{(de ? "Art" : "Kind")}}</th><th data-sortable>{{(de ? "Modus" : "Mode")}}</th><th data-sortable>{{(de ? "Ergebnis" : "Result")}}</th>""";
        var log = DataTable(de ? "Sitzungen suchen..." : "Search sessions...", headers, rows, de ? "Noch keine Desk-Sitzung." : "No desk session yet.", 6, 15, "", "");

        string Origin(string origin) => origin switch
        {
            DeviceOrigins.ThixDesk => "ThixDesk",
            DeviceOrigins.QuickDesk => "QuickDesk",
            _ => de ? "von Hand" : "by hand",
        };

        var deviceRows = string.Join("", desk.Devices.Select(device => $$"""
            <tr data-desk-device>
                <td>{{E(device.Name)}} <span class="muted">{{E(device.Os)}}</span></td>
                <td>{{E(DeskApi.FormatId(device.DeskId))}}</td>
                <td><span class="badge" data-desk-origin="{{A(device.Origin ?? "")}}">{{E(Origin(device.Origin ?? ""))}}</span></td>
                <td>{{E(string.IsNullOrEmpty(device.Supporter) ? device.Owner ?? "" : device.Supporter)}} <span class="muted">{{E(device.Owner ?? "")}}</span></td>
                <td><span class="badge">{{E(device.Online ? (de ? "online" : "online") : (de ? "offline" : "offline"))}}</span></td>
                <td data-sort-value="{{(device.LastSeen is { } seen ? seen.UtcDateTime.ToString("O") : "")}}">{{E(device.LastSeen is { } at ? When(at) : "–")}}</td>
            </tr>
            """));
        var deviceHeaders = $$"""<th data-sortable>{{(de ? "Gerät" : "Device")}}</th><th data-sortable>ID</th><th data-sortable>{{(de ? "Herkunft" : "Origin")}}</th><th data-sortable>{{(de ? "Supporter" : "Supporter")}}</th><th data-sortable>{{(de ? "Zustand" : "State")}}</th><th data-sortable>{{(de ? "Zuletzt gesehen" : "Last seen")}}</th>""";
        var devices = $$"""
            <section class="bf-section" data-desk-devices>
                <h3>{{(de ? "Geräte (dauerhafter Zugriff)" : "Devices (permanent access)")}}</h3>
                <p class="muted">{{(de ? "Rechner, die ohne Nachfrage erreichbar sind: von ThixDesk („Unbeaufsichtigter Zugriff“) oder aus einer QuickDesk-Sitzung eingerichtet. Entfernt wird ein Gerät unter Verbindungen; ein eingerichteter Agent deinstalliert sich dann selbst." : "Machines that can be reached without asking: set up by ThixDesk (\"unattended access\") or from a QuickDesk session. A device is removed under Connections; an agent that was set up removes itself then.")}}</p>
                {{DataTable(de ? "Geräte suchen..." : "Search devices...", deviceHeaders, deviceRows, de ? "Noch kein Gerät eingerichtet." : "No device set up yet.", 6, 15, "", "")}}
            </section>
            """;

        // Step 13: an anonymous session says so (and until when it may run), one on a relay node names the node.
        string LiveExtras(Mat.Desk.Server.DeskActiveSession session) =>
            (session.Anonymous ? $" <span class=\"badge\" data-desk-live-anonymous>{(de ? "anonym" : "anonymous")}</span>" : "")
            + (session.Until is { } until ? $" <span class=\"muted\">{E((de ? "bis " : "until ") + until.ToLocalTime().ToString("HH:mm"))}</span>" : "")
            + (session.Node is { } node ? $" <span class=\"badge\" data-desk-live-node=\"{A(node)}\">{E((de ? "über " : "via ") + node)}</span>" : "")
            + (session.Anonymous && session.Session is { } id
                ? $" <form method=\"post\" action=\"/admin/desk/close\" style=\"display:inline\" data-desk-live-close>{Csrf(context)}<input type=\"hidden\" name=\"session\" value=\"{A(id)}\"><button type=\"submit\" class=\"danger\">{(de ? "Beenden" : "End")}</button></form>"
                : "");

        var live = desk.Active.Count == 0
            ? ""
            : $$"""
                <section class="bf-section" data-desk-live>
                    <h3>{{(de ? "Laufende Sitzungen" : "Running sessions")}}</h3>
                    <ul class="muted">
                        {{string.Join("", desk.Active.Select(session => $"<li data-desk-live-row data-mode=\"{A(session.Mode ?? "waiting")}\">{E(session.Viewer)} → {E(session.HostName)} <span class=\"muted\">{E(DeskApi.FormatId(session.DeskId))}</span> <span class=\"badge\">{E(session.Mode is null ? (de ? "wartet auf Zustimmung" : "waiting for permission") : session.Mode == DeskModes.View ? (de ? "sieht" : "watching") : (de ? "steuert" : "controlling"))}</span>{LiveExtras(session)}</li>"))}}
                    </ul>
                </section>
                """;

        return $$"""
            {{settings}}
            {{live}}
            {{devices}}
            <section class="bf-section">
                <h3>{{(de ? "QuickDesk erstellen" : "Create QuickDesk")}}</h3>
                <p class="muted">{{(de ? "Ein Programm ohne Installation für den, den du unterstützen willst – mit der Adresse dieses Servers und deiner Einladung im Dateinamen." : "A program without installation for the person you want to support - with this server's address and your invitation in its file name.")}}</p>
                <p><a class="button primary" href="/desk/quick" data-desk-quick-link-admin>{{Icon("plus")}}<span>{{(de ? "QuickDesk erstellen" : "Create QuickDesk")}}</span></a></p>
            </section>
            <section class="bf-section">
                <h3>{{(de ? "Protokoll der Desk-Sitzungen" : "Desk sessions")}}</h3>
                {{log}}
            </section>
            """;
    }
}
