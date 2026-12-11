using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;

namespace Matgate.Web;

// The screen of an agent's machine: a WebSocket that passes the agent's frames (video, sound, pointer,
// clipboard) to the browser as they are, and the browser's input back - only the kinds of message a
// screen viewer may send. Files copied on the machine are downloaded through screen-clip.
public static partial class EndpointMapping
{
    // Which events of the viewer pass on to the machine: ScreenOps, shared with the desk screen.
    private static bool ScreenOpAllowed(string op, bool watchOnly) => ScreenOps.Allowed(op, watchOnly);

    private static void MapAgentScreenEndpoints(WebApplication app)
    {
        app.MapGet("/api/agent/{id:guid}/screen-socket", AgentScreenSocketAsync).RequireAuthorization();
        app.MapGet("/api/agent/{id:guid}/screen-clip", AgentScreenClipAsync).RequireAuthorization();
        app.MapGet("/agent/{id:guid}/screen", AgentScreenPageAsync).RequireAuthorization();
    }

    private static async Task AgentScreenSocketAsync(Guid id, HttpContext context, JsonDataStore store, AgentClientPool agents)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Same rule as for a terminal: only a page of this gateway may open it (the cookie alone is not enough).
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
            || !string.Equals(originUri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // The screen can do whatever the machine's user can: the same people as for a terminal - and whoever
        // may only watch, with their input dropped.
        var (server, result, user) = await RequireAgentAsync(id, context, store);
        var watchOnly = result is null && IsReadOnlyFor(user!, server!);
        if (result is not null || !(watchOnly || CanUseAgentTerminal(user!, server!)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var query = context.Request.Query;
        var session = query["session"].ToString();
        if (!SessionIdPattern.IsMatch(session))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await using var browser = new BrowserScreen(socket);
        AgentLink link;
        try
        {
            link = await agents.GetAsync(server!, context.RequestAborted);
            if (!link.Hello.Plugins.Any(candidate => candidate.Kind == "screen"))
            {
                throw new InvalidOperationException("This agent does not share its screen.");
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            browser.Post(new AgentFrame { Kind = "evt", Op = "screen.error", Data = new JsonObject { ["message"] = exception.Message } });
            return;
        }

        link.ListenScreen(session, browser);
        try
        {
            var open = new JsonObject
            {
                ["session"] = session,
                ["maxWidth"] = int.TryParse(query["maxWidth"], out var maxWidth) ? maxWidth : 2560,
                ["quality"] = query["quality"].ToString() is { Length: > 0 and <= 16 } quality ? quality : "auto",
                // "auto" (fitted to the browser's picture area), "native" or a mode like "1920x1080".
                ["resolution"] = query["resolution"].ToString() is { Length: > 0 and <= 16 } resolution ? resolution : "native",
                ["fitWidth"] = int.TryParse(query["fitWidth"], out var fitWidth) ? Math.Clamp(fitWidth, 0, 16384) : 0,
                ["fitHeight"] = int.TryParse(query["fitHeight"], out var fitHeight) ? Math.Clamp(fitHeight, 0, 16384) : 0,
            };
            // A monitor only when the viewer chose one: without it the agent shows the primary monitor (ScreenFrames).
            if (int.TryParse(query["monitor"], out var monitor) && monitor >= 0)
            {
                open["monitor"] = monitor;
            }

            // The mark the viewer put into its window's title: the agent finds the viewer's own window when it sits at the PC it shows.
            if (ScreenFrames.IsMark(query[ScreenFrames.SelfMark]))
            {
                open[ScreenFrames.SelfMark] = query[ScreenFrames.SelfMark].ToString();
            }

            var opened = await link.RequestAsync("screen.open", open, cancellationToken: context.RequestAborted);
            browser.Post(new AgentFrame { Kind = "evt", Op = "screen.ready", Data = opened.Data });
            if (watchOnly)
            {
                // Somebody who may only watch this connection: the page says so (the pill "Nur ansehen") - the same mode a desk session knows.
                browser.Post(DeskMode(session, DeskModeReasons.Start));
            }

            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                var received = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                message.Write(buffer, 0, received.Count);
                if (message.Length > 1024 * 1024)
                {
                    break;
                }

                if (!received.EndOfMessage)
                {
                    continue;
                }

                var frame = AgentWire.Decode(message.ToArray());
                message.SetLength(0);
                if (frame.Kind == "evt" && frame.Op == DeskOps.RequestControl)
                {
                    // Asking for control: this person's rights decide, nobody sits at an agent to ask (a connection of Matgate is not a desk host).
                    if (watchOnly)
                    {
                        browser.Post(DeskMode(session, DeskModeReasons.NotAllowed));
                    }

                    continue;
                }

                if (frame.Kind != "evt" || !ScreenOpAllowed(frame.Op, watchOnly) || !ScreenOps.SizeAllowed(frame))
                {
                    continue;
                }

                // Whatever the browser says, it speaks for its own session only.
                var data = frame.Data ?? [];
                data["session"] = session;
                if (watchOnly)
                {
                    // Whoever may only watch does not change the machine's resolution either.
                    ViewOnly.Tame(data);
                }

                await link.SendEventAsync(frame.Op, data, frame.Payload);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or WebSocketException or OperationCanceledException or JsonException or InvalidDataException)
        {
            if (exception is InvalidOperationException)
            {
                browser.Post(new AgentFrame { Kind = "evt", Op = "screen.error", Data = new JsonObject { ["message"] = exception.Message } });
            }
        }
        finally
        {
            link.StopListeningScreen(session, browser);
            if (link.IsOpen)
            {
                try
                {
                    await link.SendEventAsync("screen.close", new JsonObject { ["session"] = session });
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    // The mode of a connection somebody may only watch, as the page's pill and button know it (desk.mode, docs/thixdesk-plan.md step 10).
    private static AgentFrame DeskMode(string session, string reason) => new()
    {
        Kind = "evt",
        Op = DeskOps.Mode,
        Data = new JsonObject { ["session"] = session, ["mode"] = DeskModes.View, ["reason"] = reason },
    };

    // A file copied on the machine, streamed in pieces as a download.
    private static async Task AgentScreenClipAsync(Guid id, HttpContext context, JsonDataStore store, AgentClientPool agents)
    {
        var (server, result, user) = await RequireAgentAsync(id, context, store);
        var query = context.Request.Query;
        var session = query["session"].ToString();
        if (result is not null || !CanUseAgentTerminal(user!, server!) || !SessionIdPattern.IsMatch(session) || !int.TryParse(query["index"], out var index))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var request = new JsonObject { ["session"] = session, ["token"] = query["token"].ToString(), ["index"] = index, ["offset"] = 0L };
        AgentLink link;
        AgentFrame first;
        try
        {
            link = await agents.GetAsync(server!, context.RequestAborted);
            first = await link.RequestAsync("screen.clip.read", request, cancellationToken: context.RequestAborted);
        }
        catch (InvalidOperationException exception)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsync(exception.Message);
            return;
        }

        var size = first.Long("size");
        var name = first.Text("name") ?? "Datei";
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = size;
        context.Response.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        {
            FileNameStar = name,
        }.ToString();
        await context.Response.Body.WriteAsync(first.Payload, context.RequestAborted);
        var offset = (long)first.Payload.Length;
        while (offset < size && !context.RequestAborted.IsCancellationRequested)
        {
            request["offset"] = offset;
            var piece = await link.RequestAsync("screen.clip.read", JsonNode.Parse(request.ToJsonString())!.AsObject(), cancellationToken: context.RequestAborted);
            if (piece.Payload.Length == 0)
            {
                break;
            }

            await context.Response.Body.WriteAsync(piece.Payload, context.RequestAborted);
            offset += piece.Payload.Length;
        }
    }

    private static async Task<IResult> AgentScreenPageAsync(Guid id, HttpContext context, JsonDataStore store)
    {
        var (server, result, user) = await RequireAgentAsync(id, context, store);
        if (result is not null)
        {
            return result;
        }

        if (!CanUseAgentTerminal(user!, server!))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Content(ScreenPageHtml(context, user!, server!.Name, server.Id, "agent", "/api/agent/" + server.Id), "text/html; charset=utf-8");
    }

    // The screen page for an agent's machine and for RDP/VNC through Matgate's own engine: the same page, only
    // where its socket and its downloads are differs. It gets the picture quality the settings fix for every
    // new session ("" where each device remembers its own), and the token that lets it end its own session -
    // to connect again with other colours.
    private static string ScreenPageHtml(HttpContext context, MatgateUser user, string title, Guid serverId, string kind, string basePath)
    {
        var de = HtmlViews.Language(context) == "de";
        return AgentScreenPage.Html
            .Replace("__TOUCHGUARD__", TouchGuard.Script)
            .Replace("__LANG__", de ? "de" : "en")
            .Replace("__TITLE__", System.Net.WebUtility.HtmlEncode(title))
            .Replace("__SERVER__", serverId.ToString())
            .Replace("__KIND__", kind)
            .Replace("__BASE__", basePath)
            .Replace("__QUALITY__", SessionPreferences.NormalizeScreenQuality(user.Session?.ScreenQuality))
            .Replace("__RIGHTCLICK__", SessionPreferences.NormalizeTouchRightClick(user.Session?.TouchRightClick))
            .Replace("__HOLDMS__", SessionPreferences.NormalizeLongPressMs(user.Session?.LongPressMs ?? 550).ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("__HOLDRING__", user.Session?.HoldRing == false ? "off" : "on")
            .Replace("__CSRF__", System.Net.WebUtility.HtmlEncode(context.User.FindFirst("csrf")?.Value ?? ""))
            .Replace("__KEYS__", System.Net.WebUtility.HtmlEncode(KeyBar.ScreenJson(user, de)))
            .Replace("__TEXT__", System.Net.WebUtility.HtmlEncode(JsonSerializer.Serialize(new
            {
                // The mode of a desk session (docs/thixdesk-plan.md, step 10): the pill, the button and what the other PC answered.
                deskView = de ? "Nur ansehen" : "View only",
                deskControl = de ? "Steuern" : "Controlling",
                deskRequest = de ? "Steuerung anfordern" : "Request control",
                deskWaiting = de ? "Warte auf den anderen PC ..." : "Waiting for the other PC ...",
                deskGranted = de ? "Sie steuern den PC jetzt." : "You control the PC now.",
                deskRevoked = de ? "Die Person am PC hat die Steuerung zurückgenommen – Sie sehen jetzt nur zu." : "The person at the PC took control back - you only watch now.",
                deskDeclined = de ? "Die Person am PC hat die Steuerung abgelehnt." : "The person at the PC declined control.",
                deskTimeout = de ? "Am PC hat niemand auf die Anfrage geantwortet." : "Nobody at the PC answered the request for control.",
                deskUnsupported = de ? "Dieser PC kann nicht gefragt werden (ältere Version)." : "This PC cannot be asked for control (an older program).",
                deskNotAllowed = de ? "Sie dürfen diese Verbindung nur ansehen." : "You may only watch this connection.",
                // Step 11 B: "Dauerhaften Zugriff anbieten" and what became of the offer.
                permOffer = de ? "Dauerhaften Zugriff anbieten" : "Offer permanent access",
                permWaiting = de ? "Angebot gemacht ..." : "Offer made ...",
                permAsked = de ? "Die Frage steht auf dem Bildschirm des Kunden – warte auf die Antwort ..." : "The question is on the customer's screen - waiting for the answer ...",
                permGranted = de ? "Der Kunde hat zugestimmt – der Zugriff wird auf dem PC eingerichtet ..." : "The customer agreed - permanent access is being set up on the PC ...",
                permRegistered = de ? "Der dauerhafte Zugriff wird installiert ..." : "Permanent access is being installed ...",
                permDone = de ? "Dauerhafter Zugriff ist eingerichtet. Der PC steht jetzt unter Ihren Geräten." : "Permanent access is set up. The PC is now in your devices.",
                permDeclined = de ? "Der Kunde hat abgelehnt." : "The customer said no.",
                permPaused = de ? "Eingaben pausiert, bis der Kunde antwortet." : "Input paused until the customer answers.",
                permTimeout = de ? "Am PC hat niemand geantwortet." : "Nobody at the PC answered.",
                permCancelled = de ? "Der Kunde hat die Installation nicht zugelassen (die Rückfrage nach Administratorrechten wurde abgebrochen). Es ist nichts zurückgeblieben." : "The installation was not allowed at the PC (the question for administrator rights was cancelled). Nothing was left behind.",
                permFailed = de ? "Die Installation auf dem PC ist fehlgeschlagen – es ist nichts zurückgeblieben." : "The installation on the PC failed - nothing was left behind.",
                permEnded = de ? "Die Sitzung endete, bevor die Installation fertig war." : "The session ended before the installation was done.",
                permOff = de ? "Dauerhafter Zugriff aus QuickDesk ist auf diesem Server ausgeschaltet." : "Permanent access from QuickDesk is switched off on this server.",
                permLimit = de ? "Dieses Konto hat so viele Geräte, wie es haben darf." : "This account has as many devices as it may.",
                permNotAllowed = de ? "Ihr Konto darf keine Geräte einrichten." : "Your account may not set up devices.",
                permNotSupported = de ? "Dieser Server richtet keine Geräte ein." : "This server does not set up devices.",
                permNotQuick = de ? "Nur einer QuickDesk-Sitzung lässt sich dauerhafter Zugriff anbieten." : "Only a QuickDesk session can be offered permanent access.",
                permHostUnsupported = de ? "Diese QuickDesk-Version ist zu alt, um gefragt zu werden." : "This QuickDesk is too old to be asked.",
                permNoKey = de ? "Dieser PC nennt keine Maschinen-ID – der dauerhafte Zugriff ließe sich nicht an ihn binden." : "This PC gives no machine id, so permanent access cannot be tied to it.",
                permPending = de ? "Am PC steht schon eine Frage." : "A question is open on the PC already.",
                permPause = de ? "Der Kunde hat eben abgelehnt – später noch einmal versuchen." : "The customer just said no - try again in a moment.",
                permTooMany = de ? "Zu viele Angebote – später noch einmal versuchen." : "Too many offers - try again later.",
                permNotAccepted = de ? "Die Sitzung ist noch nicht offen." : "The session is not open yet.",
                authTitle = de ? "Anmelden" : "Sign in",
                authFailed = de ? "Benutzername oder Passwort waren falsch." : "User name or password was wrong.",
                username = de ? "Benutzer" : "User name",
                password = de ? "Passwort" : "Password",
                domain = de ? "Domäne" : "Domain",
                signIn = de ? "Anmelden" : "Sign in",
                cancel = de ? "Abbrechen" : "Cancel",
                filesUnsupported = de ? "Dateien lassen sich über VNC nicht einfügen - nur Text." : "Files cannot be pasted over VNC - only text.",
                connecting = de ? "Verbinde ..." : "Connecting ...",
                connected = de ? "Verbunden" : "Connected",
                lost = de ? "Verbindung verloren - verbinde neu ..." : "Connection lost - reconnecting ...",
                ended = de ? "Die Bildschirmübertragung ist beendet." : "Screen sharing has ended.",
                reconnect = de ? "Neu verbinden" : "Connect again",
                taken = de ? "Ein anderes Fenster oder Gerät zeigt diesen Bildschirm jetzt." : "Another window or device shows this screen now.",
                takeBack = de ? "Wieder hierher holen" : "Bring it back here",
                openWatched = de
                    ? "Diese Verbindung ist schon offen (seit {time}) - in einem anderen Fenster oder auf einem anderen Gerät. Eine neue Sitzung meldet denselben Benutzer noch einmal an; Windows beendet dann meist die andere oder fragt, welche bleiben soll."
                    : "This connection is open already (since {time}) - in another window or on another device. A new session signs the same user in once more; Windows then mostly ends the other one or asks which one to keep.",
                openWaiting = de
                    ? "Diese Verbindung läuft noch (seit {time}) und wartet darauf, wieder angezeigt zu werden."
                    : "This connection is still running (since {time}) and waits to be shown again.",
                bringHere = de ? "Hierher holen" : "Bring it here",
                newSession = de ? "Neue Sitzung" : "New session",
                unavailable = de ? "Der Rechner zeigt gerade einen geschützten Bildschirm (gesperrt oder eine Administrator-Abfrage). Sobald er wieder normal läuft, geht es hier weiter. Läuft der Agent als Systemdienst, ist auch dieser Bildschirm zu sehen." : "The machine shows a protected screen right now (locked or an administrator prompt). This continues as soon as it is back. With the agent running as a system service, this screen is shown too.",
                error = de ? "Der Bildschirm kann nicht übertragen werden." : "The screen cannot be shared.",
                noDecoder = de ? "Dieser Browser kann den Bildschirm nicht anzeigen (kein WebCodecs). Bitte einen aktuellen Edge, Chrome, Firefox oder Safari nehmen." : "This browser cannot show the screen (no WebCodecs). Please use a current Edge, Chrome, Firefox or Safari.",
                overview = de ? "Agent-Übersicht" : "Agent overview",
                keyBarSetup = de ? "Tastenleiste einrichten" : "Set up the key bar",
                monitor = de ? "Bildschirm" : "Monitor",
                quality = de ? "Bildqualität" : "Picture quality",
                qualityHigh = de ? "Flüssig (60 Bilder/s)" : "Smooth (60 fps)",
                qualityMedium = de ? "Mittel (30 Bilder/s)" : "Medium (30 fps)",
                qualityLow = de ? "Wenig Daten (20 Bilder/s)" : "Low data (20 fps)",
                qualityFast = de ? "Schnellste Reaktion (weniger Farben)" : "Fastest response (fewer colours)",
                // The two lines of each choice in the display dialog.
                qualityHighTitle = de ? "Flüssig" : "Smooth",
                qualityHighHint = de ? "60 Bilder/s" : "60 fps",
                qualityMediumTitle = de ? "Mittel" : "Medium",
                qualityMediumHint = de ? "30 Bilder/s" : "30 fps",
                qualityLowTitle = de ? "Wenig Daten" : "Low data",
                qualityLowHint = de ? "20 Bilder/s" : "20 fps",
                qualityFastTitle = de ? "Schnellste Reaktion" : "Fastest response",
                qualityFastHint = de ? "weniger Farben" : "fewer colours",
                qualityNoteDevice = de ? "Dieses Gerät merkt sich die Wahl für diese Verbindung." : "This device remembers the choice for this connection.",
                qualityForAll = de ? "Für alle Geräte festlegen ›" : "Set for all devices ›",
                qualityNoteFixed = de ? "Neue Sitzungen starten mit „{title}“ – festgelegt in den Einstellungen." : "New sessions start with “{title}” – set in Settings.",
                qualityChange = de ? "Ändern ›" : "Change ›",
                qualityReconnect = de ? "Die Farben ändern sich beim nächsten Verbinden." : "The colours change with the next connection.",
                reconnectNow = de ? "Jetzt neu verbinden" : "Reconnect now",
                later = de ? "Später" : "Later",
                fewerColours = de ? "weniger Farben" : "fewer colours",
                colourBits = de ? "{bits} Bit" : "{bits} bit",
                soundOn = de ? "Ton einschalten" : "Turn sound on",
                soundOff = de ? "Ton ausschalten" : "Turn sound off",
                soundBlocked = de ? "Ton: einmal ins Bild klicken" : "Sound: click into the picture once",
                noSound = de ? "Der Rechner hat keine Tonausgabe." : "The machine has no sound output.",
                // A Mac whose person has not allowed the agent yet (the agent's own sentences are English).
                noInput = de
                    ? "macOS lässt den Agent Maus und Tastatur noch nicht bedienen - das Bild ist nur zu sehen. Am Mac unter Systemeinstellungen > Datenschutz & Sicherheit > Bedienungshilfen „matgate-agent“ einschalten (macOS hat dort gerade danach gefragt), dann neu verbinden."
                    : "macOS does not let the agent use mouse and keyboard yet - the picture can only be watched. On the Mac, switch on \"matgate-agent\" under System Settings > Privacy & Security > Accessibility (macOS just asked there), then connect again.",
                macScreen = de
                    ? "macOS lässt den Agent den Bildschirm noch nicht sehen. Am Mac unter Systemeinstellungen > Datenschutz & Sicherheit > Bildschirm- & Systemaudioaufnahme „matgate-agent“ einschalten (macOS hat dort gerade danach gefragt), dann neu verbinden."
                    : "macOS does not let the agent see the screen yet. On the Mac, switch on \"matgate-agent\" under System Settings > Privacy & Security > Screen & System Audio Recording (macOS just asked there), then connect again.",
                // Shown only when the sign-in window cannot be reached: right after installing, macOS starts the agent
                // for it the next time it shows the window.
                macNobody = de
                    ? "An diesem Mac ist niemand angemeldet, und sein Anmeldefenster lässt sich gerade nicht zeigen. Nach dem nächsten Neustart oder Abmelden des Macs geht es - und sobald sich jemand anmeldet."
                    : "Nobody is signed in at this Mac, and its sign-in window cannot be shown right now. It can after the Mac's next restart or sign-out - and as soon as somebody signs in.",
                gotIt = de ? "Verstanden" : "Got it",
                micOn = de ? "Mikrofon einschalten" : "Turn the microphone on",
                micOff = de ? "Mikrofon ausschalten" : "Turn the microphone off",
                micStarting = de ? "Mikrofon an ..." : "Microphone on ...",
                micPlaying = de ? "Mikrofon an - auf dem Rechner als „{device}“" : "Microphone on - on the machine as \"{device}\"",
                micNoDevice = de
                    ? "Der Rechner hat kein virtuelles Mikrofon. Dort ein virtuelles Audiokabel installieren (z. B. VB-CABLE) - der Agent spielt das Mikrofon hinein."
                    : "The machine has no virtual microphone. Install a virtual audio cable there (VB-CABLE, for one) - the agent plays the microphone into it.",
                micSwitchedOff = de ? "Das Mikrofon ist in den Einstellungen des Agents abgeschaltet." : "The microphone is switched off in the agent's settings.",
                micDenied = de ? "Der Browser gibt das Mikrofon nicht frei - in den Einstellungen der Seite erlauben." : "The browser does not hand out the microphone - allow it in the page's settings.",
                micUnsupported = de ? "Dieser Browser gibt hier kein Mikrofon heraus (nur über HTTPS)." : "This browser hands out no microphone here (HTTPS only).",
                micFailed = de ? "Das Mikrofon ließ sich nicht öffnen." : "The microphone could not be opened.",
                padConnected = de ? "Controller {n} verbunden - am Rechner ein Xbox-Controller" : "Controller {n} connected - an Xbox controller on the machine",
                padNoDriver = de
                    ? "Controller erkannt, aber dem Rechner fehlt der Treiber dafür (ViGEmBus). Dort installieren, dann geht er."
                    : "A controller was found, but the machine lacks the driver for it (ViGEmBus). Install it there and it works.",
                padSwitchedOff = de ? "Controller sind in den Einstellungen des Agents abgeschaltet." : "Controllers are switched off in the agent's settings.",
                keyboard = de ? "Tastatur" : "Keyboard",
                resolution = de ? "Auflösung des Rechners" : "The machine's resolution",
                resolutionAuto = de ? "An Fenster anpassen" : "Fit to window",
                resolutionNative = de ? "Wie am Rechner" : "As on the machine",
                // An agent's PC: "fit to window" only scales the picture; changing the PC's own resolution is a choice of its own.
                resolutionFitPicture = de ? "An Fenster anpassen" : "Fit to window",
                resolutionPc = de ? "Auflösung des PCs anpassen" : "Adapt the PC's resolution",
                monitorPrimary = de ? "Hauptbildschirm" : "main",
                monitorNext = de ? "Nächster Bildschirm (Strg+Alt+Umschalt+→)" : "Next monitor (Ctrl+Alt+Shift+→)",
                selfView = de ? "Sie sehen gerade den PC, an dem Sie sitzen – das Bild zeigt sich selbst. Auflösung und Steuerung sind deshalb aus." : "You are looking at the PC you sit at – the picture shows itself. Resolution and control are off for that reason.",
                selfControl = de ? "Trotzdem steuern" : "Control anyway",
                selfControlled = de ? "Sie steuern den PC, an dem Sie sitzen." : "You control the PC you sit at.",
                resolutionLoop = de ? "Die Auflösung des PCs bleibt jetzt, wie sie ist – sie hätte sich sonst immer weiter verkleinert." : "The PC's resolution stays as it is now – it would have kept getting smaller.",
                sessionRdp = de ? "Remotedesktop-Sitzung {id}" : "Remote desktop session {id}",
                target = de ? "Bildschirm über den Agent" : "Screen through the agent",
                cad = de ? "Strg+Alt+Entf senden" : "Send Ctrl+Alt+Del",
                noCad = de ? "Strg+Alt+Entf geht nur, wenn der Agent als Systemdienst läuft." : "Ctrl+Alt+Del only works when the agent runs as a system service.",
                switching = de ? "Der Rechner wechselt die Sitzung (Anmeldung oder Abmeldung) - gleich geht es weiter ..." : "The machine is switching sessions (sign-in or sign-out) - one moment ...",
                showBar = de ? "Leiste einblenden" : "Show the bar",
                fps = de ? "B/s" : "fps",
                statsTitle = de
                    ? "{fps} Bilder/s (höchstens {limit}), Hin und zurück {rtt} ms, {kbps} kbit/s, auf dem Rechner {agent} ms je Bild, Encoder: {encoder}"
                    : "{fps} fps (at most {limit}), round trip {rtt} ms, {kbps} kbit/s, {agent} ms per picture on the machine, encoder: {encoder}",
                fullscreen = de ? "Vollbild" : "Full screen",
                pasting = de ? "Füge ein ..." : "Pasting ...",
                filesWaiting = de ? "Die Verbindung war weg - die Dateien gehen rein, sobald sie wieder steht." : "The connection was gone - the files go in once it is back.",
                clipFailed = de ? "Die Zwischenablage des Rechners hat das nicht angenommen." : "The machine's clipboard did not take this.",
                clipFiles = de ? "Auf dem Rechner kopierte Dateien" : "Files copied on the machine",
                download = de ? "Herunterladen" : "Download",
                folder = de ? "Ordner (nicht ladbar)" : "Folder (cannot be downloaded)",
                close = de ? "Schließen" : "Close",
                perf = de ? "Leistungsanzeige im Bild" : "Performance numbers in the picture",
                perfHint = de
                    ? "Bilder/s gesendet/gezeigt, Laufzeit hin und zurück, Datenrate - darunter Bildgröße, Maßstab, Encoder und Zeit je Bild."
                    : "Pictures per second sent/shown, round trip, data rate - below it picture size, scale, encoder and time per picture.",
                perfPosition = de ? "Leistungsanzeige steht" : "Performance numbers stand",
                perfTopLeft = de ? "Oben links" : "Top left",
                perfTopRight = de ? "Oben rechts" : "Top right",
                perfBottomLeft = de ? "Unten links" : "Bottom left",
                perfBottomRight = de ? "Unten rechts" : "Bottom right",
                perfWaiting = "...",
                perfSize = de ? "Größe der Leistungsanzeige" : "Size of the performance numbers",
                perfSmall = de ? "Klein" : "Small",
                perfMedium = de ? "Mittel" : "Medium",
                perfLarge = de ? "Groß" : "Large",
                perfSizeHint = de ? "Klein: eine Zeile. Mittel: zwei Zeilen. Groß: zwei Zeilen und die letzte Minute als Verlauf." : "Small: one line. Medium: two lines. Large: two lines and the last minute as a graph.",
                graphFps = de ? "Bilder/s" : "Frames/s",
                graphLatency = de ? "Latenz" : "Latency",
                scale = de ? "Skalierung" : "Scale",
                fixedSizes = de ? "Feste Auflösung" : "A fixed resolution",
                notResizable = de
                    ? "Dieser Rechner behält seine eigene Auflösung (ein Mac über VNC, manche VNC-Server). „An Fenster anpassen“: Matgate verkleinert das Bild auf dieses Fenster - schneller und weniger Daten, beim Hineinzoomen wird es wieder schärfer. „Wie am Rechner“: jedes Pixel kommt. Mit dem Matgate-Agent auf dem Mac passt sich seine Auflösung dem Fenster an, und der Ton kommt mit."
                    : "This machine keeps its own resolution (a Mac over VNC, some VNC servers). \"Fit to window\": Matgate makes the picture as small as this window - faster and less data, sharper again when zoomed in. \"As on the machine\": every pixel comes. With the Matgate agent on the Mac, its resolution follows the window, and the sound comes along.",
                keyboardResize = de ? "Auflösung an die Tastatur anpassen" : "Fit the resolution to the keyboard",
                keyboardResizeHint = de
                    ? "An: der Rechner bekommt eine Auflösung, die über die Tastatur passt. Aus: das Bild bleibt, wie es ist - mit zwei Fingern verschieben, es folgt dem Zeiger."
                    : "On: the machine gets a resolution that fits above the keyboard. Off: the picture stays as it is - move it with two fingers, it follows the pointer.",
                windows = de ? "Fenster" : "Windows",
                wholeScreen = de ? "Ganzer Bildschirm" : "The whole screen",
                onlyWindow = de ? "Nur das gewählte Fenster zeigen" : "Show the chosen window only",
                onlyWindowHint = de ? "Das Fenster füllt das Bild und bleibt es, auch wenn es verschoben wird." : "The window fills the picture and stays it, wherever it is moved.",
                minimized = de ? "minimiert" : "minimised",
                frontWindow = de ? "vorn" : "in front",
            })));
    }

    // The browser's side of a screen: frames are queued and sent by one writer, so a slow browser holds up
    // neither the agent connection (which carries terminals and files too) nor the agent itself. Video is
    // paced by the browser's acknowledgements; if the queue still grows, sound and pointer moves give way.
    private sealed class BrowserScreen : IAgentScreenListener, IAsyncDisposable
    {
        private readonly WebSocket _socket;
        private readonly Channel<AgentFrame> _queue = Channel.CreateUnbounded<AgentFrame>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _writer;
        private int _queued;

        public BrowserScreen(WebSocket socket)
        {
            _socket = socket;
            _writer = Task.Run(WriteAsync);
        }

        public Task OnFrameAsync(AgentFrame frame)
        {
            Post(frame);
            return Task.CompletedTask;
        }

        public Task OnClosedAsync()
        {
            Post(new AgentFrame { Kind = "evt", Op = "screen.error", Data = new JsonObject { ["message"] = "The connection to the agent was lost." } });
            _queue.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public void Post(AgentFrame frame)
        {
            if (Volatile.Read(ref _queued) > 400 && frame.Op is "screen.audio" or "screen.pointer")
            {
                return;
            }

            Interlocked.Increment(ref _queued);
            _queue.Writer.TryWrite(frame);
        }

        private async Task WriteAsync()
        {
            await foreach (var frame in _queue.Reader.ReadAllAsync())
            {
                Interlocked.Decrement(ref _queued);
                if (_socket.State != WebSocketState.Open)
                {
                    continue;
                }

                try
                {
                    await _socket.SendAsync(AgentWire.Encode(frame), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
                }
                catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _queue.Writer.TryComplete();
            await _writer;
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                }
            }
            catch (WebSocketException)
            {
            }
        }
    }
}
