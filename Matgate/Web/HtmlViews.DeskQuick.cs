using Mat.Desk.Server;
using Matgate.Models;
using Matgate.Services;

namespace Matgate.Web;

// The page "QuickDesk erstellen" (docs/thixdesk-plan.md, step 6): an invitation for a person who is to be supported, and the downloads of the QuickDesk program with this server's
// address and the invitation in the file's name. ThixDesk does the same through the Desk-API (POST /app/api/desk/invites); this is the way in the browser, without an app.
public sealed partial class HtmlViews
{
    // The label of each system of the downloads.
    private static string QuickSystemLabel(string system, bool de) => system switch
    {
        QuickDeskFiles.Windows => "Windows",
        QuickDeskFiles.MacArm => de ? "macOS (Apple Silicon)" : "macOS (Apple silicon)",
        _ => de ? "macOS (Intel)" : "macOS (Intel)",
    };

    public string DeskQuickPage(HttpContext context, MatgateUser user, Uri address, IReadOnlyList<DeskInvite> invites, DeskInvite? created, string? error, bool quickAllowed)
    {
        var de = Language(context) == "de";
        string When(DateTimeOffset at) => at.ToLocalTime().ToString(de ? "dd.MM.yyyy HH:mm" : "yyyy-MM-dd HH:mm");
        var baseAddress = address.GetLeftPart(UriPartial.Path).TrimEnd('/');

        string Links(DeskInvite invite) => string.Join("", QuickDeskFiles.Systems.Select(system =>
        {
            var link = $"{baseAddress}/desk/quick/{invite.Code}/{system}";
            return $$"""
                <div class="desk-quick-link" data-desk-quick-link="{{A(system)}}">
                    <span class="desk-quick-system">{{E(QuickSystemLabel(system, de))}}</span>
                    <a href="/desk/quick/{{A(invite.Code)}}/{{A(system)}}" download>{{Icon("download")}}<span>{{E(de ? "Herunterladen" : "Download")}}</span></a>
                    <button type="button" class="button" data-desk-quick-copy="{{A(link)}}">{{Icon("copy")}}<span>{{E(de ? "Link kopieren" : "Copy link")}}</span></button>
                </div>
                """;
        }));

        var notice = error is { Length: > 0 }
            ? SetNotice("error", E(error), attributes: "data-desk-quick-error")
            : !quickAllowed
                ? SetNotice("warning", E(de ? "QuickDesk ist auf diesem Server ausgeschaltet (Administration › Fernwartung). Einladungen lassen sich erstellen, die Programme aber nicht laden." : "QuickDesk is switched off on this server (Administration > Remote maintenance). Invitations can be made, but the programs cannot be loaded."))
                : "";

        var result = created is null
            ? ""
            : $$"""
                <section class="panel desk-quick-result" data-desk-quick-result>
                    <p class="eyebrow">{{E(created.Note.Length > 0 ? (de ? $"Einladung für {created.Note}" : $"Invitation for {created.Note}") : (de ? "Neue Einladung" : "New invitation"))}}</p>
                    <h2 class="desk-quick-code" data-desk-quick-code>{{E(created.Code)}}</h2>
                    {{Links(created)}}
                    <p class="muted">{{E(de
                        ? $"Schick den Link dem anderen. Sobald das Programm dort läuft, erscheint der PC in ThixDesk unter „Wartende Sitzungen“ – ohne ID eintippen. Der Code gilt bis {When(created.Expires)}. Das Programm braucht keine Installation und endet mit dem Schließen; der andere wird vor jedem Zugriff gefragt."
                        : $"Send the link to the other person. As soon as the program runs there, the PC appears in ThixDesk under \"Waiting sessions\" - no ID to type. The code counts until {When(created.Expires)}. The program needs no installation and ends when it is closed; the other person is asked before every access.")}}</p>
                </section>
                """;

        var others = invites.Where(invite => created is null || invite.Code != created.Code).ToList();
        var rows = string.Join("", others.Select(invite => $$"""
            <tr>
                <td><strong class="desk-quick-code-small">{{E(invite.Code)}}</strong></td>
                <td>{{E(invite.Note)}}</td>
                <td data-sort-value="{{invite.Expires.UtcDateTime:O}}">{{E(When(invite.Expires))}}</td>
                <td><div class="desk-quick-links">{{Links(invite)}}</div></td>
            </tr>
            """));
        var headers = $"""<th>{E(de ? "Code" : "Code")}</th><th>{E(de ? "Notiz" : "Note")}</th><th>{E(de ? "Gilt bis" : "Valid until")}</th><th>{E(de ? "Programm" : "Program")}</th>""";
        var list = others.Count == 0
            ? ""
            : $$"""
                <section class="bf-section">
                    <h3>{{E(de ? "Meine Einladungen" : "My invitations")}}</h3>
                    {{DataTable(de ? "Einladungen suchen..." : "Search invitations...", headers, rows, de ? "Keine Einladung." : "No invitation.", 4, 10)}}
                </section>
                """;

        var style = """
            <style>
                .desk-quick-link { align-items: center; display: flex; flex-wrap: wrap; gap: 10px; padding: 3px 0; }
                .desk-quick-system { min-width: 170px; }
                .desk-quick-code { font-family: ui-monospace, Consolas, monospace; letter-spacing: .25em; margin: 4px 0 12px; }
                .desk-quick-result { margin-top: 16px; }
                .bf-section { margin-top: 22px; }
            </style>
            """;

        var script = """
            <script>
                (() => {
                    for (const button of document.querySelectorAll('[data-desk-quick-copy]')) {
                        button.addEventListener('click', async () => {
                            try { await navigator.clipboard.writeText(button.dataset.deskQuickCopy); button.classList.add('copied'); } catch { }
                        });
                    }
                })();
            </script>
            """;

        var body = $$"""
            <section class="page-head">
                <div>
                    <p class="eyebrow">{{E(de ? "Fernwartung" : "Remote maintenance")}}</p>
                    <h1>{{E(de ? "QuickDesk erstellen" : "Create QuickDesk")}}</h1>
                    <p class="muted">{{E(de
                        ? "Ein Programm ohne Installation für den, den du unterstützen willst. Es trägt die Adresse dieses Servers und deine Einladung im Dateinamen, zeigt eine ID und ein Kennwort und fragt vor jedem Zugriff."
                        : "A program without installation for the person you want to support. It carries this server's address and your invitation in its file name, shows an ID and a password and asks before every access.")}}</p>
                </div>
            </section>
            {{style}}
            {{notice}}
            <section class="panel">
                <form method="post" action="/desk/quick" class="form-grid" data-desk-quick-form>
                    {{Csrf(context)}}
                    <label>{{E(de ? "Für wen? (Notiz, nur für dich)" : "For whom? (a note, only for you)")}}
                        <input name="note" maxlength="80" autocomplete="off" placeholder="{{A(de ? "Frau Müller" : "Mrs Miller")}}">
                    </label>
                    {{FormActions($"""<button type="submit" class="button primary">{Icon("plus")}<span>{E(de ? "Einladung erstellen" : "Create invitation")}</span></button>""")}}
                </form>
            </section>
            {{result}}
            {{list}}
            {{script}}
            """;
        return Layout(context, user, de ? "QuickDesk erstellen" : "Create QuickDesk", body);
    }
}
