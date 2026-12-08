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
                <td>{{E(entry.UserName)}}</td>
                <td>{{E(entry.HostName)}} <span class="muted">{{E(DeskApi.FormatId(entry.DeskId))}}</span></td>
                <td><span class="badge">{{E(entry.HostKind == "device" ? (de ? "Gerät" : "Device") : "QuickDesk")}}</span></td>
                <td>{{E(ModeOf(entry))}}</td>
                <td>{{E(DeviceEvent(entry) ?? Outcome(entry.Outcome))}}</td>
            </tr>
            """));
        var headers = $$"""<th data-sortable>{{(de ? "Zeit" : "Time")}}</th><th data-sortable>{{(de ? "Wer" : "Who")}}</th><th data-sortable>{{(de ? "Rechner" : "Machine")}}</th><th data-sortable>{{(de ? "Art" : "Kind")}}</th><th data-sortable>{{(de ? "Modus" : "Mode")}}</th><th data-sortable>{{(de ? "Ergebnis" : "Result")}}</th>""";
        var log = DataTable(de ? "Sitzungen suchen..." : "Search sessions...", headers, rows, de ? "Noch keine Desk-Sitzung." : "No desk session yet.", 6, 15, "", "");

        var live = desk.Active.Count == 0
            ? ""
            : $$"""
                <section class="bf-section" data-desk-live>
                    <h3>{{(de ? "Laufende Sitzungen" : "Running sessions")}}</h3>
                    <ul class="muted">
                        {{string.Join("", desk.Active.Select(session => $"<li data-desk-live-row data-mode=\"{A(session.Mode ?? "waiting")}\">{E(session.Viewer)} → {E(session.HostName)} <span class=\"muted\">{E(DeskApi.FormatId(session.DeskId))}</span> <span class=\"badge\">{E(session.Mode is null ? (de ? "wartet auf Zustimmung" : "waiting for permission") : session.Mode == DeskModes.View ? (de ? "sieht" : "watching") : (de ? "steuert" : "controlling"))}</span></li>"))}}
                    </ul>
                </section>
                """;

        return $$"""
            {{settings}}
            {{live}}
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
