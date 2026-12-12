# ThixDesk, QuickDesk, MatDesk – Konzept und Plan

Stand: 12.12.2026 (Schritte 1–12 live, Schritt 13: Kern umgesetzt, Clients und Betrieb offen) · Entwurf zum Abarbeiten in kleinen Schritten (je Schritt eine Sitzung, ein Branch, ein PR)

## Kurz

| Teil | Was | Wo |
|---|---|---|
| **ThixDesk** | Desktop-App wie TeamViewer (Windows, macOS): **fremden PC sehen** (ID + Kennwort) und **eigenen PC freigeben** | neues Repo `ThixDesk`, Aufbau wie ThixGate |
| **QuickDesk** | Ein-Datei-Programm ohne Installation für den Kunden: zeigt ID + Kennwort, fragt „Zulassen?“, teilt den Bildschirm | Projekt im Repo `ThixDesk` |
| **Desk-API v1** | Das gemeinsame Protokoll: App-Anmeldung, Agent-Anbindung, Sitzung | spricht **Matgate** und **MatDesk** gleich |
| **MatDesk** | Abgespecktes Matgate: nur Vermittlung + Fernwartung (Geräte, QuickDesk-Sitzungen, Benutzer) | neues Repo `MatDesk` (Mat-App) |

Grundidee: **Es wird nichts neu erfunden.** Der Matgate-Agent kann schon alles, was ein Fernwartungs-Host braucht
(Bildschirm per DXGI + H.264, Maus/Tastatur, Ton, Zwischenablage, Sperrbildschirm als Dienst, **Verbindung zu Matgate
ohne offenen Port** über `/api/agent/attach`). Matgate kann schon App-Anmeldung per PKCE (`/app/authorize`, seit ThixGate)
und den Bildschirm eines Agents an einen Betrachter weiterreichen (`/api/agent/{id}/screen-socket`).
ThixDesk/QuickDesk/MatDesk setzen diese Teile neu zusammen.

```
   Kunde                         Server (einer davon)                    Supporter
┌──────────────┐  wss, ausgehend  ┌───────────────────────┐  wss, App-Token  ┌──────────────────────┐
│ QuickDesk    │ ───────────────► │ MatDesk  /  Matgate   │ ◄─────────────── │ ThixDesk (Betrachter)│
│ oder ThixDesk│  /api/desk/attach│                       │ /app/api/desk/…  │ ThixGate (Typ „Desk“)│
│ („freigeben“)│                  │ ID-Vergabe, Weiterl., │                  │ Matgate im Browser   │
│ oder Agent   │                  │ Rechte, Protokoll     │                  │                      │
└──────────────┘                  └───────────────────────┘                  └──────────────────────┘
```

Immer über den Server (kein Peer-to-Peer in v1). Beide Seiten bauen die Verbindung **ausgehend** auf – keine Ports, kein VPN.

---

## Begriffe

- **Host**: der PC, der gesehen wird (QuickDesk, ThixDesk „Diesen PC freigeben“, installierter Matgate-Agent).
- **Betrachter**: wer zusieht/steuert (ThixDesk, ThixGate, Matgate im Browser).
- **Server**: MatDesk oder Matgate (mehr Server-Arten gibt es nicht). Für ThixDesk ist der Server ein **Konto** in den Einstellungen
  („Proxy“ im Sinne der Idee). Mehrere Konten möglich, eines ist Standard.
- **Desk-ID**: 9 Ziffern (`123 456 789`), **vom Server vergeben** und **pro PC fest** (Schritt 10 C): derselbe PC bekommt auf demselben Server bei
  jedem Start dieselbe ID, solange er mindestens alle 90 Tage benutzt wird; ohne Maschinen-ID eine zufällige, flüchtige. Ein installiertes Gerät hat seine ID dauerhaft.
- **Sitzungs-Kennwort**: 6 Zeichen, **vom Host erzeugt**, nur auf seinem Bildschirm sichtbar, vom Host geprüft.
  Der Server kennt es nicht.
- **Einladung**: kurzer Code (`K7Q2`), den der Supporter auf dem Server erzeugt; steckt im Namen der QuickDesk-Datei.
  Ein Host mit Einladung erscheint direkt in der Liste des Supporters – ID abtippen entfällt.

---

## Desk-API v1 (das, was „kompatibel“ heißt)

Ein Server ist Desk-fähig, wenn er diese Wege anbietet. Matgate bekommt sie dazu (Schritt 3), MatDesk hat nur diese.
Die Typen liegen in `Mat.Remote.Contracts` (Ordner `Desk/`), damit Server und Apps nicht auseinanderlaufen.

### Erkennen

| Weg | Was |
|---|---|
| `GET /app/api/desk/info` (anonym) | `{ "api": 1, "kind": "matgate" \| "matdesk", "name": "…", "version": "…", "quickDesk": true, "features": ["screen","clipboard","audio","files","h264","viewmode","pcid"] }` – dazu `"unattended"`, wo der Server Geräte annimmt (`viewmode` und `pcid` sind Schritt 10), `"quickdesk-unattended"` (Schritt 11 B), `"anonymous"`, solange anonyme Verbindungen erlaubt sind, und `"relay"`, solange ein Weiterleitungs-Knoten gesund ist (Schritt 13) |

ThixDesk ruft das beim Anlegen eines Kontos auf und lehnt Server ohne `api >= 1` mit klarer Meldung ab.

### Anmeldung des Betrachters (unverändert aus Matgate)

`/app/authorize` + `POST /app/api/token` mit PKCE, **`client_id=thixdesk`**, Rücksprung auf `127.0.0.1:<port>`,
Geräte-Token `mgd_…`. Matgate: in der Zulassungsliste `thixdesk` ergänzen. MatDesk: Anmeldung im Browser über
**MatIdentity (OIDC)** oder lokales Konto, danach derselbe Ablauf. ThixGates Code dafür (`MatgateClient`, PKCE,
Loopback-Listener) wird übernommen.

### Host meldet sich an

| Weg | Was |
|---|---|
| `POST /api/desk/quick` (anonym, gebremst: 10/min je IP) | Body `{ "name": "PC-Name", "os": "windows", "version": "…", "invite": "K7Q2"? }` → `{ "deskId": "123456789", "attachToken": "mdq_…", "expiresIfIdle": 120 }`. Nur wenn der Server QuickDesk erlaubt (Einstellung; optional „nur mit Einladung“). |
| `GET /api/desk/attach` (WebSocket, `Authorization: Bearer mdq_…` oder Agent-Token) | dieselbe Verbindung wie `/api/agent/attach`, also **AgentWire** (4-Byte-Länge, JSON-Kopf, Nutzlast). Der Server behandelt den Host wie einen Agent. Endet der Socket, verfällt die QuickDesk-ID nach 2 Minuten. |

Installierte Geräte (Matgate-Agent mit `MatgateUrl`, ThixDesk „unbeaufsichtigt“) nutzen weiter
`/api/agent/attach` mit ihrem Agent-Token; sie haben eine feste Desk-ID.

### Betrachter verbindet

| Weg | Was |
|---|---|
| `GET /app/api/desk/sessions` | Hosts, die der Benutzer sehen darf: eigene Einladungen, Geräte mit Recht „Verbinden“; `{ deskId, name, os, kind: "quick"\|"device", since, invite?, busy }` |
| `POST /app/api/desk/invites` | `{ "note": "Frau Müller" }` → `{ "code": "K7Q2", "downloads": { "windows": "/desk/quick/K7Q2/windows", "macos": "…" } }` |
| `GET /app/api/desk/{deskId}/screen?picture=tiles\|h264&quality=…` (WebSocket, Bearer `mgd_…`) | **dasselbe Bildschirm-Protokoll wie `/api/agent/{id}/screen-socket`** im Browser. Vor dem ersten Bild: `desk.hello` → Host antwortet `desk.auth` (Kennwort nötig?) → Betrachter `desk.password` → Host fragt den Menschen am PC („Max Mustermann von *Server* möchte zugreifen – Zulassen / Ablehnen“) → `desk.accepted` oder `desk.denied`. Bei Einladungen des eigenen Supporters entfällt das Kennwort, **nie** die Nachfrage. |

Rechte: QuickDesk-Sitzungen sieht, wer die Einladung erstellt hat, und Benutzer mit „Fernwartung: alle Sitzungen“.
Jede Sitzung wird protokolliert (wer, welcher Host, von wann bis wann, Ergebnis der Nachfrage).

### Bildformat

- `h264` (wie heute im Browser): der Agent kodiert, der Betrachter dekodiert. ThixDesk dekodiert mit **OpenH264**
  (Cisco-Bibliothek, Windows und macOS; Matgate liefert sie für den Encoder schon mit – `Mat.Remote/Video/OpenH264.cs`
  um den Decoder `WelsCreateDecoder` erweitern).
- `tiles` (wie ThixGates „Sitzung auf Matgate“): geänderte Rechtecke als BGRX in zlib, verlustfrei, ohne Decoder.
  **v1 nimmt `tiles`**, weil ThixGates Zeichen-Code dafür fertig ist; `h264` folgt in Schritt 9 für langsame Leitungen.

### Bildschirm: Selbstansicht, Auflösung, Monitore (Schritt 12)

Alles zusätzlich und abwärtskompatibel: Ein Host übergeht Felder, die er nicht kennt; ein Betrachter, der nichts davon sendet, bekommt das Verhalten von vorher.
Namen und Bedeutung stehen in `Mat.Remote.Contracts/Desk/ScreenFrames.cs`. `DeskApi.Version` bleibt 1.

| Rahmen | Richtung | Felder (neu) |
|---|---|---|
| `screen.open` | Betrachter → Host | `monitor` **weglassen** (oder negativ) = Hauptbildschirm; `selfMark` (6–40 Zeichen `[A-Za-z0-9-]`): eine Zufallsmarke, die der Betrachter in den Titel seines eigenen Fensters setzt. Die Socket-Adresse nimmt beides als Query (`monitor`, `selfMark`); Matgate und `Mat.Desk.Server` (`DeskScreenRequest.SelfMark`, `Monitor < 0`) reichen es weiter |
| `screen.config` | Betrachter → Host | `selfMark` (dasselbe; der Browser schickt es nach `screen.ready` noch einmal, weil MatDesks eigener Viewer-Endpunkt es im Open noch nicht weitergibt); `fitUser: true`, wenn `fitWidth`/`fitHeight` von einer Wahl des Menschen kommen (Auflösung/Maßstab gewählt, das Browserfenster selbst in der Größe verändert oder auf einen anderen Bildschirm des Geräts gezogen); hat sich nur der Bildbereich geändert (eine Leiste, die Tastatur), geht die Größe **ohne** `fitUser` – dann entscheidet der Schutz des Hosts |
| `screen.input` `{t:"m"}` | Betrachter → Host | `w`, `h`: die Bildgröße (`screen.monitor` `width`/`height`), für die `x`/`y` gerechnet sind. Der Host rechnet auf die Größe um, die der Monitor jetzt hat. Zwischen einem eigenen Auflösungswechsel und dem folgenden `screen.monitor` (höchstens 3 s) verwirft der Host Bewegungen |
| `screen.self` (neu) | Host → Betrachter | `{ session, selfView, viewerMonitor, monitor }`: Ein Fenster des gezeigten Desktops trägt die Marke im Titel (`selfView: true`, `viewerMonitor` = Index des Monitors mit dem Fenster, `-1` unbekannt/minimiert) bzw. nicht mehr. Geprüft beim Öffnen (vor jeder Auflösungsänderung) und alle 3 s |
| `screen.monitor` | Host → Betrachter | dazu `monitorName`, `monitorLeft`, `monitorTop`, `primary`, `monitors` (die ganze Liste), `selfView`, `resolutionHeld` (`""`, `"self"`, `"loop"`, `"hold"`), unter Windows `sessionId` und `sessionKind` (`"console"` \| `"rdp"`) |
| `screen.monitors` (neu) | Host → Betrachter | `{ session, monitor, monitors }`: Die Monitorliste hat sich geändert (an-/abgesteckt, andere Auflösung, andere Lage); geprüft alle 2 s |
| Monitorliste (`screen.ready`, `screen.monitors`, `screen.monitor`) | Host → Betrachter | je Eintrag dazu `left`, `top` (negativ links von/über dem Hauptbildschirm). **Index 0 ist der Hauptbildschirm** (Windows: der Ausgang bei 0,0 zuerst, dann die übrigen in DXGI-Reihenfolge); die Liste ist nach Index sortiert, der erste Eintrag ist also der Hauptbildschirm (wie unter X11 und macOS) |
| `screen.pointer` | Host → Betrachter | Agent: `x`/`y` sind jetzt der **Hotspot** (DXGI liefert die linke obere Ecke der Zeigerform; korrigiert im Agent, der Betrachter zieht den Hotspot wie bisher ab). Matgates RDP-Engine: `{ x, y, server: true }`, wenn der RDP-Server den Zeiger selbst versetzt (Fast-Path-Update 8, Slow-Path `TS_PTRMSGTYPE_POSITION`) – nur der Ort; ob er sichtbar ist, bleibt, was die Sitzung zuletzt gesagt hat (`screen.pointer { visible, local: true }`): ein versteckter Zeiger bleibt versteckt |

**Regeln des Hosts (Mat.Agent, `ScreenPlugin`):**
- **Auflösung:** `auto` folgt einer Größe, die *nicht* vom Menschen kommt, nie innerhalb von 5 s nach der eigenen Änderung (danach wird die Anfrage erneut geprüft), nie zur zuletzt gesetzten Größe und höchstens **einmal pro Sitzung nach unten** (die Anpassung beim Öffnen ist dieses eine Mal). Eine Größe mit `fitUser` wird sofort befolgt und erlaubt wieder eine Verkleinerung (`AutoResolutionGuard`). Nach erkannter Selbstansicht gilt `auto` für den Rest der Sitzung als `native` (eine von Hand gewählte Auflösung gilt weiter).
- **Mehrere Monitore:** Ändert der Host einen von mehreren Monitoren, schreibt er alle mit ihrer jetzigen Lage (`DM_POSITION`, `CDS_UPDATEREGISTRY|CDS_NORESET`) und wendet sie einmal an; bei einem Monitor bleibt es beim vorübergehenden `CDS_FULLSCREEN`.
- **Zurückstellen garantiert:** bei jedem Ende (Betrachter geht, Socket weg, Übernahme durch einen anderen Betrachter, `Stop` nach Zeitablauf, Update/Programmende über `ProcessExit`). Vor jeder Änderung schreibt der Prozess `display-changed-<pid>.json` (SYSTEM: `%ProgramData%\Matgate Agent`, sonst `%LOCALAPPDATA%\Matgate Agent`) mit den ursprünglichen Modi; der nächste Prozess, der einen Bildschirm zeigt, stellt die Dateien beendeter Prozesse zurück. Im Dienst ist das der Bildschirm-Helfer, der sonst erst beim nächsten Betrachter startet: Findet der Dienst beim Start eine solche Datei (das Update beendet den Helfer hart), startet er sofort einen Helfer nur dafür (`LeftoverRestore.AtServiceStart`). Jede Änderung und jedes Zurückstellen steht im Agent-Log (Monitor, vorher → nachher, Grund).
- **Sitzung (Dienst):** Konsole, wenn dort jemand angemeldet ist; sonst genau eine aktive RDP-Sitzung mit Benutzer, falls es genau eine gibt; sonst die Konsole (`SessionChoice`). Der Betrachter erfährt es über `sessionId`/`sessionKind`. Gibt es kurz keine Konsolensitzung (Wechsel beim An-/Abmelden), bleibt ein laufender Helfer, wo er ist (`SessionChoice.Misplaced`).

**Regeln des Betrachters (Browser, `AgentScreenPage`; Vorgabe für ThixDesks eigenen Betrachter):**
- Agent/Gerät: Standard `native` („An Fenster anpassen“ skaliert nur das Bild), `auto` heißt „Auflösung des PCs anpassen“ und ist eine eigene Wahl; RDP/VNC über Matgates Engine bleiben bei `auto`. Gespeichert unter `matgate.screen.resolution.v2.<id>` (ein altes `auto` gilt nicht als Wahl, eine alte feste Auflösung schon); Monitor unter `matgate.screen.monitor.v2.<id>`, nur wenn der Mensch ihn wählt.
- `fitUser` nur, wenn sich das Fenster wirklich durch den Menschen ändert (`outerWidth/outerHeight` bei gleichem eigenem Bildschirm, oder `screenX/screenY`, wenn es auf einen anderen Bildschirm gezogen wurde); ändert sich nur der Bildbereich, ohne `fitUser`. Gar nichts geht in den 3 s nach einem `screen.monitor` mit neuer Größe; hat sich der eigene Bildschirm (`screen.width/height`) geändert, schaut die Seite nach 1,2 s noch einmal und sendet nur, wenn bis dahin kein `screen.monitor` kam (dann war es der Mensch, der das Fenster auf einen anderen Bildschirm gezogen hat).
- Bei `screen.self { selfView: true }`: keine Eingaben mehr, Hinweis „Sie sehen gerade den PC, an dem Sie sitzen – das Bild zeigt sich selbst. Auflösung und Steuerung sind deshalb aus.“ mit „Trotzdem steuern“; ohne gewählten Monitor einen anderen zeigen als `viewerMonitor` (aus dem letzten `screen.self`; geprüft bei `screen.self`, `screen.ready`, `screen.monitor` und `screen.monitors`, weil `screen.self` vor `screen.ready` kommen kann; nach einem neuen Socket wird dieser andere Monitor gleich im Open erbeten, gespeichert wird er nicht). Einmal erkannt bleibt es für die Seite so.
- Jede Bewegung trägt die Bildgröße, für die sie gerechnet wurde – mitgespeichert beim Rechnen, nicht die beim Senden einen Frame später.
- Monitorwahl ab zwei Monitoren, Knopf „Nächster Bildschirm“ und Strg+Alt+Umschalt+→/←.

---

## QuickDesk mit Adresse im Dateinamen

**Eine** signierte Datei für alle Server; der Server gibt sie nur **umbenannt** heraus. Kein Neubau, kein Signieren je Kunde.

```
QuickDesk_<code>.exe              Windows
QuickDesk_<code>.zip  →  QuickDesk_<code>.app    macOS (Zip, damit der Name am .app-Ordner hängt)
```

`<code>` = base64url (ohne `=`) aus kompaktem JSON:

```
{"v":1,"u":"https://desk.rltx.de","i":"K7Q2"}
→ QuickDesk_eyJ2IjoxLCJ1IjoiaHR0cHM6Ly9kZXNrLnJsdHguZGUiLCJpIjoiSzdRMiJ9.exe
```

| Feld | Pflicht | Bedeutung |
|---|---|---|
| `v` | ja | Format-Version, `1` |
| `u` | ja | Server-Adresse; nur `https`, `http` nur für `localhost`/`127.0.0.1` |
| `i` | nein | Einladungscode |
| `n` | nein | Anzeigename des Supports („Support Schmoldt IT“), sonst `name` aus `/app/api/desk/info` |

Lesen (in QuickDesk, `QuickDeskName.TryParse(fileName)`):

1. Dateiname ohne Endung; Download-Zusätze am Ende entfernen: ` (1)`, `(1)`, `-1`, ` - Kopie`.
2. Teil nach dem ersten `QuickDesk_` (Groß/klein egal) nehmen, base64url dekodieren, JSON lesen, prüfen.
3. Gesamtlänge des Namens < 200 Zeichen (Server lehnt längere Adressen beim Erzeugen ab).
4. macOS: Name des `.app`-Ordners aus `AppContext.BaseDirectory` (drei Ebenen hoch: `Contents/MacOS/`).
5. Kein gültiger Code → QuickDesk fragt nach der Adresse („Adresse Ihres Supports“), merkt sie sich nicht.

Warum das trägt:

- **Windows:** Umbenennen bricht die Authenticode-Signatur nicht; SmartScreen-Ruf hängt am **Hash**, und alle Kunden
  bekommen dieselbe Datei → der Ruf wächst für alle.
- **macOS:** Umbenennen des `.app`-Ordners bricht Signatur und angehefteten Notarisierungs-Beleg nicht; App
  Translocation verschiebt, benennt aber nicht um. **Prüfen in Schritt 6 auf dem macOS-Runner:** umbenennen,
  `codesign --verify --deep --strict`, `spctl -a -vv`, starten.
- Der Server baut nichts: `GET /desk/quick/{invite}/{os}` liefert die hinterlegte Datei mit
  `Content-Disposition: attachment; filename="QuickDesk_<code>.exe"` (macOS: Zip im Speicher gebaut, `.app` darin umbenannt).

Plan B, falls ein Weg den Namen verliert (Mail-Anhänge, manche Browser): Code zusätzlich als **unsignierter
Authenticode-Anhang** (wie ScreenConnect/Zoom) – erst bauen, wenn es in der Praxis fehlt.

**Gegen Missbrauch** (Betrüger bauen sich eine QuickDesk mit eigenem Server): QuickDesk zeigt die **Adresse des Servers groß** (den Namen, den ein Server sich gibt, nur klein darunter),
fragt **immer** vor dem Zugriff, zeigt während der Sitzung einen roten Rahmen + Leiste „*Name* sieht Ihren Bildschirm –
Beenden“, und endet beim Schließen vollständig (keine Installation, kein Autostart, kein Dienst).

---

## ThixDesk – die App

Aufbau, Gerüst, Design und Verteilung wie **ThixGate** (Avalonia 11.3, MatDesktop-Kopie, .NET 10, Setup, Updates,
Tray, ThixLauncher, MatDesign-Regeln DESK/TRAY/SETUP). Matgate als Git-Submodul `external/Matgate`.

```
ThixDesk/
  src/ThixDesk.Core     Konten (Server), Desk-API-Client, Sitzungsliste, Verlauf, Einstellungen, QuickDeskName
  src/ThixDesk          Avalonia-App: Start, Betrachter-Tabs, Freigeben, Einstellungen, Tray
  src/QuickDesk         Ein-Fenster-Host ohne Installation (verweist auf Mat.Agent)
  tests/ThixDesk.Tests, tests/ThixDesk.UiTests
  external/Matgate      Submodul: Mat.Remote(.Contracts), agent/Mat.Agent
```

**Startseite** (wie TeamViewer, zwei Spalten; seit Schritt 10 D verbindlich so: **beide Seiten immer sichtbar**, nach Richtung getrennt – „Ihre ID“ = eingehend, „Verbinden“ = ausgehend):

- links **„Diesen PC freigeben“**: Ihre ID `123 456 789`, Kennwort `x7k2pq` (neu würfeln, kopieren), Server-Auswahl,
  Schalter „Unbeaufsichtigter Zugriff“ (installiert den Matgate-Agenten als Dienst mit `MatgateUrl` = Server; ab Schritt 9).
- rechts **„Anderen PC steuern“**: Feld Desk-ID → Verbinden; darunter **Wartende Sitzungen** (Einladungen, Geräte) aus
  `/app/api/desk/sessions`, Knopf **„QuickDesk erstellen“** (Notiz → Link + Datei herunterladen/kopieren), **Verlauf**.

**Einstellungen → Server**: Liste der Konten (MatDesk, Matgate, erkannt über `/app/api/desk/info`),
Anmelden im Browser, Abmelden, Standard setzen. Token im Tresor (DPAPI / Schlüsselbund) wie ThixGate.

**Betrachter-Tab**: ThixGates Sitzungsansicht (Bild, Maus, Tastatur mit Scancodes, Strg+Alt+Entf, Vollbild-Leiste,
Statusleiste mit Bilder/s und Latenz, Qualität). Eingangsbildschirm „Warte auf Bestätigung am anderen PC…“.

ThixCloud: App-ID **`desk`**, MatCloud-Version **1.24.0** (nächste nach `mail` 1.23.0 – vor dem Eintragen in MatDesign
`docs/APPS.md`/CLOUD prüfen). Abgeglichen werden nur Server-Konten (ohne Token) und Favoriten-IDs.

---

## MatDesk – das abgespeckte Matgate

Eine Mat-App nach Plattform-Vertrag: MatIdentity-Anmeldung, MatUi, `/api` (health/state/configure/actions),
Docker-Image, MatDock-Katalog, Store. Sie hat **nur**:

- Desk-API v1 (oben), Agent-Anbindung, Weiterleitung Host ↔ Betrachter
- **Fernwartung im Browser**: Sitzungsliste, Einladungen/QuickDesk erzeugen, Geräte, Protokoll, Betrachter im Browser
  (Matgates `AgentScreenPage` – dieselbe Seite)
- Benutzer/Gruppen schlicht: Rolle „Supporter“ (eigene Einladungen) und „Admin“ (alles, Einstellungen, Geräte zuweisen)
- Einstellungen: QuickDesk an/aus/„nur mit Einladung“, Anzeigename, Logo für QuickDesk, Aufbewahrung des Protokolls

**Nicht**: RDP/VNC/SSH, Dateien, Datenbanken, Websites, Guacamole, Browser-Farm, Tunnel.

Technik: Die Server-Teile sind aus Matgate in eine Bibliothek **`Mat.Desk.Server`** gezogen (Schritt 7, erledigt) –
ID-Vergabe, Einladungen, Attach-Verwaltung (`AgentClient`), Weiterleitung, App-Geräte-Token, Protokoll –
und von Matgate **und** MatDesk benutzt. Erst ziehen, wenn Desk in Matgate läuft (Schritte 3–6): dann wird
funktionierender Code verschoben, kein unfertiger.

---

## Plan

Jeder Schritt: eigener Branch, Tests grün, CLAUDE.md/README des Repos nachgeführt, kurzer Eintrag in diesem Dokument
(„erledigt (Version)“). Reihenfolge ist verbindlich, wo „braucht“ steht.

### Schritt 1 – Grundlagen festlegen (klein, ohne Code) – **erledigt (7.12.2026)**

Akzent `#9333EA`, MatDesk-Port 7093, App-ID `desk`. Repos [Real-TTX/ThixDesk](https://github.com/Real-TTX/ThixDesk) und [Real-TTX/MatDesk](https://github.com/Real-TTX/MatDesk): **privat** (die übrigen Thix-/Mat-Repos sind öffentlich – umstellen, wenn es so weit ist), Branches `main` und `dev`, Actions eingeschaltet; bisher nur README, `.gitignore`, `.gitattributes`, `.editorconfig` (aus ThixGate bzw. MatRoom). Lokal unter `Development/ThixDesk` und `Development/MatDesk`.


- Akzent steht fest (`#9333EA`, siehe Entscheidungen). MatDesk-Port **7093** (siehe Entscheidungen), App-ID `desk`.
- Repos `ThixDesk` und `MatDesk` auf GitHub anlegen (privat), **Actions in den Repo-Settings einschalten**.
- **Fertig wenn:** Werte stehen in diesem Dokument unter „Entscheidungen“.

### Schritt 2 – `Mat.Agent` aus dem Agent herauslösen (Matgate) – **erledigt (Agent 0.16.1, 7.12.2026)**

- Neues Projekt `agent/Mat.Agent` (net10.0 bzw. Windows-TFM wie der Agent): `Screen/*`, `Connection.cs`,
  `AgentConfig.cs` (nur der Teil für Bildschirm/Verbindung), `Machine.cs`, Wire-Typen. `Matgate.Agent` verweist darauf.
- Namespaces bleiben (`Matgate.Agent.*`), **keine Verhaltensänderung** – wie Stufe 0 bei `Mat.Remote`.
- `Connection` bekommt eine Schnittstelle für „welche Plugins“ (QuickDesk: nur Bildschirm).
- **Fertig wenn:** Agent-Workflow (Windows, Linux, macOS) grün, Agent-Tests grün, der installierte Agent verbindet wie vorher.

Umgesetzt als reiner Umbau, ohne Verhaltensänderung. Geprüft: Windows-Agent nativ gestartet und über AgentWire befragt (hello,
Logo, `sys.stats`, Dateien, `pty.list`, Update, Tunnel aus, unbekannte Anfrage, Bildschirm im Testmodus), Snapshot der Fenster.

- **`agent/Mat.Agent`** (Bibliothek, `net10.0-windows` bzw. `net10.0` – `Matgate.Agent` reicht seine Wahl `AgentForWindows` durch,
  beide werden fürs gleiche System gebaut): `Connection`, `AgentWire` (Link auf `Matgate/Agent/AgentWire.cs`), `Screen/*`,
  `Unix/Screen/*` (+ OpenH264-Link), `SessionNative`, `HostLink`/`FramePipe`, `AgentLog`, `Machine`, `IAgentScreen`/`NoScreen`/
  `AgentPlatform`. Namespaces `Matgate.Agent.*`; `InternalsVisibleTo("matgate-agent")`.
- **Konfiguration:** `AgentCoreConfig` (`Token`, `Name`, `MatgateUrl`, `Screen`, `Microphone`, `Gamepads`), `AgentConfig` erbt davon und
  behält den Rest (Port, Zertifikat, Dateien, Terminals, Tunnel, Updates). Die Datei bleibt dieselbe.
- **Schnittstelle:** `IAgentPlugin` (`Describe` für „hello“, `Answers`/`AnswerAsync`, `TakesEvent`/`EventAsync`, `Detached`).
  `Connection(socket, AgentCoreConfig, version, IReadOnlyList<IAgentPlugin>)` kennt nur noch diese Liste; sie sagt hello, reicht
  Anfragen und Ereignisse weiter und meldet das Ende der Verbindung. Mat.Agent bringt `ScreenAgentPlugin` mit (= QuickDesk bietet
  nur das an). Der Matgate-Agent übergibt wie bisher alles (`Offer()` in `Program.cs`, je Verbindung neu wegen des Tunnels):
  `FilesAgentPlugin`, `ScreenAgentPlugin`, `TunnelAgentPlugin`, `TerminalsAgentPlugin`, `UpdatesAgentPlugin`, `MachineAgentPlugin`
  (Logo, `sys.stats`) in `AgentPlugins.cs`.
- **Bleibt in `Matgate.Agent`:** Dateien, Terminals, Tunnel, Updates, Setup/Installer, Tray, MatDesktop, `AgentInstall`, die
  Installationsordner der Fenster (`InstallFolders`) und die Hilfsprozess-Seite `SessionHost`.
- Dockerfile von `tests/agent-linux`, `Matgate.slnx`, Workflow-Kommentar, `agent/README.md` und `docs/PLAN.md` nachgeführt.
- **Nicht möglich auf diesem Rechner (kein Docker Desktop):** `tests/agent*.js` (brauchen das Gateway im Container) und das
  Linux-Image – das übernimmt die CI; Linux und macOS sind hier nur gebaut (`-r linux-x64`), nicht gestartet.

### Schritt 3 – Desk-API v1 in Matgate (braucht 2) – **erledigt (Matgate 0.66.0, 7.12.2026)**

- Verträge in `Mat.Remote.Contracts/Desk/` (Info, QuickRequest/Response, SessionEntry, Invite, Handshake-Nachrichten).
- `Web/EndpointMapping.Desk.cs`: `/app/api/desk/info`, `POST /api/desk/quick` (Ratenbremse), `/api/desk/attach`,
  `/app/api/desk/sessions`, `POST /app/api/desk/invites`, `/app/api/desk/{deskId}/screen`.
- `Services/DeskRegistry.cs`: 9-stellige IDs (zufällig, nicht fortlaufend, Kollision prüfen), Ablauf nach 2 min ohne
  Socket, Einladungen (`desk-invites.json`, 7 Tage gültig), Zuordnung Einladung → Supporter.
- Der Screen-Socket nutzt den vorhandenen Weg von `AgentScreenSocketAsync`; neu sind nur Bearer-Auth (`mgd_…`) und
  die Desk-ID statt der Verbindungs-GUID.
- `client_id=thixdesk` zulassen. Protokoll-Einträge „Desk-Sitzung“.
- Einstellungen → Fernwartung: QuickDesk an/aus/nur mit Einladung, Anzeigename.
- **Tests:** Fake-Host (AgentWire) + Fake-Betrachter über WebSocket-Paar: ID-Vergabe, Ablauf, Rechte (fremde Einladung
  unsichtbar), Ratenbremse, Screen-Socket ohne/mit falschem Token.

Umgesetzt (Branch `feature/desk-api`); `Mat.Remote.Contracts` gab es noch nicht und wurde als kleines Projekt neben `Mat.Remote` angelegt
(`Mat.Remote.Contracts/Desk/`: `DeskApi` mit Pfaden/Konstanten, `DeskInfo`, `QuickRequest/Response`, `DeskSessionEntry`, `InviteRequest/Response`,
`DeskOps` + Handshake-Nachrichten; ohne Abhängigkeiten, in `Matgate.slnx` und im Dockerfile). Die Handshake-Nachrichten sind Ereignisse
der Bildschirm-Leitung (AgentWire-Frame, `Data.session`), nicht eigene Wege.

- **Schichten:** `Web/EndpointMapping.Desk.cs` trägt nur Anfragen und Antworten. `Services/DeskService` (Betrachter-Anmeldung, Listen, Auflösen
  einer ID, Einstellung), `Services/DeskRegistry` (IDs, Einladungen, Sichtbarkeit), `Services/DeskSettingsStore` (Einstellungen + Protokoll) und
  `Agent/DeskRelay` (die beiden Sockets, Handshake) enthalten die Logik. `Agent/ScreenOps` ist die Liste der Betrachter-Ereignisse, die der
  Browser-Bildschirm und der Desk-Bildschirm teilen; `AccessResolver.CanUseAgentTerminal` die Regel „darf steuern“ (vorher privat im Endpunkt).
- **IDs:** neun Ziffern, zufällig, erste nicht 0, Kollisionsprüfung gegen lebende Hosts und Geräte. QuickDesk-Hosts liegen nur im Speicher
  (`expiresIfIdle` = 120 s, wie im Plan „2 min ohne Socket“; der Beispielwert 600 im Abschnitt „Desk-API v1“ war ein Versehen); installierte Geräte
  bekommen ihre feste ID beim ersten Mal (`desk-devices.json`). Einladungen: `desk-invites.json`, vier Zeichen ohne 0/O/1/I/L, sieben Tage.
- **Sichtbarkeit** (`GET /app/api/desk/sessions`): QuickDesk-Hosts mit der eigenen Einladung; alle für Administratoren und für das neue Recht
  **„Fernwartung: alle Sitzungen sehen“** (`MatgateUser.CanSeeAllDesk`, im Benutzerformular; alte Benutzer lesen als `false`); installierte Agents, die
  online (selbst angebunden) sind und auf die der Benutzer „Verbinden“ hat. Per ID erreicht einen QuickDesk-Host jeder angemeldete ThixDesk-Benutzer
  (das Kennwort und die Nachfrage sind Sache des Hosts); ein Gerät nur, wer es auch im Browser öffnen dürfte (nur „Ansehen“ = nur zusehen).
- **Handshake** (`/app/api/desk/{id}/screen`): der Server reicht `desk.hello/auth/password/accepted/denied` durch und fasst sie nicht an. Er ergänzt
  im `desk.hello` an den Host, was nur er sagen kann: `viewer` (Anzeigename), `server` (Anzeigename der Einstellungen), `inviteOwner` (die
  Einladung gehört diesem Betrachter → Schritt 4 verlangt dann kein Kennwort, die Nachfrage bleibt). Bis `desk.accepted` kommt, erreicht kein Eingabe-
  Ereignis den Host und kein Bild den Betrachter; erst danach öffnet der Server den Bildschirm (`screen.open` mit `picture`). Neu gegenüber dem
  Plan: `desk.bye` (Server → Host: der Betrachter ist gegangen, Nachfrage schließen), Grund `timeout` (niemand antwortete in 3 min) und ein
  Betrachter je Host zugleich (`busy`; auch in der Liste). Bei installierten Geräten antwortet der Server selbst `desk.accepted` (Matgates Rechte
  ersetzen Kennwort und Nachfrage; v1 ohne H.264-Decoder im Betrachter, siehe Schritt 9).
- **Anmeldung:** `client_id=thixdesk` ist zugelassen, mit eigenem Text in der Zulassungsfrage. Ein ThixDesk-Token gilt nur für die Desk-API
  (und `me`/`logout`), nicht für Bibliothek, Relay und Sitzungen von ThixGate; ein ThixGate-Token nicht für die Desk-API.
- **Protokoll:** jede Desk-Sitzung kommt ins Journal `desk-log.json` (die letzten 500: wer, welcher Host, von–bis, Ergebnis) und ins Log
  („Desk session: …“). Zu sehen unter **Verwaltung → Fernwartung**, wo auch QuickDesk an/aus/nur mit Einladung und der Anzeigename stehen
  (`desk-settings.json`).
- **Ratenbremse:** `POST /api/desk/quick` 10/min je Adresse (gleitendes Fenster, `DeskQuickLimiter`; jede Anfrage zählt).
- `POST /app/api/desk/invites` liefert `downloads` mit `/desk/quick/{code}/{os}` – ausgeliefert werden die Dateien erst in Schritt 6.
- **Tests:** `tests/unit/Desk.Tests` (41): IDs, Ablauf, Einladungen, Sichtbarkeit, Einstellung, Ratenbremse, der Handshake mit Fake-Host und
  Fake-Betrachter über WebSocket-Paare (Annehmen, Ablehnen, Kennwort falsch, besetzt, keine Antwort, Betrachter/Host geht, Gerät) und die Endpunkte auf
  einem echten Listener (ohne Token, falscher Token, Token der anderen App, unbekannte ID, Ende zu Ende).
- **Nicht geprüft:** die Seite Verwaltung → Fernwartung im Browser (nur gebaut) und der Docker-Build (kein Docker auf diesem Rechner).

### Schritt 4 – Desk-Modus im Agent (braucht 2, parallel zu 3 möglich) – **erledigt (Agent 0.17.0, Mat.Agent 0.2.0, 8.12.2026)**

- In `Mat.Agent`: `DeskHost` – holt per `POST /api/desk/quick` eine ID, verbindet `/api/desk/attach`, erzeugt
  das Kennwort (6 Zeichen ohne 0/O/1/l), führt den Handshake (`desk.hello/auth/password/accepted/denied`), fragt über
  einen Rückruf `Func<DeskRequest, Task<bool>> confirm` den Menschen.
- Bildformat `tiles` im Agent: aus den geänderten Bereichen von `DesktopCapture` BGRX-Rechtecke in zlib, mit
  `screen.ack`-Takt (Format wie Matgates `screen.tiles`, gleiche Klasse wiederverwenden, nicht nachbauen).
- Höchstens **ein** Betrachter gleichzeitig im Desk-Modus.
- **Tests:** Handshake (falsches Kennwort → 3 Versuche, dann 30 s Sperre), Ablehnen, Tiles gegen ein Testbild.

Umgesetzt (Branch `feature/desk-host`, auf Schritt 3 aufgebaut). Alles in `agent/Mat.Agent/Desk/` und `Screen/TileEncoder.cs`, plattformneutral
(Windows, Linux und macOS bauen es); kein Fenster – die Nachfrage ist der Rückruf, das Fenster ist Schritt 6.

- **`DeskHost`:** `POST /api/desk/quick`, `/api/desk/attach` (Bearer `mdq_…`, `Connection` wie überall), hält die Verbindung; nach einem Abbruch kommt er mit
  **demselben Token** zurück (zwei Minuten gehört die ID noch ihm), danach – oder wenn der Server sie vergessen hat (401) – fragt er nach einer neuen ID.
  Zustände `Starting/Online/Reconnecting/Failed/Stopped`, `DeskId`, `Password`, `Viewer`, `Problem`, Ereignis `Changed` (daraus baut Schritt 6 sein Fenster).
  Weist der Server den Host ab (`quickdesk_off`, `invite_required`, `invite_unknown`), bleibt er `Failed` mit dem Grund des Servers. Adresse nur `https`,
  `http` nur für diesen Rechner (`DeskHost.CheckServer`, dieselbe Regel wie für den Namen der QuickDesk-Datei).
- **`DeskHandshake`:** Kennwort (6 Zeichen aus 57, **ohne 0 O 1 I l** – das große I kam zur Liste des Plans dazu –, kryptografisch zufällig, `NewPassword()`), drei
  Versuche (`desk.auth` meldet `attemptsLeft`, neu in `DeskAuth`), danach `desk.denied "password"` und **30 s Sperre** (jedes `desk.hello` davor wird
  ohne Versuch mit `password` abgewiesen). Bei `inviteOwner=true` (setzt der Server, siehe Schritt 3) **kein Kennwort, die Nachfrage immer**. Die Nachfrage läuft auf
  eigener Task (`DeskRequest`: Betrachter, Server, Eingeladen, `Cancelled`), damit `desk.bye` durchkommt; ein spätes „Ja“ nach dem Weggehen des Betrachters wird verworfen.
  **Ein** Betrachter zugleich (`busy`). `desk.bye` und Verbindungsabbruch beenden Nachfrage bzw. Sitzung und stoppen den Bildschirm.
- **`DeskGate`:** das einzige Plugin der Desk-Verbindung, davor liegt der Bildschirm. `screen.open` und jedes `screen.*`-Ereignis des Betrachters (Maus, Tastatur,
  Zwischenablage) gehen **nur für die angenommene Sitzung** durch – der Server hält schon selbst zurück (`DeskRelay`), der Host verlässt sich nicht darauf.
- **`tiles`:** `ScreenTiles` (Packen **und** Entpacken, `Format`) liegt jetzt in `Mat.Remote.Contracts/Desk` und ist die eine Klasse für Matgates Sitzung für Apps
  (`ScreenSession.PackTile`/`TileFormat` rufen sie nur noch auf – keine Verhaltensänderung), den Agenten und später ThixDesk. Im Agenten (`ScreenSession` in
  `Screen/ScreenPlugin.cs`) ersetzt `TileVideoEncoder` den H.264-Encoder, wenn `screen.open` `picture=tiles` trägt: kein Skalieren, kein NV12, der Takt
  (`screen.ack`, höchstens drei unterwegs) ist derselbe, höchstens 30 Bilder/s. **Abweichung vom Plan:** die Aufnahmen (DXGI, X11, macOS) melden nur „das Bild hat sich
  geändert“, nicht wo – das Rechteck wird deshalb durch Vergleich mit dem Bild davor gefunden (`TileEncoder`; das vierte Byte eines Pixels zählt nicht).
  DXGI-Änderungsrechtecke könnten das später abkürzen, wenn der Vergleich auf großen Bildschirmen zu viel kostet.
- **Zum Ausprobieren:** `matgate-agent desk --server <url> [--invite code] [--name PC]` (`DeskConsole` in `Mat.Agent`, Aufruf in `Program.cs`): ID und Kennwort auf der
  Konsole, die Nachfrage „Allow? [y/N]“ auf der Konsole, `new` würfelt das Kennwort neu, `quit` beendet; Status 1, wenn der Server den Host abweist, 2 bei falscher Adresse.
- Das Projektgerüst: `Mat.Agent` verweist auf `Mat.Remote.Contracts` (`GlobalPropertiesToRemove="AgentForWindows"`, damit der Bau nicht doppelt und gleichzeitig
  läuft), der Agent-Workflow läuft auch bei Änderungen dort. Der installierte Matgate-Agent bietet den Desk-Modus **noch nicht** an (Schritt 5/9: „Unbeaufsichtigter Zugriff“
  bzw. ThixDesk „Diesen PC freigeben“ benutzen `DeskHost`).
- **Tests:** `tests/unit/DeskHost.Tests` (49, im Windows-Bau; Mat.Agent und Matgate tragen beide `AgentWire`, darum erreicht der Test Matgate über den extern alias
  `MatgateServer`): `TileEncoder` (ganzes Bild, nichts geändert → kein Tile, ein Pixel, zwei Stellen → ein Rechteck, Schlüsselbild, Tiles übereinandergelegt = Bild),
  Handshake (Kennwort richtig/falsch, 3 Versuche, 30 s Sperre mit steuerbarer Uhr, Ablehnen, Einladung ohne Kennwort aber mit Nachfrage, `desk.bye` während der Nachfrage,
  zweiter Betrachter, neues Kennwort, Gate), der Bildschirm im Testmodus als Tiles (ganzes Bild, dann nur die Änderung, Takt ohne Bestätigung, ohne `picture` weiter Video) und
  **der Host gegen Matgates echte Serverseite** (`DeskRelay` auf echtem Listener, Fake-Betrachter): ID, Kennwort, Nachfrage mit Namen, Bild als Tiles, Einladung, Ablehnen, Sperre,
  Wiederverbinden mit gleicher ID, abgelaufene ID → neue, abgewiesener Host, dazu die Konsole (ID/Kennwort, Ja, Nein, `new`, `quit`, Abweisung).
- **Nicht geprüft:** die echte Bildschirmaufnahme (DXGI, X11, macOS) als Tiles – die Tests nehmen das erzeugte Bild des Testmodus (ein Versuch mit der echten Aufnahme scheiterte hier: die Sitzung dieser Umgebung hat keinen Bildschirm, „This machine shows no screen right now“); der Vergleich ist plattformneutral, aber
  die Last auf einem großen Bildschirm ist nicht gemessen. Linux und macOS sind gebaut (`-r linux-x64`, `-r osx-arm64`), nicht gestartet; der Agent-Workflow auf CI läuft erst mit dem PR.
### Schritt 5 – ThixDesk-Gerüst und Betrachter (braucht 3) – **erledigt (ThixDesk-Version 0.1, 8.12.2026)**

- Repo aus ThixGate ableiten: Gerüst, MatDesktop-Kopie, Setup/Updates/Tray, CI (Windows + macOS, nur
  `workflow_dispatch` + Tags), Branding (Logo in Akzentfarbe).
- `ThixDesk.Core`: `DeskServerAccount`, `DeskClient` (Info, Anmeldung mit PKCE – Code aus ThixGate übernehmen,
  Sessions, Invites, Screen-Socket), Tresor.
- UI: Startseite (rechte Spalte), Einstellungen → Server, Betrachter-Tab (ThixGates Sitzungsansicht für `tiles`),
  Warte-/Abgelehnt-Zustände.
- **Tests:** Core gegen einen Fake-Server (wie `MatgateTests` in ThixGate); UiTests headless hell/dunkel.
- **Fertig wenn:** Gegen ein lokales Matgate + `matgate-agent` im Desk-Modus: ID eingeben → Nachfrage am Host → Bild,
  Maus, Tastatur gehen.

Umgesetzt im Repo [Real-TTX/ThixDesk](https://github.com/Real-TTX/ThixDesk) (Branch `feature/viewer`, PR gegen `dev`, nicht gemergt); Matgate als Submodul
`external/Matgate` auf main ab `49a96e0`.

- **Gerüst aus ThixGate abgeleitet:** `ThixDesk.slnx`, `src/ThixDesk.Core`, `src/ThixDesk` (Avalonia, MatDesktop-Kopie), Setup/Updates/Autostart/Tray/SelfTest/Snapshot,
  `tests/ThixDesk.Tests` und `tests/ThixDesk.UiTests`, macOS-Paket, Branding in `#9333EA`. **CI nur per `workflow_dispatch` und Tag `v*`** (Windows + macOS), nicht bei jedem Push.
  Weggelassen: alles Remote-Manager-Spezifische (Bibliothek, RDP/VNC/SSH, Dateien, Datenbanken, ThixCloud-Vertrag).
- **`ThixDesk.Core`:** `DeskServers` (Konten, eines Standard; erkannt über `/app/api/desk/info`, ohne `api >= 1` abgelehnt; Anmeldung im Browser mit PKCE und `client_id=thixdesk`;
  Token im Tresor), `DeskClient` (Sitzungen, Einladungen), `DeskScreen` (`IScreenBackend` von Mat.Remote für `/app/api/desk/{id}/screen?picture=tiles` mit dem Handshake
  `desk.hello/auth/password/accepted/denied` und `ScreenTiles.Unpack`). Die Typen kommen aus `Mat.Remote.Contracts/Desk`, die Bildschirm-Schnittstellen aus `Mat.Remote`.
- **UI:** Startseite (rechts „Anderen PC steuern“: Server, Desk-ID, wartende Sitzungen, „QuickDesk erstellen“ → Einladung mit Code und Links; links „Diesen PC freigeben“ als Platzhalter),
  Einstellungen › Server, Betrachter-Tab (Bild, Maus, Tastatur mit Scancodes, Strg+Alt+Entf, Vollbild-Leiste, Statusleiste; „Warte auf Bestätigung am anderen PC …“, „Abgelehnt“).
- **Tests:** Core gegen Fake-Server (32), UiTests headless hell/dunkel mit einer ganzen Sitzung gegen den Fake (16), `ThixDesk.exe --self-test` des getrimmten Windows-Pakets.
  **Ende zu Ende** (opt-in `DeskEndToEndTests`): Matgate nativ (`dotnet Matgate.dll`, kein Docker) + `matgate-agent desk --server http://127.0.0.1:18300` im Testmodus
  (`MATGATE_AGENT_SCREEN_TEST=1`): Anmeldung über Matgates Seiten, wartender Host in der Liste, falsches Kennwort → der Host fragt nochmal, richtiges Kennwort → Nachfrage am Host →
  Bild, Maus, Taste; ein zweiter Host sagt nein → „Abgelehnt“. Auch einmal gegen die echte Bildschirmaufnahme des Agents (DXGI): das Bild kam an.
- **Gefunden:** der Agent liest die Flags der Eingabe (`d`, `e`) als JSON-Boolean (wie Matgates Seite) und **beendet sich mit einer unbehandelten Ausnahme**, wenn eine Zahl kommt
  (`AgentFrame.Bool` in `ScreenSession.Input`). ThixDesk schickt Booleans. Der Agent sollte kaputte Eingaben verwerfen statt zu sterben (eigener kleiner Schritt in Matgate).
- **Nicht geprüft:** macOS (nur der macOS-Job der CI), die CI selbst (noch nicht gestartet), die Wirkung von Maus und Taste auf einem echten Windows-Desktop (nur: der Host nimmt sie an).
  Die Links der Einladung (`/desk/quick/{code}/{os}`) laufen ins Leere, bis Schritt 6 die Datei ausliefert. `ThixDesk.exe` ist 61 MB, weil Mat.Remote seine SQL-/SSH-/SMB-Pakete mitbringt –
  ein schlankeres Projekt nur für Verträge und Bildschirm-Schnittstellen wäre ein eigener Schritt (Mat.Remote ist in ThixDesk nur für `IScreenBackend`/`IScreenHost` referenziert).

### Schritt 6 – QuickDesk (braucht 4; 5 für den Ende-zu-Ende-Test) – **umgesetzt, offen: Signatur und Veröffentlichung (Matgate 0.67.0, QuickDesk 0.1, 8.12.2026)**

**Offen, bevor QuickDesk an echte Kunden geht** (die Schritte 7 ff. können darauf aufbauen, der Schritt ist aber erst mit diesen Punkten fertig):

1. **Signatur.** Der Plan will eine signierte Datei: Windows mit Authenticode, macOS mit Developer ID + Notarisierung, `spctl -a -vv` muss bestehen. Es gibt noch kein Zertifikat: `QuickDesk.exe` ist **unsigniert**, die `.app`
   nur **ad hoc** signiert, `spctl` sagt „rejected“ (die CI wertet das nicht als Fehler). Folgen: SmartScreen und Gatekeeper warnen den Kunden – ein aus dem Browser geladenes, nicht notarisiertes `.app` öffnet ein Laie auf dem Mac
   kaum – **und jeder kann die veröffentlichte Datei patchen (etwa die Nachfrage entfernen) und als `QuickDesk_<code>.exe` weitergeben**, ohne dass Kunde oder SmartScreen es von der echten unterscheiden. Zu tun: Zertifikate
   beschaffen, `signtool` in `desktop.yml`, `QUICKDESK_SIGN_IDENTITY` + `notarytool`/`stapler` im Mac-Skript, `spctl` hart prüfen. Bis dahin ist das ein **bekanntes Risiko**, kein erledigter Punkt.
2. **Veröffentlichung.** Das ThixDesk-Repo ist privat, ein Server kann `quickdesk-latest` dort nicht laden. Matgates Standardquelle ist deshalb die **öffentliche** Release `quickdesk-latest` in `Real-TTX/Matgate` (wie `agent-latest`);
   `desktop.yml` legt sie dort ab, **sobald das Secret `MATGATE_RELEASES_TOKEN`** (fein abgestuftes Token, nur „Contents: read and write“ auf `Real-TTX/Matgate`) im ThixDesk-Repo gesetzt ist – sonst warnt der Schritt nur.
   Die Release entsteht erst bei einem Lauf aus `main` (oder einem Tag `v*`). Danach vor dem Livegang prüfen: `GET /desk/quick/<Einladung>/windows` und `/macos` auf dem Live-Server. Alternativ `MATGATE_QUICKDESK_URL` auf eine andere Quelle
   setzen oder das ThixDesk-Repo öffentlich machen (dann die Standardquelle zurück auf dessen Release).

- Projekt `src/QuickDesk`: ein Fenster (Logo/Name des Supports, Server-Host groß, ID, Kennwort, Status), Nachfrage-Dialog,
  roter Rahmen + Leiste während der Sitzung, Beenden = Programm zu. Keine Installation, keine Registry, kein Autostart.
- `QuickDeskName.TryParse` in `ThixDesk.Core` (siehe oben) – **mit Tests** für: normal, ` (1)`, `-1`, ` - Kopie`,
  Kleinschreibung, kaputtes base64, http fremder Host (abgelehnt), zu lang, fehlender Code.
- Windows: Single-File, self-contained, signiert, möglichst klein (Trimming prüfen). Als Benutzer, **ohne** Admin-Abfrage
  (Bildschirm des angemeldeten Benutzers; UAC-Fenster bleiben schwarz – im Fenster erwähnen).
- macOS: `.app`, signiert + notarisiert; Freigaben Bildschirmaufnahme/Bedienungshilfen beim ersten Start erklären.
  CI-Schritt: umbenennen → `codesign --verify --deep --strict` → `spctl -a -vv` → muss bestehen.
- Matgate: `GET /desk/quick/{invite}/{os}` liefert die Datei umbenannt (Quelle: Release `quickdesk-latest` wie
  `agent-latest`, im Volume zwischengespeichert). Seite „QuickDesk erstellen“ in Matgate (Fernwartung).
- **Fertig wenn:** Link aus ThixDesk erzeugt → Datei auf zweitem PC starten → erscheint in „Wartende Sitzungen“ →
  Verbinden ohne ID-Eingabe → Nachfrage → Bild.

Umgesetzt (Matgate-Branch `feature/quickdesk`, ThixDesk-Branch `feature/quickdesk`, je ein PR; nicht gemergt).

- **`QuickDeskName`** (`ThixDesk.Core/Business`, ohne Abhängigkeiten, **in QuickDesk hineingelinkt** – der Rest von ThixDesk.Core brächte Mat.Remote mit seinen SQL-/SSH-Paketen mit): `TryEncode`
  (Beispiel des Plans als Testvektor), `TryParse` nach den Schritten des Plans – Endung weg, Download-Zusätze weg (` (1)`, `(1)`, `-1`, ` - Kopie`, ` - Copy`; **erst der Name, wie er steht**, dann
  die Zusätze, weil `-1` auch das Ende eines Codes sein kann), Teil nach dem ersten `QuickDesk_` (Groß/klein egal), base64url-JSON, `v == 1`, nur https (http nur für localhost/127.0.0.1/::1, keine
  Zugangsdaten in der Adresse), Länge < 200, Einladung bereinigt (Buchstaben/Ziffern, höchstens 16), Name der Unterstützung höchstens 60 Zeichen; auf dem Mac `AppFolderName` (drei Ebenen hoch aus `Contents/MacOS/`).
  Dieselbe Regel auf Server-Seite: `Services/QuickDeskFiles` in Matgate (schreibt den Namen, prüft dieselben Grenzen; beide Seiten haben den Plan-Vektor im Test).
- **`src/QuickDesk`** (ThixDesk): ein Fenster (die Adresse des Servers groß, darunter klein „nennt sich …“ – ein Name im Dateinamen oder von einem fremden Server kann jeder machen –, ID, Kennwort, Status; Hinweise: Einladung, „Fenster mit Administratorrechten
  bleiben schwarz“, auf dem Mac die Freigaben „Bildschirmaufnahme“ und „Bedienungshilfen“), die **Nachfrage immer** (`AccessDialog`: immer oben, Standard ist „Ablehnen“, schließt sich selbst, wenn der Betrachter
  geht), **roter Rahmen + Leiste „Name sieht Ihren Bildschirm – Beenden“** (`SessionOverlay`: vier dünne Fenster je Bildschirm und die Leiste – nichts davon muss „durchklickbar“ sein), „Beenden“ und Schließen
  beenden das ganze Programm; ohne Code im Namen fragt es nach „Adresse Ihres Supports“ und merkt sie sich nicht. Keine Installation, keine Registry, kein Autostart, kein Dienst, `asInvoker`.
  Der Host ist `DeskHost` aus `Mat.Agent` (Submodul, nichts davon ist neu geschrieben); `QuickDeskHost` macht daraus den Zustand für das Fenster (Verbinde / Bereit / Frage / Beobachtet / Neu verbinden / Abgewiesen
  mit den Worten des Servers für `quickdesk_off`, `invite_required`, `invite_unknown`). Zum Ausprobieren: `QuickDesk.exe --server <url> [--invite K7Q2] [--name Support]`.
- **Pakete (CI `desktop.yml`):** Windows `QuickDesk.exe` (win-x64, eine Datei, self-contained, getrimmt, etwa 50 MB – davon macht WinForms für die Zwischenablage von `Mat.Agent` den größten Teil), geprüft mit
  `--self-test` **wie sie kommt und umbenannt mit „ (1)“** (liest sie ihren Namen?); macOS `QuickDesk-macOS-<arm64|x64>.zip` (`scripts/package-quickdesk-macos.sh`, `QuickDesk.app` mit `ditto --keepParent`),
  danach der **Test des Plans**: Ordner in `QuickDesk_<code>.app` umbenennen → `codesign --verify --deep --strict` → `spctl -a -vv` → das umbenannte Programm starten (sein Selbsttest liest den Namen des Ordners).
  **Signatur:** ad hoc (wie der Agent) – für Authenticode (Windows) und Developer ID + Notarisierung (Mac) gibt es noch kein Zertifikat; `QUICKDESK_SIGN_IDENTITY` nimmt eine Developer-ID, dann verlangt der Test auch
  ein „akzeptiert“ von `spctl`. Mit ad hoc sagt `spctl` „rejected“ – das wird gezeigt, nicht als Fehler gewertet. Veröffentlicht wird vom Hauptzweig (Release-Kanal) in die rollende Pre-Release **`quickdesk-latest`** des
  ThixDesk-Repos: `QuickDesk.exe`, die zwei Mac-Zips und `quickdesk.json` (`version`, je System `file`/`sha256`/`size`; Schlüssel `windows`, `macos-arm64`, `macos-x64`).
- **Matgate 0.67.0:** `GET /desk/quick/{Einladung}/{windows|macos|macos-x64}` (anonym – wer den Code hat; unbekannte/abgelaufene Einladung 404, QuickDesk aus 403, Release nicht lesbar oder Datei passt nicht zum
  Manifest 503, Adresse zu lang oder nicht https 400, **zu viele Anfragen von einer Adresse 429**) liefert die Datei **umbenannt** mit `Content-Disposition: attachment; filename="QuickDesk_<code>.exe"` (Mac: das Zip
  **auf den Bytes** umbenannt und beim Senden geschrieben – `QuickDeskFiles`/`ZipFolderRename`: `QuickDesk.app/` und die AppleDouble-Kopien unter `__MACOSX/` heißen jetzt `QuickDesk_<code>.app` in lokalem Kopf und
  Zentralverzeichnis, die gepackten Daten, Unix-Rechte, „Version made by“, Daten werden unverändert kopiert, nichts wird ausgepackt oder neu gepackt und nichts im Speicher gehalten – das Programm bleibt ausführbar, auch wenn
  Matgate unter Windows läuft). **Ratenbremse:** zehn Anfragen je Minute und Adresse (`DeskDownloadLimiter`), **jede zählt, auch mit gutem Code, und zwar vor der Prüfung der Einladung** – sonst könnte einer die Einladungen
  (vier Zeichen, 31^4) erraten und sich als deren Host anmelden, um beim Supporter als „der Kunde“ in den Wartenden Sitzungen zu erscheinen. Quelle `MATGATE_QUICKDESK_URL` (Adresse oder Ordner; Standard die öffentliche
  Release `quickdesk-latest` von `Real-TTX/Matgate`; die Release gibt es seit dem 8.12.2026), Manifest 30 Minuten geglaubt (`MATGATE_QUICKDESK_CACHE_SECONDS`), Datei einmal beim Ablegen (und einmal nach einem Start) gegen `sha256` und Größe
  geprüft, im Datenordner `quickdesk/` abgelegt und von dort gesendet. Die Adresse im Namen ist
  `MAT_PUBLIC_URL`, sonst die der Anfrage; `POST /app/api/desk/invites` und die Seite lehnen eine Adresse ab, aus der kein Dateiname unter 200 Zeichen wird (`400 address_too_long`) oder die kein https ist (`400 address_not_https`; vorher fälschlich ebenfalls `address_too_long` – ThixDesk nennt beide jetzt in Worten). `downloads` der Einladung nennt jetzt
  auch **`macos-x64`** (`macos` ist Apple Silicon). Die Seite **„QuickDesk erstellen“** (`/desk/quick`, Verwaltung → Fernwartung verlinkt sie): Notiz, Einladung, Herunterladen und Link kopieren je System, die eigenen Einladungen.
- **ThixDesk:** „QuickDesk erstellen“ zeigt je System **Herunterladen** (in den Ordner Downloads, unter dem Namen des Servers, ohne Token; `DeskClient.DownloadQuickDeskAsync`) und **Kopieren**; Wartende Sitzungen mit
  „Verbinden“ ohne ID gab es seit Schritt 5.
- **Tests:** `ThixDesk.Tests` `QuickDeskNameTests` (31: normal, ` (1)`, `-1`, ` - Kopie`, Klein, kaputtes base64/JSON, http fremd, zu lang, fehlender Code, Mac-Ordner, Plan-Vektor) und der Download gegen den Fake;
  `QuickDesk.Tests` (25: der Host gegen einen Fake-Server mit dem Handshake – Frage, Ja, Nein, Einladung ohne Kennwort aber mit Frage, falsches Kennwort erreicht die Person nicht, Abweisungen in Worten –, die Fenster
  hell/dunkel, die Frage, Rahmen und Leiste, „Beenden“); `Matgate Desk.Tests` `QuickDeskFilesTests` (Namen, Windows als es ist, Mac-Zip mit Unix-Rechten, nicht passende Datei, die Wege auf einem echten Listener);
  **Ende zu Ende** (opt-in, `DeskEndToEndTests.QuickDesk.cs`, Windows): Matgate nativ mit `MATGATE_QUICKDESK_URL` auf einen Ordner mit dem veröffentlichten `QuickDesk.exe` → ThixDesk erzeugt die Einladung, lädt die Datei
  (Name wird gelesen), startet sie (Testbild `MATGATE_AGENT_SCREEN_TEST=1`), sie erscheint in den Wartenden Sitzungen, Verbinden ohne ID und ohne Kennwort, „Ablehnen“ → „Abgelehnt“, „Zulassen“ → Bild; Rahmen und Leiste
  (sechs Fenster) während der Sitzung, danach eines.
- **Nachgebessert nach der Prüfung (8.12.2026):** Ratenbremse und Streaming des Downloads (Matgate, s. o.); in QuickDesk steht **die Adresse des Servers groß** (Host und Port, bei fremden Schriften als Punycode, ohne Pfad) und der
  Name, den Server oder Dateiname sich geben, **klein darunter** als „nennt sich …“ (bereinigt: 60 Zeichen, keine Steuer- und Formatzeichen wie U+202E, keine Zeilenumbrüche; ebenso in der Nachfrage); `QuickDeskName` liest die
  Länge nach dem Plan (< 200 mit Endung, ohne Download-Zusatz) und auch den Zusatz „ 2“ des Macs (`QuickDesk_<code> 2.app`); die Leiste und der rote Rahmen lassen sich nicht schließen (Alt+F4) und werden neu gebaut, wenn eins fehlt;
  eine getippte Adresse wird vorher bei `/app/api/desk/info` geprüft, „Andere Adresse“ geht zurück; die entpackten Bibliotheken unter `%TEMP%\.net\<Name>` werden nach dem Ende (und die früherer Läufe beim nächsten Start)
  entfernt; der Ende-zu-Ende-Test beendet über „Beenden“ in der Leiste statt mit Kill.
- **Nicht geprüft:** macOS (nur der macOS-Job der CI: Bau, `codesign`, `spctl`, Start des umbenannten Programms; das von Matgate umbenannte Zip wurde auf keinem Mac entpackt – der Test entpackt es dort, wo ein `unzip` ist
  (Linux-CI), und prüft die Unix-Rechte) – auch die Freigaben „Bildschirmaufnahme“/„Bedienungshilfen“ und der Rahmen auf dem Mac; die echte Bildschirmaufnahme von QuickDesk (diese Sitzung hat keinen Bildschirm: Ende zu Ende
  mit Testbild); SmartScreen/Gatekeeper (keine Signatur, s. „Offen“); das Herunterladen von GitHub über https auf einem echten Server (die Release `quickdesk-latest` gibt es, sie wurde nur nicht gegen MatDesk geladen).

### Schritt 7 – `Mat.Desk.Server` herauslösen (Matgate, braucht 3, 6) – **erledigt (Matgate 0.67.1, 8.12.2026)**

- Bibliothek mit `DeskRegistry`, Einladungen, Attach-Verwaltung, Weiterleitung, App-Geräte-Token, Protokoll-Schnittstelle
  (`IDeskAudit`), Speicher-Schnittstelle (`IDeskStore`). Matgate implementiert die Schnittstellen mit seinem JSON-Store.
- Gespeicherte Daten von Matgate bleiben unverändert lesbar.
- **Fertig wenn:** alle Matgate-Tests grün, ThixDesk gegen Matgate unverändert.

Umgesetzt als reiner Umbau, ohne Verhaltensänderung (Branch `feature/desk-server`): dieselben Endpunkte an denselben Adressen, dieselben Dateien im selben Format,
dieselben Meldungen, Zahlen und Ratenbremsen. Nur die Version (0.67.1) ist neu.

- **`Mat.Desk.Server/`** (neues Projekt neben `Mat.Remote.Contracts`, net10.0 mit dem ASP.NET-Framework, verweist nur auf die Verträge; in `Matgate.slnx`, im Dockerfile):
  - **Namespace `Mat.Desk.Server`:** `DeskRegistry` (+ `QuickHost`: ID-Vergabe, Ablauf nach 2 min, Einladungen, feste IDs der Geräte, wer was sieht, ein Betrachter je Host),
    `DeskService` (Betrachter-Anmeldung, Listen, Auflösen einer ID, Einladung anlegen, `Info`), `DeskRelay` (die beiden Sockets, Handshake), `AppDeviceStore` + `AppDevice`
    (App-Geräte-Token `mgd_…`, PKCE, Einmal-Codes), `QuickDeskFiles` + `ZipFolderRename` (die QuickDesk-Datei, umbenannt), `DeskQuickLimiter` + `DeskDownloadLimiter` (Ratenbremsen),
    `DeskSettingsStore`, die Modelle `DeskInvite`, `DeskSettings`, `DeskLogEntry`.
  - **Namespace `Matgate.Agent` bleibt** für die Leitung zu den Agenten, weil `AgentWire.cs` auch in den Agenten hineinkompiliert wird (`agent/Mat.Agent` verlinkt jetzt
    `Mat.Desk.Server/Wire/AgentWire.cs`) und Matgates übriger Agent-Code (Dateien, Terminals, Tunnel) die Typen so nennt: `AgentWire`, `AgentFrame`, `AgentLink` (die Attach-Verwaltung: eine
    Verbindung, die der Host selbst aufgemacht hat; `ConnectAsync` nimmt jetzt Host, Port, Token statt Matgates `ServerEndpoint`), `AgentHello`, die Listener, `ScreenOps`.
    `AgentClientPool` (Verbindungen je Matgate-Verbindung) bleibt in Matgate.
  - **Die drei Schnittstellen, die der Host (Matgate, später MatDesk) beantwortet:** `IDeskStore` (Einladungen, feste IDs der Geräte, Einstellungen, App-Geräte – lesen beim Start, schreiben als Ganzes),
    `IDeskAudit` (`Record`, `Recent` – das Protokoll; wie viele es behält, entscheidet der Host), `IDeskDirectory` (Personen nach ID, die installierten Geräte, die eine Person sehen/benutzen darf –
    Matgates Benutzer, Rechte und Agent-Verbindungen; `DeskPerson`, `DeskDeviceOffer`, `DeskDeviceAccess`).
  - **`DeskEndpoints`:** `services.AddDeskServer(options => …)` (Dienste; `DeskServerOptions`: `Kind`, `DefaultName`, `Version`, `ClientAddress`, `PublicAddress`, `QuickDeskFeed`/`QuickDeskCacheFolder`/`QuickDeskCacheSeconds`/`QuickDeskNeedsHttpsMessage`, `AttachAgent` für das Token eines
    installierten Agenten an `/api/desk/attach`), `app.MapDeskApi()` (info, quick, attach, sessions, invites, screen, Download der QuickDesk-Datei) und `app.MapDeskAppSignIn(ratenbremse)` (`POST /app/api/token`
    und `/app/api/logout` im Format von `AppTokenResponse` in `Mat.Remote.Contracts`; die Ratenbremse gegen Code-Raten hängt der Host ein, Matgate `"login"`). Nicht darin: die Seite „QuickDesk erstellen“,
    das Einstellungsformular und die Zustimmungsseite der App-Anmeldung (`/app/authorize`, sie gibt den Einmal-Code mit `AppDeviceStore.CreateCode` aus) – das sind Sache des Hosts (er hat Anmeldung, Aussehen und Sprache).
- **Matgate:** `Services/DeskJsonStore` (`IDeskStore` + `IDeskAudit`: `desk-invites.json`, `desk-devices.json`, `desk-settings.json`, `desk-log.json` – die letzten 500 –, `app-devices.json`, dasselbe Format und dieselben
  Regeln wie vorher: eine kaputte Desk-Datei ist leer, eine kaputte `app-devices.json` ein Fehler), `Services/MatgateDesk` (`AddMatgateDesk`, die Liste der zugelassenen Apps `AppClients.Allowed`,
  `MatgateDeskDirectory`), `Web/EndpointMapping.Desk.cs` ruft `MapDeskApi()` und hat nur noch Einstellungsformular und Seite.
- **Quelle der QuickDesk-Datei:** in `DeskServerOptions` (`QuickDeskFeed`, `QuickDeskCacheFolder`, `QuickDeskCacheSeconds`, `QuickDeskNeedsHttpsMessage`); Matgate füllt sie in `AddMatgateDesk` aus `MATGATE_QUICKDESK_URL`, `MATGATE_QUICKDESK_CACHE_SECONDS` und `MATGATE_DATA_DIR` (heißen unverändert so, Verhalten gleich); MatDesk setzt sie selbst. Die Leitung (`IDeskStore`) bekommt bei jedem Speichern eine Momentaufnahme der Sammlung (die Einträge darin gehören der Bibliothek, siehe Kommentar an `IDeskStore`).
- **Tests:** `Desk.Tests` (66: die alten 57 mit angepasstem Aufbau, dazu 9 für die Daten im alten Format – `OldFormat/*.json` wurden von der Version vor dem Umbau geschrieben und werden gelesen, unverändert
  zurückgeschrieben und weitergeführt), neu `DeskServer.Tests` (13: die Bibliothek allein, ohne Matgate, mit Speicher und Personen im Arbeitsspeicher und `MapDeskApi`/`MapDeskAppSignIn` auf einem echten Listener – so wird MatDesk sie benutzen; dazu die Anmeldung der Apps, der Handshake Betrachter zu QuickDesk-Host mit Protokolleintrag und ein installiertes Gerät über `IDeskDirectory` und `AttachAgent`),
  `DeskHost.Tests` (49) und `Access.Tests` (94) unverändert grün.
- **Ende zu Ende** (Matgate nativ aus diesem Zweig, `matgate-agent desk` im Testmodus als Host, ThixDesk und ThixGate unverändert auf `origin/dev`): ThixDesk (Anmeldung, wartender Host, falsches Kennwort,
  Nachfrage, Bild, Maus/Taste, ein zweiter Host sagt nein) und **QuickDesk** (das veröffentlichte `QuickDesk.exe` vom Server umbenannt geladen, gestartet, in „Wartende Sitzungen“, Ablehnen, Zulassen, Bild)
  und ThixGate („Desk“-Verbindung) bestanden; die Anmeldung von ThixGate als `thixgate` ebenfalls (die Bibliothek und die Sitzungen dort brauchen das Testdesktop-Gerüst mit Docker und sind nicht gelaufen).
- **Nicht geprüft:** der Docker-Build (kein Docker auf diesem Rechner; das Dockerfile kopiert das neue Projekt), die Seiten im Browser (nur gebaut), macOS, `tests/agent-linux.js`; `KeyBar.Tests` baut nicht (es verlinkt
  `MatgateUser.cs` ohne `Matgate.Services`; weder die Datei noch das Testprojekt noch `AccessResolver.cs` sind in diesem Zweig geändert).

### Schritt 8 – MatDesk (braucht 7) – **umgesetzt, offen: Betrieb auf desk.thixapps.de (MatDesk 0.1, 8.12.2026)**

- Repo `MatDesk`, Submodul `external/Matgate`; ASP.NET, drei Schichten (Models / Business / Frontend, kein Speicherzugriff
  im Frontend), MatUi, MatIdentity (OIDC), Plattform-API v2, `kind: "matdesk"`.
- Seiten: Sitzungen, Einladungen/QuickDesk, Geräte, Protokoll, Benutzer, Einstellungen; Betrachter im Browser =
  Matgates `AgentScreenPage` (als eingebettete Ressource aus dem Submodul).
- Docker-Image `ghcr.io/real-ttx/matdesk` auf Port **7093**, Compose-Datei, MatDock-Katalog, Store-Eintrag, Zeile in MatDesign `docs/APPS.md`.
- Hosting zum Testen: Stack auf ve-docker-2 (`~/.matdock/stacks/matdesk`), Route über Matcad per SSH + REST-API,
  z. B. `desk.rltx.de`.
- **Fertig wenn:** ThixDesk mit Konto auf `desk.rltx.de` + QuickDesk von dort funktionieren wie gegen Matgate.

Umgesetzt im Repo [Real-TTX/MatDesk](https://github.com/Real-TTX/MatDesk) (Branch `feature/app`, PR gegen `dev`, nicht gemergt; Submodul `external/Matgate` auf 13bd5c5, **ohne Änderung an Matgate**).
MatDesk ist als **öffentlicher Server** (`https://desk.thixapps.de`, jeder Supporter legt ein Konto an) gebaut, nicht nur als Test.

- **Gerüst:** ASP.NET Razor Pages, PostgreSQL (EF Core, Migration `Initial`), drei Schichten, MatUi 0.15.0, MatPlatform 2.5.0 (`/api` health/state/configure/actions, MatIdentity und MatSMTP optional), Port 7093 (pgAdmin 7094, lokaler Postgres 7095),
  `kind: "matdesk"`, Image `ghcr.io/real-ttx/matdesk` (Build bei Push auf `main` und `dev`), Compose-Dateien, Akzent `#9333EA`.
- **Desk-Kern:** `Mat.Desk.Server` aus dem Submodul; MatDesk beantwortet `IDeskStore` und `IDeskAudit` (`DeskStore`: Einladungen, feste IDs der Geräte, QuickDesk-Einstellung, Apps-Geräte als Hash, Protokoll mit beiden Adressen) und `IDeskDirectory` (Personen nach `User.Token`, Geräte nach Zuweisung) mit PostgreSQL.
- **Seiten:** Sitzungen, Einladungen (Download je System, Kopieren), Geräte (Administrator legt an, Token einmal, Zuweisung), Protokoll, Benutzer, Einstellungen, Konto (Passwort, Apps, Daten/DSGVO, „Passwort vergessen“ per Mail), Einrichtung, Anmeldung von ThixDesk (`/app/authorize`).
  **Betrachter im Browser:** Matgates `AgentScreenPage.cs` wird als Quelle aus dem Submodul eingebunden (kein Kopieren), `/viewer/{id}`; davor ein kleines Skript (`handshake.js`) macht, was der Desk-Host zuerst will (`desk.hello`, Kennwort, Warten auf die Zustimmung); Matgates Seite bleibt, wie sie ist (H.264 im Browser).
- **Öffentlicher Betrieb** – was die Bibliothek nicht hat, weil sie für Matgate gebaut ist, wo jeder Angemeldete einer ID trauen darf, und von MatDesk **davorgesetzt** wird (`DeskGate`, `DeskGuard`):
  - **Mandantentrennung:** Hosts einer Einladung nur für deren Besitzer und Administratoren; ein Host ohne Einladung nur bei QuickDesk „An“ (der Host prüft Kennwort und fragt; Standard ist „nur mit Einladung“); Geräte nur für den Zugewiesenen; sonst immer 404 ohne Grund.
  - **Grenzen** (einstellbar): gültige Einladungen und offene Sitzungen je Konto (429, Protokollzeile `limit`), Versuche je Minute (Konto 30, Adresse 60); Ratenbremsen auf Anmeldung, Registrierung, Einrichtung, „Passwort vergessen“ (10 POST je Minute) und auf `/api/desk`, `/api/agent`, `/app/api`, `/desk/quick` (120 je Minute).
  - **Konten:** eigene mit Registrierung (Einstellung), PBKDF2, Sperre nach acht Fehlversuchen, MatIdentity optional; **Einrichtungsseite** für das erste Konto (Administrator), **kein Passwort per Variable** (`MATDESK_SETUP_CODE` optional).
  - Protokoll mit IP und Aufbewahrungszeit, Links für Nutzungsbedingungen, Impressum und „Missbrauch melden“ (einstellbar), Anzeigename des Servers.
- **Geräte (Schritt 9.3 vorbereitet):** der Agent mit `MatgateUrl` und dem Token des Geräts verbindet sich über `/api/agent/attach` (auch `/api/desk/attach`); installierte Geräte haben eine feste ID.
- **Tests:** 37 (`tests/MatDesk.Tests`, PostgreSQL), darunter die Regeln des öffentlichen Servers mit Fake-Host auf dem Draht und der echten App-Anmeldung; `tests/e2e/screens.js` (Headless-Shell) fährt Einrichtung, Registrierung, Einladung, Sitzung im Browser mit dem Testbild des Agents,
  Kennwort eines Ad-hoc-Hosts, Ablehnung, ein Gerät, Protokoll und die Anmeldung einer App auf einem lokalen Port durch und macht die Bilder der README.
  **ThixDesk (origin/dev) gegen ein lokales MatDesk** (nativ, PostgreSQL auf ve-docker-2, Agent im Testmodus): Anmeldung, wartender Host, falsches und richtiges Kennwort, Nachfrage, Bild, Eingabe, „Abgelehnt“; und die echte **`QuickDesk.exe`** (Einladung, umbenannter Download, Start, Liste, Ablehnen, Zulassen, Bild).
  Das ThixDesk-Browserstück des Ende-zu-Ende-Tests ist auf Matgates Seiten zugeschnitten (`/login`, `data-app-allow`); für MatDesk (E-Mail-Anmeldung, Anti-Forgery-Token) lag es nur lokal vor und ist nicht in ThixDesk.
- **Gefunden:** die Seite von Matgate schluckt Tastendrücke für den fernen Rechner – das Kennwortfeld der Karte davor musste ihre Ereignisse vor der Seite abfangen; die Einladung lässt sich in der Bibliothek nicht zurücknehmen (sieben Tage); der Code (vier Zeichen) lässt sich raten, die Frage am Rechner und das Kennwort bleiben.
- **Katalog:** Eintrag `matdesk` im MatOS-Store (Real-TTX/MatOS#66, beta, mit erzeugtem `MATDESK_SETUP_CODE` statt Administrator-Passwort); MatDesign `docs/APPS.md` (Real-TTX/MatDesign#14).
- **Offen:** Ausrollen auf `desk.thixapps.de` (Stack, Route über Matcad mit WebSockets, `MAT_PUBLIC_URL`, Einrichtungscode, Paket `ghcr.io/real-ttx/matdesk` ist privat wie das Repository) und die Signatur von QuickDesk (die Release `quickdesk-latest` in Real-TTX/Matgate gibt es seit dem 8.12.2026, mit `QuickDesk.exe`, beiden macOS-Archiven und `quickdesk.json`), macOS, die echte Bildschirmaufnahme, Docker-Build im Container (die CI baut ihn).

### Schritt 9 – Ausbau (einzeln, je nach Bedarf)

1. **H.264** im Betrachter: OpenH264-Decoder in `Mat.Remote/Video`, ThixDesk fragt `picture=h264` wenn verfügbar. – **erledigt (Matgate Mat.Agent 0.4.0, ThixDesk PR [Real-TTX/ThixDesk#6](https://github.com/Real-TTX/ThixDesk/pull/6), 8.12.2026)**: siehe unten "Umgesetzt 9.1".
2. **Zwischenablage** und **Ton** in Desk-Sitzungen (Agent kann es schon; Betrachterseite aus ThixGate). – **erledigt (Matgate 0.68.0 / Mat.Agent 0.3.0, ThixDesk PR [Real-TTX/ThixDesk#5](https://github.com/Real-TTX/ThixDesk/pull/5), 8.12.2026)**: siehe unten "Umgesetzt 9.2 und 9.5".
3. **Unbeaufsichtigter Zugriff** in ThixDesk: installiert den Matgate-Agent als Dienst mit `MatgateUrl`, Gerät wird
   einem Benutzer/einer Gruppe auf dem Server zugeordnet; feste Desk-ID. – **erledigt (Matgate 0.70.0, Agent 0.18.0, Mat.Agent 0.4.1, ThixDesk-PR `feature/share-this-pc`, 8.12.2026)**, zusammen mit „Diesen PC freigeben“ (beaufsichtigt, 9.3a):
   - **Desk-API (Matgate/`Mat.Desk.Server`):** `POST /app/api/desk/devices` (`DeviceRequest`: Name, Os, Version, optional `GroupId`, optional `ReplaceDeskId` = das eigene Gerät mit neuem Token, optional `InstallId` = Hash der Maschinen-Kennung, an der die App ihr eigenes Gerät wiederfindet und nicht das eines anderen PCs gleichen Namens; `GET .../devices` liefert sie mit) legt das Gerät für den angemeldeten Benutzer an
     (`DeviceResponse`: feste Desk-ID, **Token des Agents** – einmal gezeigt –, `assigned` = `user`/`group`); `GET /app/api/desk/devices` (die eigenen, `online`), `DELETE /app/api/desk/devices/{deskId}`, `GET /app/api/desk/groups` (die Gruppen des Benutzers). Nur mit einem ThixDesk-Token.
     Fehler: 409 `too_many_devices` (zehn je Person), 403 `not_allowed` (die Rechte der Matgate-Verbindungsform fehlen: eigenes Gerät braucht „Verbindungen anlegen“, ein Gerät für eine Gruppe „Verbindungen verwalten“, Administratoren beides), 404 `unknown_group` (auch: Benutzer nicht in der Gruppe) / `unknown_device`, 501 `not_supported` (Host-Programm ohne Geräte). `GET /app/api/desk/info` nennt das Feature **`unattended`** – ThixDesk bietet den Schalter nur dafür an.
     Jede Anmeldung/Erneuerung/Entfernung kommt ins Desk-Protokoll (`Desk device registered/renewed/removed`). Die Bibliothek fragt den Host über neue Mitglieder von `IDeskDirectory` (`SupportsDevices`, `GroupsOfAsync`, `RegisterDeviceAsync`, `OwnDevicesAsync`, `RemoveDeviceAsync`; Vorgaben = nicht unterstützt).
   - **Zuordnung in Matgate:** das Gerät ist eine **gewöhnliche Agent-Verbindung** (`ServerEndpoint`, Typ Agent, ohne Adresse – der Agent verbindet sich selbst, es ist kein Port offen), Passwort = Token des Agents (derselbe Weg wie `/api/agent/attach`). Für den Benutzer: **ihm gehörend** (`OwnerUserId`) –
     nur er und die Administratoren dürfen sie benutzen (`AccessResolver`); für eine Gruppe: ohne Besitzer, mit einem Eintrag „Gruppe → Verbinden“ (nicht mehr). **Wer es erreicht:** `AccessResolver` zählt bei einem Desk-Gerät (`DeskRegisteredById` gesetzt) nur den Besitzer, die Administratoren und Einträge, die genau auf diese Verbindung zeigen – **nicht** das Recht „Server verwalten“ und **nicht** Einträge auf dem Ordner oder auf „alle Verbindungen“; auch das Löschen im Browser bleibt dem Besitzer/Administratoren. Wird ein Gerät mit `ReplaceDeskId` neu angemeldet, gilt die neue Wahl (Besitzer und Gruppeneintrag werden neu gesetzt). `DeskRegisteredById` merkt, wer sie angelegt hat (nur der darf sie über die Desk-API entfernen). Sichtbar in `/app/api/desk/sessions` (`kind: device`) für genau die, die sie benutzen dürfen,
     solange der Agent verbunden ist; wer die ID kennt und kein Recht hat, bekommt 404. Für Geräte antwortet der Server selbst `desk.accepted` (Matgates Rechte ersetzen Kennwort und Nachfrage – es sitzt niemand davor).
   - **Agent `setup --desk`** (nur ein App-Aufruf, mit Administratorrechten): nur der Bildschirm (keine Ordner, keine Terminals, kein Tunnel; der Agent **bietet** über die Verbindung auch nur das Bildschirm-Plugin an – kein Update-Plugin, kein Logo, keine Last-Abfrage –, damit der Server keinen Code als LocalSystem/root einspielen kann), Dienst/LaunchDaemon (Windows `LocalSystem`), `ListenAddress` 127.0.0.1, keine Firewall-Regel, `MatgateUrl` und `Name`, das **Token aus `--token-file`** (die Datei wird gelesen und gelöscht – nie auf die Kommandozeile),
     `DeskManaged: true` in den Einstellungen; ein von Hand eingerichteter Agent wird nicht überschrieben (Exit 4), `uninstall --desk` entfernt nur, was eine App eingerichtet hat (sonst Exit 4). Das Token steht nicht in der Ausgabe. Das Symbol des Agents im Infobereich zeigt „Bildschirm wird angesehen“ (`AgentStatus.Viewed`, `IAgentScreen.IsViewed`).
     `DeskHost.EndSessionAsync` (Mat.Agent 0.2.1): die Person am PC beendet die laufende Sitzung („Beenden“ in der roten Leiste von ThixDesk), der Host bleibt online.
   - **ThixDesk:** `ShareThisPc` (Host wie QuickDesk, Frage vor jedem Zugriff, roter Rahmen + Leiste, nur solange ThixDesk läuft und der Schalter an ist) und `UnattendedAccess` (Gerät beim Server anlegen, Agent aus der Release `agent-latest` laden und gegen Manifest prüfen, mit Administratorrechten einrichten, Zustand merken, beim Ausschalten sauber entfernen) – siehe CLAUDE.md von ThixDesk.
   - **Tests:** `Desk.Tests` (`DeskEndpointTests.Devices`: Anmeldung nur mit ThixDesk-Token, Benutzer/Gruppe, fremde Geräte unsichtbar und nicht entfernbar, Erneuerung mit neuem Token, Limit, Journal, Namen bereinigt), `DeskServer.Tests` (Host ohne Geräte), `DeskHost.Tests` (`EndSessionAsync`); ThixDesk: `UnattendedAccessTests`, `ShareThisPcTests`, `ShareUiTests`; **Ende zu Ende** (opt-in, ThixDesk `DeskEndToEndTests.Unattended`): Matgate nativ, Gerät über die Desk-API, echter Agent mit den Einstellungen des Setups (`run --config`, Testbild) -> online, in der Liste, Sitzung ohne Kennwort und ohne Frage mit Bild, Entfernen.
   - **Nicht geprüft:** die echte Dienst-Installation (Windows-Dienst, macOS LaunchDaemon: braucht Administratorrechte, UAC/Passwortfenster – nur der Ablauf mit einem nachgespielten Prozess und `setup --desk --dry-run`), macOS überhaupt (nur gebaut), der Docker-Build, die Seiten im Browser. **Offen:** der Agent kommt ohne Signatur (Prüfsumme des Manifests derselben Veröffentlichung); ein Matgate-Administrator darf jedes Gerät benutzen (Matgates Rechte; er sieht auch das Token in der Verbindung) – wer das nicht will, richtet kein Gerät auf diesem Server ein; ein Desk-Agent nimmt keine Updates vom Server an, eine neuere Fassung installiert ThixDesk (aus- und wieder einschalten), ein eigener Aktualisieren-Weg mit Signaturprüfung ist offen.
4. **ThixGate**: Verbindungstyp „Desk“ (Desk-ID @ Konto) mit demselben Betrachter. – **erledigt (ThixGate, PR [Real-TTX/ThixGate#3](https://github.com/Real-TTX/ThixGate/pull/3), 8.12.2026)**: Submodul auf main (Mat.Remote.Contracts), die Sitzung ist der Desk-Modus von `MatgateScreen` (gleiche Leitung und Tiles, `ScreenTiles.Unpack`, plus Handshake `desk.hello/auth/password/accepted/denied`), Anmeldung als `client_id=thixdesk` (die Desk-API nimmt kein anderes Token) über die gemeinsame PKCE-Anmeldung, eigene Seite „Desk“ für die Konten; ohne Zwischenablage, Ton und H.264 (Punkte 1 und 2); ein Desk-Konto gehört dem Computer, die Verbindung trägt deshalb Konto-ID und Server-Adresse und findet über die Adresse das Konto des jeweiligen Computers (Cloud-Sync). **Bewusst offen:** Die Handshake-Zustandsmaschine (`DeskScreen` in ThixDesk, der Desk-Modus von `MatgateScreen` in ThixGate: Phasen, Kennwort-Wiederholung, Ablehnungstexte) ist in beiden Apps eine Kopie; sie gehört als Folgeschritt nach `Mat.Remote(.Contracts)`, damit beide dieselbe Klasse nutzen. **Matgate-Thema:** ThixGate meldet sich als `client_id=thixdesk` an, die Zustimmungsseite fragt deshalb „ThixDesk auf …“ und das Gerät heißt dort ThixDesk – ein eigener Client `thixgate-desk` (oder der Name der anfragenden App) wäre ehrlicher. Ende zu Ende gegen Matgate nativ und echte Agenten im Desk-Modus (Testmodus). Nicht geprüft: macOS (nur CI) und die echte Bildschirmaufnahme des Agenten (in der Sitzung des Testrechners „could not do this“).
5. **Dateien senden** (Agent-Dateiplugin, nur ein Ziel-Ordner „Downloads“, nur während der Sitzung). – **erledigt (zusammen mit 9.2, siehe unten)**.
6. ThixCloud `desk` 1.24.0, ThixLauncher-Katalog (`docs/catalog.json`), Store-Seite, Website-Tab.
7. Direkte Verbindung im selben Netz (LAN), wenn Host und Betrachter sich sehen – später.

**Umgesetzt 9.2 und 9.5** (Matgate-Branch `feature/desk-clipboard-files`, ThixDesk-Branch `feature/clipboard-files`, je ein PR; nicht gemergt; das ThixDesk-Submodul steht auf dem Matgate-Branch und ist nach dem Matgate-Merge auf den main-Commit umzustellen).

- **Wer entscheidet:** der **Host**. `DeskGate` (vor dem Bildschirm, `Mat.Agent/Desk`) hält, was eine angenommene Sitzung außer Bild und Eingabe darf, nach `DeskPolicy` (Zwischenablage, Ton, Dateien – standardmäßig an, der Mensch am PC schaltet jedes einzeln ab, **auch während der Sitzung**; was aus ist, hört sofort auf, was der Betrachter auch schickt). Der Betrachter erfährt es mit `screen.desk.features` (`DeskSessionFeatures`: `clipboard`, `files`, `audio`, `maxFileBytes`, `maxFiles`) beim Öffnen und bei jeder Änderung; ein Betrachter, der das nie bekommt (älterer Host), zeigt keine Schalter. Der **Server** reicht die Ereignisse nur durch (sie sind `screen.*`, und `ScreenOps` ließ Zwischenablage und Ton schon zu – **am Server ist nichts geändert** außer der Meldung): `GET /app/api/desk/info` nennt jetzt `features: ["screen","clipboard","audio","files"]` (`DeskApi.Features`); ThixDesk nimmt weg, was der Server nicht nennt.
- **Zwischenablage:** Text und Bilder (PNG) in beide Richtungen (`screen.clip.set`, `screen.clip`, Bild als `screen.clip.begin/chunk/end` mit `kind: image`); **Dateien** der Zwischenablage des Hosts gehen nicht zum Betrachter (die Desk-Leitung kann sie nicht lesen), und der Betrachter kann keine Dateien auf die Zwischenablage legen (das wären Dateien in einem Ordner des Agents, den niemand wollte).
- **Ton:** `screen.audio {on, codec}` – ThixDesk fragt `pcm` (48 kHz, Stereo, 16 Bit), kein Opus-Decoder nötig; aus wird sofort durchgereicht, an nur mit Erlaubnis.
- **Dateien (`DeskFiles`):** der Betrachter schickt `screen.clip.begin { id, to: "downloads", files: [{ name, size }] }`, `screen.clip.chunk { id, index, offset }` + Bytes, `screen.clip.end { id }` (die Upload-Ereignisse der Zwischenablage werden wiederverwendet, damit `ScreenOps` und der Server unberührt bleiben; ein nur zusehender Betrachter darf sie dort ohnehin nicht senden). Sie landen **nur im Downloads-Ordner des Hosts** (Windows: `FOLDERID_Downloads`, sonst `~/Downloads`; im Testmodus `MATGATE_AGENT_SCREEN_TEST=1` ein Temp-Ordner), **nur während einer angenommenen Sitzung**; vom Betrachter kommt nur ein Dateiname (kein Pfad, kein Laufwerk, keine reservierten Namen, keine Umkehr-Zeichen), eine vorhandene Datei wird nie ersetzt (`Name (2).ext`), höchstens 100 Dateien und 2 GB je Datei, **alles oder nichts** (versteckte `*.matgate-part`, am Ende umbenannt, bei Sitzungsende, Abschalten oder Abbruch gelöscht), Windows setzt die Internet-Zone (`Zone.Identifier`, wie ein Browser-Download). Der Host antwortet `screen.file.done` (Namen, wie gespeichert) oder `screen.file.failed` (`DeskFileRefusals`).
- **Nicht unbemerkt:** `DeskHost.Notice` (`DeskNotice`: Zwischenablage von/zum Betrachter, Datei kommt, Datei gespeichert mit Pfad, abgewiesen, Ton an/aus – nie mit dem Inhalt) – **QuickDesk** zeigt jede Nutzung als Zeile in der roten Leiste und in einer Liste im Fenster, hat die drei Schalter im Fenster und in der Leiste; die Konsole (`matgate-agent desk`) schreibt sie auch.
- **ThixDesk:** Knopf „Austausch“ in der Leiste (und im Vollbild) mit drei Schaltern **je Sitzung**, „Datei senden …“, Ziehen aufs Bild, Leiste mit Fortschritt und „Abbrechen“; **Standardwerte** in Einstellungen › Sitzungen (Zwischenablage an, Ton aus, Dateien an). Ein Schalter, den der Host nicht erlaubt, ist aus und sagt warum.
- **Tests:** `tests/unit/DeskHost.Tests` `DeskGateFilesTests` (33: Features, Dateien in den Ordner, Namen, nie ersetzen, mehrere und leere, unvollständig, Größen, abgeschaltet, Sitzungsende, Zwischenablage beide Wege, Ton) und drei Ende-zu-Ende-Tests gegen Matgates echte `DeskRelay`; ThixDesk `DeskTests.Share` (Fähigkeiten, Zwischenablage, Ton als PCM/Boolean, Dateien, Abbruch, Sitzungsende), `UiTests.Share` (Schalter, Standardwerte, Leiste, Zwischenablage im Headless-Fenster), `QuickDeskWindowTests` (Schalter, Zeilen). **Ende zu Ende** lokal: Matgate nativ + `matgate-agent desk` im Testmodus + ThixDesk (`DeskEndToEndTests`): Features kommen an, Ton wird verlangt, eine Datei landet im Test-Downloads-Ordner und kommt mit Namen zurück, die Konsole des Hosts zeigt jede Nutzung.
- **Nicht geprüft:** macOS (nur die CI baut und testet es: Ton über AudioQueue, Zwischenablage, Ziehen, Downloads-Ordner `~/Downloads`); ein **echter Ton** (waveOut/AudioQueue spielt im Test nichts, geprüft ist nur, dass er verlangt und der PCM-Strom angenommen wird); die echte Zwischenablage des Hosts (im Testmodus nur gemeldet, nicht gesetzt) und Bilder darüber; die Internet-Zonenmarke wurde nicht auf einem NTFS-Laufwerk mit SmartScreen ausprobiert; QuickDesks neue Schalter in der roten Leiste auf einem echten Bildschirm (nur headless) und die Größe des getrimmten `QuickDesk.exe` mit den neuen Teilen (CI). Der installierte Matgate-Agent bietet den Desk-Modus noch nicht an; ein Host als Dienst (anderer Benutzer als der angemeldete) hätte einen anderen Downloads-Ordner.


**Umgesetzt 9.1** (Matgate-Branch `feature/desk-h264` auf `feature/desk-clipboard-files`, ThixDesk-Branch `feature/h264` auf `feature/clipboard-files`; nicht gemergt; das ThixDesk-Submodul steht auf dem Matgate-Branch und ist nach dem Matgate-Merge auf den main-Commit umzustellen; beide PRs erst nach den Zwischenablage-PRs mergen).

- **Der Agent sendet H.264 schon** (geprüft): jede Sitzung ohne `picture=tiles` ist das Video des Browsers – Annex B in `screen.video` (`seq`, `key`, `width`, `height`; ein Schlüsselbild beginnt mit SPS/PPS), von Media Foundation (Windows: Grafikkarte, sonst Windows' eigener Encoder), VideoToolbox (macOS) oder OpenH264 (Linux). Neu im Agenten: `screen.monitor` meldet das Bildformat, das der Host **wirklich** macht (`picture`); hat der Host keinen H.264-Encoder (OpenH264 nicht installiert, Windows ohne Media Feature), schickt er einem Betrachter des Desk-Modus, der `h264` wollte, **Kacheln** und sagt es; `screen.config { picture }` wechselt das Format während der Sitzung (der Rückfall des Betrachters). Der Browser (ohne `picture`) wird nie umgestellt. `DeskApi.FeatureH264`: `GET /app/api/desk/info` nennt jetzt `features: ["screen","clipboard","audio","files","h264"]`; ein Betrachter fragt H.264 nur, wenn es dasteht (ältere Server: Kacheln). Der Server reicht das Video nur durch (`picture=h264` nahm `/app/api/desk/{id}/screen` schon an).
- **Decoder** (`Mat.Remote/Video`): `OpenH264Decoder` lädt Ciscos Bibliothek **zur Laufzeit aus einem Pfad** (`WelsCreateDecoder` + die Methoden von `ISVCDecoder` über die vtable, wie der Encoder; `DecodeFrameNoDelay`), nimmt sie erst an, wenn sie einen selbst gebauten Teststrom (`H264PcmStream`: Baseline, I_PCM-Makroblöcke und P-Skip, ohne Encoder und ohne Rundung) in genau Größe und Samples zurückgibt (eine fremde Struktur-Anordnung zeigt sich so), und wandelt I420 nach BGRX (`I420Convert`, BT.709 begrenzt wie der Agent; BT.601 wählbar, ab 640 x 360 auf mehreren Threads). Fehler: `H264Result.Failed` (Betrachter fragt ein Schlüsselbild an), nie eine Ausnahme aus dem Strom.
- **Ciscos Binärdatei** (`OpenH264Binary`, Windows x64/ARM64 und macOS x64/ARM64, Version 2.7.0): Ciscos Patentlizenz gilt nur, wenn die Binärdatei **allein auf das Gerät des Nutzers geladen** wird (nicht in die Software eingebaut), der Nutzer sie **abschalten** kann, dort **`OpenH264 Video Codec provided by Cisco Systems, Inc.`** steht und der **Lizenztext** gezeigt wird (`LicenseText`, `Notice`). Darum liegt sie weder im Repo noch in einer Installation: `EnsureAsync` holt sie von `https://ciscobinary.openh264.org/`, prüft Größe und SHA-256 des Downloads **und** der entpackten Bibliothek (festgelegt, ein geänderter Download oder eine ausgetauschte Datei im Ordner wird nie geladen), entpackt das `.bz2` (SharpCompress) und legt sie atomar ab; ältere Versionen werden entfernt. Linux nutzt weiter das Paket `libopenh264` der Distribution.
- **ThixDesk:** Schalter „Bild als H.264“ (Einstellungen › Sitzungen, Standard an) mit Ciscos Hinweis und „Lizenz“, Lizenztext unter „Über ThixDesk“, `H264Codec` (Laden beim ersten Mal in `<Datenordner>/codecs`, ein Fehlschlag wird zehn Minuten lang nicht wiederholt, die Sitzung nimmt dann Kacheln), Chip **H.264** / **Kacheln** in der Statusleiste und „Bildformat“ mit dem Grund in den Einzelheiten, ein vom Host verkleinertes Video (er halbiert Bildschirme breiter als 2560) wird auf die Bildschirmgröße gestreckt, acht nicht dekodierbare Bilder in Folge → `screen.config { picture: "tiles" }`.
- **Tests:** `tests/unit/Video.Tests` `OpenH264DecoderTests` (die echte Bibliothek: Schlüsselbild, Folgebilder, einzelne Makroblöcke, neue Größe, kein Schlüsselbild am Anfang, Rauschen, 720p mit mehreren Threads, eine Datei, die keine Bibliothek ist; Farben gegen eine Fließkomma-Rechnung) und `OpenH264BinaryTests` (Zuordnung je System, nur die festgelegten Bytes, nichts bleibt zurück, ohne Netz); `tests/unit/DeskHost.Tests` zwei Ende-zu-Ende-Tests gegen Matgates echte `DeskRelay` (H.264 mit SPS/PPS/IDR, Ciscos Decoder nimmt es, Wechsel zu Kacheln; ein Host ohne Encoder). ThixDesk: `DeskTests.H264`, `UiTests.H264`, Selbsttest. **Ende zu Ende** lokal: Matgate nativ + `matgate-agent desk` im Testmodus (Media Foundation) + ThixDesk holt Ciscos Bibliothek selbst und zeigt das Bild als H.264 (Chip, 11 Bilder/s im Headless-Fenster, rund 1 Mbit/s); der Selbsttest des veröffentlichten, getrimmten Programms lädt, entpackt und dekodiert.
- **Nicht geprüft:** **macOS** (Laden und Dekodieren der `.dylib` läuft im macOS-Job der ThixDesk-CI, aber nur in der Architektur des Runners; die andere Architektur (x64 oder arm64), ein echter Mac mit gepackter `ThixDesk.app` und der Strom eines echten VideoToolbox-Hosts sind ungeprüft), **Windows ARM64** (Datei und Hash stimmen, nicht ausgeführt), ein echter Bildschirm mit Hardware-Encoder (der Testmodus kodiert ein erzeugtes Bild mit Windows' Encoder) und die Farben bei einem Host auf Linux (OpenH264-Encoder der Distribution; der Agent wandelt überall mit BT.709). **Offen:** ThixGate nutzt es noch nicht (Punkt 4 ohne H.264); die Qualitätswahl (`quality`, `maxWidth`) ist in ThixDesk noch nicht einstellbar. Die Matgate-CI führt nur `Desk.Tests` und `DeskServer.Tests` aus; `Video.Tests` (mit `OpenH264DecoderTests`) und `DeskHost.Tests` laufen bisher nur lokal.

### Schritt 10 – Ansehen/Steuern, feste Desk-ID pro PC, Startseite mit zwei Richtungen – **erledigt und live (Matgate 0.71.0, Mat.Agent 0.5.0, Agent 0.19.0, Mat.Desk.Server 0.2.0, ThixDesk 0.2.39, ThixGate 0.4.74, MatDesk auf desk.thixapps.de, 9.12.2026)**

**Das ist die verbindliche Spezifikation.** ThixDesk, QuickDesk, MatDesk und ThixGate arbeiten danach und gegen den Code von Matgate `feature/desk-viewmode-pcid` (Submodul `external/Matgate`). Vorgaben des Auftraggebers: es heißt
**MatDesk**; „Ihre ID“ und „Verbinden“ stehen immer beide sichtbar, nach Richtung getrennt; Betrachter kann nur ansehen oder steuern und Steuerung anfordern; die ID gehört dem PC, wird vom Server vergeben, bleibt 90 Tage ohne Nutzung.

#### A – MatRemote ist gestrichen

Es gibt **nur zwei Server: Matgate und MatDesk.** `DeskInfo.Kind` ist `"matgate"` oder `"matdesk"` (`DeskApi.KindMatgate`/`KindMatDesk`; `KindMatRemote` gibt es nicht mehr). Der Fernwartungs-Bereich in Matgate heißt **Fernwartung**
(ein Bereich von Matgate, kein eigener Server). Überall, wo „Matgate, MatDesk oder MatRemote“ stand, steht „Matgate oder MatDesk“ – in Plan, READMEs, CLAUDE.md-Dateien und UI-Texten. Eine Rückwärts-Sonderbehandlung von `"matremote"` gibt es nicht
(`ThixDesk` lehnt `kind` ab, das keiner der beiden ist, oder zeigt es neutral an – das entscheidet die App).

#### B – Nur ansehen / Steuern / Steuerung anfordern

**Feature** in `GET /app/api/desk/info`: **`"viewmode"`** (`DeskApi.FeatureViewMode`). Ein Server ohne das Feature kennt keine Modi (Betrachter blendet die Moduswahl aus und verbindet wie bisher = Steuern).

**Modi** (`DeskModes`): `"view"` (nur ansehen) und `"control"` (steuern, **Standard**; alles, was nicht `"view"` ist, gilt als `control`). In `view` kommen Bild und Ton zum Betrachter, und **nichts, was der Betrachter schickt, erreicht den PC**:
keine Maus, keine Tastatur, kein Strg+Alt+Entf (`screen.sas`), keine Zwischenablage zum Host (`screen.clip.set/begin/chunk/end`, auch keine Dateien in den Downloads-Ordner), kein `screen.window`, kein Controller, kein Mikrofon, und **keine Änderung der Auflösung des PCs**
(`resolution`, `fitWidth`, `fitHeight` werden aus `screen.config` entfernt, `screen.open` bekommt `resolution: "native"`, `fitWidth/fitHeight: 0`). Was durchgeht: `screen.ack`, `screen.key` (Schlüsselbild), `screen.config` (Qualität, Größe des Bildes), `screen.audio`, `screen.windows` (Liste).
Die Liste steht in `Mat.Remote.Contracts/Desk/ViewOnly.cs` (eine Stelle für Host und Agent; der Server filtert über `ScreenOps` dasselbe). Die Zwischenablage **vom** Host zum Betrachter bleibt eine Entscheidung der Richtlinie des Hosts (`DeskPolicy`), nicht des Modus.

**Wer erzwingt – an drei Stellen, jede für sich:**
1. **Host** (`DeskGate` in `Mat.Agent/Desk`, hinter dem Handshake): hält jede angenommene Sitzung an ihren Modus, unabhängig vom Server; beim Entzug der Steuerung lässt er alles Gehaltene los (`screen.input { t: "r" }`) und verwirft laufende Uploads.
2. **Server** (`DeskRelay`): verwirft Eingaben einer Sitzung im Modus `view` (auch bei Geräten, deren Rechte nur „Ansehen“ erlauben – dort ist der Modus immer `view`), entfernt die Auflösungs-Felder und öffnet den Bildschirm als `screen.open { viewOnly: true, resolution: "native", fitWidth: 0, fitHeight: 0 }`.
3. **Agent eines installierten Geräts** (`ScreenPlugin` in `Mat.Agent`, ab Agent 0.19.0): nimmt `viewOnly` aus `screen.open` und `screen.mode { session, viewOnly }` (`ViewOnly.ModeEvent`) an und hält sich selbst daran. Ältere Agenten ignorieren beides; der Server filtert trotzdem. Läuft der Agent über den Helfer (Windows-Dienst als LocalSystem, Linux, macOS), hält **nur der Dienst** den Modus: er filtert vor dem Weiterreichen und gibt `viewOnly` **nicht** an den Helfer weiter (`ScreenPlugin.HelperOpenData`) – sonst käme eine gewährte Steuerung nie beim Helfer an, und ein Wiederöffnen nach Sitzungswechsel (Sperrbildschirm, UAC) öffnete wieder im Ansehen-Modus.

**Nachrichten** (alle sind Ereignisse der Bildschirm-Leitung = AgentWire-Frame, `evt`, mit `session`; der Server reicht sie durch oder bildet sie selbst):

| Op | Richtung | Inhalt |
|---|---|---|
| `desk.hello` | Betrachter → Server → Host | `{ session?, mode?: "view"\|"control" }`; der Server ergänzt `viewer`, `server`, `inviteOwner`, `picture`, `quality` und **`mode`**. `mode` gilt aus dem Hello, sonst aus `?mode=` an der Adresse des Screen-Sockets, sonst `control`. |
| `desk.accepted` | Host → Server → Betrachter | `{ session, mode }`. Der Host nennt den Modus, in dem er den Betrachter einlässt (ein Host mit dem Feature immer). **Der Server sagt dem Betrachter den Modus, der zählt**: höchstens das, was er verlangt hat – der Host darf weniger geben (`view` statt `control`), nie mehr; ein Gerät, das der Betrachter nur ansehen darf, gibt immer `view`. |
| `desk.mode` | Server → Betrachter (nach `desk.accepted`, **nur** wenn der Betrachter einen Modus genannt hat; ein Betrachter von vor Schritt 10 bekommt exakt, was er immer bekam) | `{ session, mode, reason: "start" }` – der Modus, in dem die Sitzung beginnt. Gedacht für eine Seite, die nur sieht, was nach der Annahme kommt (Matgates Browser-Seite). |
| `desk.requestControl` | Betrachter → Server → Host | `{}` / `{ session }`. Im laufenden Modus `view`: „Steuerung anfordern“. In einer Sitzung, die schon `control` hat, wird sie nicht weitergereicht. |
| `desk.mode` | Host → Server → Betrachter, oder Server → Betrachter | `{ session, mode, reason }` – der Modus hat sich geändert oder eine Anfrage wurde beantwortet. `reason`: `start`, `granted` (Steuern erlaubt: `mode: "control"`), `revoked` (Person am PC hat die Steuerung zurückgenommen: `view`), `declined` (Nein: `view`), `timeout` (keine Antwort in der Frist: `view`), `unsupported` (Host kann nicht gefragt werden: `view`), `notallowed` (der Betrachter darf dieses Gerät nur ansehen: `view`). Der Server übernimmt `mode` des Hosts in seinen Filter, **bevor** er die Nachricht weitergibt; unbekannte Gründe ersetzt er durch `granted`/`revoked`. |
| `desk.denied` | Host/Server → Betrachter | wie bisher (`password`, `declined`, `busy`, `gone`, `timeout`) **plus `view_unsupported`** (`DeskDeniedReasons.ViewUnsupported`): der Host kann „Nur ansehen“ nicht (älteres Programm) – der Server fragt ihn gar nicht erst, weil er einen Zuschauer steuern ließe. Der Betrachter sagt es in Worten und bietet „Steuern“ an. |
| `screen.mode` | Server → Agent eines Geräts | `{ session, viewOnly }` – die Steuerung wurde gewährt (`viewOnly: false`). |

**Ob ein Host „Nur ansehen“ kann**: sein `hello` (AgentWire) trägt `deskFeatures: ["viewmode"]` (`DeskApi.HostFeatureViewMode`; setzt `DeskGate.Describe`). `GET /app/api/desk/sessions` nennt es je Eintrag: **`viewMode: true`** (Geräte immer, QuickDesk-Hosts mit dem Feature; das Feld fehlt im JSON, wenn es `false` ist) und **`activeMode`**
(`"view"`/`"control"`, solange jemand verbunden ist; sonst fehlt es). Die Moduswahl „Nur ansehen“ zeigt der Betrachter für Einträge mit `viewMode: true`; bei Eingabe einer ID ohne Eintrag schickt er den Wunsch und behandelt `view_unsupported`.

**Ablauf am Host (`DeskHandshake`, `DeskHost`):**
- Die Nachfrage nennt den Modus: `DeskRequest.Mode` (`"view"`/`"control"`) und `DeskRequest.Kind` (`Access` = erste Frage der Sitzung, `ControlRequest` = der Betrachter will im laufenden Ansehen steuern). Der Rückruf bleibt `Func<DeskRequest, Task<bool>>`; die App zeigt den Text:
  `<Name> möchte Ihren Bildschirm **ansehen**` (`view`), `<Name> möchte Ihren PC **steuern**` (`control`), `<Name> möchte jetzt **steuern** – Zulassen / Ablehnen` (`ControlRequest`; **Standard Ablehnen**). `DeskRequest.Cancelled` schließt die Frage (Betrachter weg, Frist um, Verbindung weg).
- Steuerung anfordern: Der Host fragt erneut (ein Fragefenster gleichzeitig; eine zweite Anfrage währenddessen wird nicht erneut gefragt). Frist `DeskHandshake.ControlRequestTimeout` (**60 s**; `DeskHostOptions.ControlRequestTimeout`) → `desk.mode view timeout`. Nach „Nein“ oder Frist **10 s Pause** (`ControlRefusedPause`):
  weitere Anfragen werden ohne Frage mit `declined` beantwortet, damit niemand die Person mit Fragen überhäuft. Bei „Ja“: `desk.mode control granted`.
- Entziehen: `DeskHost.RevokeControlAsync()` (Knopf „Nur noch ansehen lassen“) → Modus `view`, `desk.mode view revoked` an den Betrachter, **die Sitzung bleibt**, Gehaltenes wird losgelassen; Rückgabe `false`, wenn die Sitzung nicht in `control` war. Der Betrachter kann danach wieder anfordern (die Person entscheidet jedes Mal).
- Zustand für die Oberfläche: `DeskHost.ViewerMode` (`"view"`/`"control"`/`null`), `DeskHost.HasSession`, `DeskHost.ControlRequested`, Ereignis `Changed`. Leiste/Rahmen am Host: **„<Name> sieht Ihren Bildschirm“** bei `view`, **„<Name> steuert Ihren PC“** bei `control` (und „Steuerung angefragt“, solange `ControlRequested`).
- **Unbeaufsichtigte Geräte** (installierter Agent, ThixDesk „Unbeaufsichtigter Zugriff“): keine Nachfrage. Der gewählte Modus gilt sofort (`desk.accepted` kommt vom Server, mit `mode`); `desk.requestControl` gewährt der Server **ohne Nachfrage**, wenn die Rechte der Person das Steuern erlauben (`desk.mode control granted`, dazu `screen.mode viewOnly:false` an den Agenten), sonst `notallowed`.
- **Alte Hosts** (kein `deskFeatures` im Hello): `view` wird mit `view_unsupported` abgewiesen, `control` geht wie bisher (kein Modus im `desk.hello`, der Host ignoriert das Feld).

**Matgate-App (diese PR):** Die Browser-Seite `AgentScreenPage` zeigt bei `desk.mode` eine **Plakette** („Nur ansehen“ amber / „Steuern“ grün) und bei `view` den Knopf **„Steuerung anfordern“** (sendet `desk.requestControl`, wartet, meldet Ablehnung/Frist/„nicht erlaubt“ in Worten; sendet im Modus `view` nichts, was den PC erreichen würde). **Moduswahl:** die Seite nimmt `?mode=view|control` an ihrer Adresse und gibt es als `mode` an den Screen-Socket weiter (MatDesk: Link `/viewer/{id}?mode=view`; sein Socket-Endpunkt gibt `mode` als `DeskScreenRequest.Mode`/`ModeGiven` an den Relay – oder `handshake.js` schickt es im `desk.hello`). Auch Matgates eigener Agent-Bildschirm
(`/agent/{id}/screen`) bekommt für Personen, die eine Verbindung nur ansehen dürfen, `desk.mode view start` und beantwortet `desk.requestControl` mit `notallowed`. **MatDesk** bindet die Seite ein (`DeskViewerPage` + `handshake.js`): `handshake.js` muss `mode` im `desk.hello` schicken, `desk.accepted.mode` auswerten und **`desk.mode`-Frames an die Seite weitergeben**
(sie ignoriert sie sonst; `desk.requestControl` der Seite geht durch den Socket nach der Annahme ohnehin durch). Verwaltung → Fernwartung zeigt **laufende Sitzungen** (wer, welcher Host, sieht/steuert) und im Protokoll eine Spalte **Modus** (`DeskLogEntry.Mode`, `ControlGranted`; Beginnmodus, ob Steuern während der Sitzung erlaubt wurde).

#### C – Feste Desk-ID pro PC, vom Server vergeben

**Feature** `"pcid"` (`DeskApi.FeaturePcId`). **Der Client wählt nie eine ID** – nur über den PC-Schlüssel; eine mitgeschickte ID wird nicht gelesen.

**PC-Schlüssel** (`Mat.Remote.Contracts/Desk/PcKey.cs`; **derselbe Code** in QuickDesk, ThixDesk „Diesen PC freigeben“ und dem Agenten – `DeskHost` schickt ihn von selbst mit):

```
pcKey = base64url( HMAC-SHA256( key = Maschinen-ID (UTF-8), msg = "matdesk-pc-v1|" + Server-Origin (UTF-8) ) )       43 Zeichen, ohne "="
Server-Origin = scheme://host[:port]   (klein, Punycode für internationale Namen, Standard-Port weg, kein Pfad, kein Schrägstrich)
Maschinen-ID  = Windows HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid (64-Bit-Ansicht) | macOS IOPlatformUUID (ioreg -rd1 -c IOPlatformExpertDevice) | Linux /etc/machine-id
```

Es wird **nichts auf die Platte geschrieben**. Fehlt die Maschinen-ID (leer, kürzer als 8 Zeichen, nur Nullen): **kein** pcKey, dann wie bisher eine zufällige, flüchtige ID. Testvektor: Maschinen-ID `01234567-89ab-cdef-0123-456789abcdef`, Origin `https://desk.example.com` → `YxQl0nWRHFXK85dVTytvOQLQofwSAh8bvRlTvabMmiE`;
`http://localhost:7093` → `ihzLaXm0sPydMlw0dxLl3JEVuN3RA-TYbBIjSJPnYbw`. Für Skripte und Tests mit mehreren Hosts auf einem PC: Umgebungsvariable `MATDESK_MACHINE_ID` ersetzt die Maschinen-ID, `MATDESK_NO_PCKEY=1` schaltet den Schlüssel aus.

**Wege:**
- `POST /api/desk/quick` – `QuickRequest` hat **`PcKey`**; die Antwort `QuickResponse` hat **`PcId`** (bool; die ID ist die feste des PCs; fehlt im JSON, wenn `false`) und **`KeptDays`** (90). Fehler: **`400 {"error":"bad_pckey"}`** (kein Schlüssel), **`409 {"error":"id_in_use"}`** (siehe unten).
- `POST /app/api/desk/devices` – `DeviceRequest` hat **`PcKey`**: das Gerät bekommt die ID des PCs (neu angelegt oder mit `ReplaceDeskId`, wenn die ID des PCs frei ist). Hält schon ein **anderes** Gerät die ID (die Person eines anderen Kontos auf demselben PC), bekommt dieses Gerät eine zufällige. Ungültiger Schlüssel: `400 bad_request`.
- `DeskHost`: `UsePcKey` (Standard an), `PcKeyProvider` (Standard `PcKey.Compute(Server)`), `IdIsFixed`, `IdKeptDays`.

**Speicher** (Bibliothek, `IDeskStore`; neue Mitglieder mit Standard „leer/nichts tun“ – ein Host-Programm, das sie nicht implementiert, vergibt die IDs nur im Speicher):
- `LoadPcIds()/SavePcIds(IReadOnlyList<DeskPcId>)`: je PC `{ keyHash, deskId, created, lastUsed, proven }` (`proven`: eine Person hat den PC angesehen und sein Host hat zugestimmt – siehe Grenzen; fehlt es in einer älteren Datei, gilt `false`). **`keyHash` = SHA-256 (hex, klein, 64 Zeichen) über die UTF-8-Bytes des pcKey** (`PcKey.Hash`) – der Schlüssel selbst wird nie gespeichert.
- `LoadRetiredIds()/SaveRetiredIds(IReadOnlyList<DeskRetiredId>)`: je abgelaufener ID `{ idHash, retired }`, `idHash` = SHA-256 (hex) über `"matdesk-id-v1|" + ID` (`PcKey.HashId`) – die **Sperrliste**.
- **Matgate:** `desk-pcids.json` und `desk-retired.json` im Datenordner (kleine JSON-Dateien wie die übrigen `desk-*.json`; fehlen sie, ist es leer). **MatDesk:** PostgreSQL, zwei Tabellen mit denselben Feldern (Migration). Die Bibliothek ruft `SavePcIds`/`SaveRetiredIds` mit einer **Kopie** auf und seit der Nachbesserung 2 **außerhalb ihrer Sperre** (`DeskRegistry.Flush` kopiert unter der Sperre und schreibt danach; jede der beiden Listen wird nie gleichzeitig mit sich selbst geschrieben, wohl aber gleichzeitig mit `SaveInvites`/`SaveDeviceIds`): ein Speicher darf sich Zeit lassen. Ein Speicher, der `proven` nicht ablegt (MatDesk: Spalte `Proven`, bool, Standard `false`, Migration), verliert nur den Schutz vor dem Verdrängen.
- `IDeskDirectory.IsDeviceOnline(Guid deviceKey)` (Standard `false`): ob der installierte Agent verbunden ist (Matgate: `AgentClientPool.IsAttached`).
- `DeskLogEntry` bekommt `Mode` (null in alten Zeilen; wird nicht geschrieben, wenn leer) und `ControlGranted` (bool; wird nicht geschrieben, wenn `false`) – MatDesk bildet beides ab (nullable Spalte, bool).

**Regeln (`DeskRegistry`):**
- **Registrierung mit bekanntem Schlüssel, letzte Nutzung < 90 Tage → dieselbe ID.** Sonst (unbekannt oder abgelaufen) eine neue zufällige 9-stellige ID (erste Ziffer ≠ 0; nicht belegt, nicht eines Geräts, nicht eines anderen PCs, nicht gesperrt); die alte ID kommt auf die Sperrliste. Eine abgelaufene ID bekommt auch ihr eigener PC nicht zurück. **Die Registrierung allein legt keinen Eintrag an** (sie ist anonym erreichbar): die ID wird nur reserviert; den dauerhaften Eintrag macht erst die **erste Verbindung des Hosts** (`Attach`). Ein Host, der nie verbindet, hinterlässt nichts; dieselbe Anfrage vor der Verbindung bekommt dieselbe ID. Geräte (angemeldete Personen) legen den Eintrag sofort an; legt ein Gerät den Eintrag an, solange derselbe PC eine offene Reservierung hat, übernimmt es deren ID (der wartende Host behält die ID, die ihm genannt wurde). Ein Host, den eine neuere Registrierung desselben PCs ersetzt hat (oder dessen zwei Minuten um sind), macht keinen Eintrag und bekommt keinen Socket: `DeskRegistry.Attach` gibt dann `false` zurück, `DeskRelay` schließt die Verbindung.
- **Jede Nutzung zählt:** Registrierung, Verbindung des Hosts (Anmelden und Trennen), ein Betrachter, der sich verbindet, eine Geräte-ID, die gelistet oder geöffnet wird. Eine bloße Wiederholung wird je Eintrag höchstens einmal je Stunde fällig; **geschrieben wird die ganze Tabelle gebündelt, nie je Eintrag**: der Dienst `DeskIdCleanup` schreibt alle **5 Minuten** (`FlushInterval`) und beim Beenden des Servers über `DeskRegistry.Flush` – unter der Sperre wird nur kopiert, das Schreiben geschieht außerhalb (bei 200 000 Einträgen etwa 36 MB und 100–200 ms, die so keinen Host und keinen Betrachter aufhalten). Fehlt der Dienst, schreibt die Registrierung selbst, aber höchstens alle 10 Minuten (`PcSaveGap`); ein Speicher, der dabei wirft, lässt die Anfrage nicht scheitern (die Daten bleiben fällig; der Dienst versucht es erneut und protokolliert). **Neue, verdrängte und abgelaufene Einträge werden also nicht mehr sofort geschrieben**: ein Absturz verliert höchstens die letzten Minuten – eine ID, die nur im Speicher war, bekommt der Host beim nächsten Start neu.
- **Täglicher Aufräumlauf** (`DeskRegistry.Cleanup`, dazu der Hintergrunddienst `DeskIdCleanup`, auch bei jedem Zugriff, wenn ein Tag um ist): Einträge mit letzter Nutzung ≥ 90 Tage werden gelöscht und ihre ID gesperrt – **außer** der PC ist gerade verbunden oder ein installiertes Gerät hält die ID (sie bleibt, bis die Person das Gerät entfernt). Gesperrte IDs werden nach **1 Jahr** vergessen und können wieder vergeben werden.
- **Grenzen gegen Massenanfragen** (die Registrierung ist anonym erreichbar): Je Absender (IPv4-Adresse, IPv6 je /64; `DeskRegistry.AddressGroup`) entstehen höchstens **50 neue Einträge je Tag** (`MaxNewPcIdsPerAddressPerDay`); offene Reservierungen des Absenders zählen mit, damit eine Welle von Registrierungen vor der ersten Verbindung nicht mehr Einträge macht (danach ID ohne `PcId`, am nächsten Tag wieder offen). Geräte von Personen zählen **nicht** dagegen. Eine Grenze für alle Absender zusammen gibt es **bewusst nicht** (sie ließe einen Absender mit vielen Adressen jeden echten neuen PC des Tages aussperren). Höchstens 200 000 PCs (`DeskRegistry.MaxPcIds`): ist die Tabelle voll, **verdrängt ein neuer PC den am längsten ungenutzten Eintrag, der sich nie bewährt hat** – **bewährt (`proven`) = eine angemeldete Person hat sich mit dem PC verbunden und sein Host hat zugestimmt** (`DeskRegistry.SetSessionMode`); eine Registrierung oder die Verbindung eines Hosts bewährt **nicht** (beides kann jeder anonym wiederholen und seine Einträge so dauerhaft machen; das war der Fehler der ersten Fassung „an einem anderen Tag genutzt“). Nicht verdrängt werden bewährte Einträge, Einträge, die ein installiertes Gerät hält, und PCs mit lebendem Host (verbunden oder in den zwei Minuten danach). Die verdrängte ID kommt **nicht** auf die Sperrliste (ihr PC war nie angesehen: keine Notiz und kein Favorit kann auf sie zeigen; so wächst die Liste nicht mit jeder Verdrängung). Die unbewährten Einträge liegen nach letzter Nutzung geordnet (`SortedSet`), die Suche kostet O(log n) statt eines Durchlaufs unter der Sperre. Eine Registrierung antwortet nur dann `PcId: true`, wenn für sie ein Platz bleibt: **offene Reservierungen anderer Hosts zählen gegen die verdrängbaren Plätze** (`MakeRoom(reserved)`), sonst stützten sich zwei Zusagen auf denselben Eintrag und eine platzte beim Verbinden. Sind alle Einträge bewährt, bekommt ein Host eine ID, die nicht gemerkt wird (`PcId: false`). **Bewusst akzeptierte Grenzen:** (a) wer viele Absender-Gruppen hat, kann je Gruppe 50 unbewährte Einträge am Tag anlegen (jeder braucht eine echte Verbindung des Hosts) und damit echte, noch nicht angesehene neue PCs nach Wochen verdrängen (sie bekommen dann beim nächsten Start eine neue ID); bewährte PCs trifft das nie, und die Tabelle bleibt für neue PCs offen, weil die Einträge des Angreifers verdrängbar bleiben, egal wie oft er sie erneuert. (b) Wer ein Konto hat und einen eigenen Host dafür zustimmen lässt, kann Einträge einzeln bewähren – das kostet je Eintrag eine ganze Sitzung. (c) Einen globalen Deckel für Verdrängungen je Tag gibt es weiterhin **nicht**: er ließe den Angreifer das Verdrängen für alle anderen sperren. Die Anfragen an `POST /api/desk/quick` zählt der Begrenzer (10 je Minute) **je Absender** – IPv4-Adresse oder IPv6 je /64 –, nicht je voller Adresse; `X-Forwarded-For` nimmt Matgate von jedem Absender an: den Port darf nur der Edge-Proxy erreichen. Geht ein Gerät von seiner zufälligen ID auf die ID des PCs über, kommt die alte Geräte-ID auf die Sperrliste (Favoriten sollen nie auf einen fremden Rechner zeigen).

**Zweiter Host mit derselben ID** (z. B. der unbeaufsichtigte Agent läuft und „Diesen PC freigeben“ wird eingeschaltet; zwei QuickDesk-Programme):
- **Server:** eine Registrierung mit demselben Schlüssel ersetzt einen alten QuickDesk-Host **nur, wenn der alte nicht mehr lebt** (kein offener Socket; er verliert die Registrierung, sein Token gilt nicht mehr). Lebt er (oder der installierte Agent des PCs ist online, `IsDeviceOnline`), antwortet der Server **`409 {"error":"id_in_use"}`**. Ist der Agent des Geräts offline, darf der Host mit derselben ID kommen; kommt der Agent später online, während der Host lebt, zeigt die Liste den PC einmal – als Host (der fragt die Person am PC).
- **Host (`DeskHost`):** bei 409 wartet er **nicht** (ein zweiter Windows-Benutzer, ein Terminalserver, der installierte Agent eines Geräts, auf das die Person kein Recht hat, hätten sonst nie eine ID): er fragt sofort **ohne Schlüssel** noch einmal an, ist online mit einer **zufälligen, flüchtigen ID** (`IdIsFixed` = false) und setzt **`FixedIdBusy` = true**; `Problem` bleibt `null`. Die nächste Registrierung (neues Token) fragt wieder mit dem Schlüssel. **Grenze:** die flüchtige ID bleibt bis dahin, also praktisch bis zum Neustart des Programms oder bis der Server das Token vergisst; die zweite Anfrage zählt noch einmal gegen die 10 Anfragen je Minute und Adresse (hinter einem NAT teilen sich alle Hosts das Budget). Die App sagt es in Worten: „Die feste ID dieses PCs ist gerade belegt (anderes Programm, anderer Benutzer oder der installierte Agent) – diese ID gilt nur für diesen Start.“
- **Empfehlung für ThixDesk:** „Diesen PC freigeben“ erkennt den **eigenen laufenden Agenten** (Geräteliste `GET /app/api/desk/devices`: Eintrag mit passender `installId` und `online: true`) und zeigt dessen ID und Status, statt einen zweiten Host anzumelden; ist der Agent aus, meldet es sich mit derselben ID an. Beim Einrichten des unbeaufsichtigten Zugriffs schickt ThixDesk `PcKey` im `DeviceRequest` mit, damit das Gerät die ID des PCs trägt.

**Bekannte Grenzen:** Wer die Maschinen-ID eines PCs kennt, kann dessen Schlüssel für jeden Server berechnen und die ID dieses PCs **belegen, solange der PC offline ist** (Kennwort und Nachfrage am PC schützen die Sitzung weiter; ist der PC online, bekommt der andere `409`). Abbilder und Klone eines Systems teilen die Maschinen-ID (und damit die ID), bis sie neu erzeugt wird.
QuickDesk und ThixDesk zeigen bei jedem Start **dieselbe ID**; das **Kennwort bleibt pro Start neu**.

#### D – ThixDesk-Startseite (Vorgabe für die App, nicht für den Server)

„Ihre ID“ (diesen PC freigeben, **eingehend**) und „Verbinden“ (anderen PC steuern, **ausgehend**) stehen **immer beide sichtbar nebeneinander** (schmale Fenster: untereinander), deutlich nach Richtung getrennt:
- eigene Überschriften: **„Zugriff auf diesen PC erlauben“** (links) / **„Anderen PC fernsteuern“** (rechts); Richtungs-Symbole (Pfeil herein / Pfeil hinaus); verschiedene Akzentflächen (MatDesign-konform, hell und dunkel);
- links: große ID + Kennwort (neu würfeln, kopieren), Server-Auswahl, „Unbeaufsichtigter Zugriff“; rechts: ID-Eingabe, Moduswahl **„Steuern | Nur ansehen“**, „Verbinden“; darunter auf der Verbinden-Seite Favoriten und Wartende Sitzungen (mit `viewMode`/`activeMode`);
- Sitzungs-Tabs und -Fenster zeigen die Richtung (ausgehend: „Sie steuern / sehen <Name>“) und den Modus (Plakette, „Steuerung anfordern“, Meldung bei Ablehnung in Worten);
- läuft eine eingehende Sitzung, zeigt die linke Seite es deutlich: wer, welcher Modus, „Nur noch ansehen lassen“ (entziehen), Beenden;
- QuickDesk analog: Nachfrage und Leiste nennen den Modus, die „Steuerung anfordern“-Nachfrage (Standard Ablehnen, Frist), „Nur noch ansehen lassen“.

**Tests (dieser Schritt, Matgate):** `DeskServer.Tests` (Modus-Durchsetzung im Relay einschließlich Auflösung und Reihenfolge, Moduswahl per Hello und Adresse, `view_unsupported`, Host gibt weniger/mehr, Anfordern/Gewähren/Ablehnen/Entziehen, Geräte mit und ohne Recht, `ActiveMode`;
PC-Schlüssel mit Testvektor und Normalisierung, gleiche ID für gleichen Schlüssel auch nach Neustart, Ablauf nach 90 Tagen mit gefälschter Uhr, Nutzung verlängert, Sperrliste ein Jahr, Aufräumlauf, nur Hashes gespeichert, Ersetzen/409, Gerät und Host derselben ID, keine freie ID-Wahl, `bad_pckey`),
`Desk.Tests` (Matgate-Speicher: `desk-pcids.json`/`desk-retired.json`, altes Datenformat unverändert), `DeskHost.Tests` (`DeskModeTests`: Nachfrage mit Modus, Durchsetzung, Anfordern, Frist, Pause, Entziehen; Ende zu Ende gegen den echten Relay: Ansehen → Anfordern → Steuern → Entziehen, feste ID, 409). Die Browser-Seite wurde mit Headless-Shell und einem Fake-Socket geprüft
(Plakette, Knopf, keine Eingaben im Modus `view`).
**Nachbesserung (8.12.2026, nach unabhängiger Prüfung):** ein Ereignis eines Betrachters mit einem Feld vom falschen Typ (`screen.ack {seq:"abc"}`, `screen.window {id:1}`) beendete bisher den Host oder die ganze Verbindung eines installierten Agenten. Jetzt liest `AgentFrame.Text/Long/Int/Bool` ein Feld vom falschen Typ wie ein fehlendes (wirft nie), `DeskGate` und `Connection.RunAsync` verwerfen ein Ereignis, das trotzdem eine Ausnahme wirft (`InvalidOperationException`, `FormatException`, `JsonException`, `InvalidCastException`, `ArgumentException`, `OverflowException`), und die Verbindung bleibt. Der Filter des Servers für Zuschauer (`ScreenOps`) lässt `screen.windows` durch wie `ViewOnly`. Der Agent eines Geräts lässt bei `screen.mode {viewOnly:true}` gehaltene Tasten los (`screen.input {t:"r"}`). Verwaltung → Fernwartung zeigt Geräte-Ereignisse („Gerät eingerichtet/erneuert/entfernt“) nicht mehr als Sitzung ohne Antwort.
**Nachbesserung 2 (8.12.2026, zweite unabhängige Prüfung):** (1) „bewährt“ ist ein eigenes Feld `DeskPcId.Proven` und nur durch eine angenommene Betrachter-Sitzung zu erreichen (siehe Regeln oben); (2) die Tabelle wird nicht mehr je neuem Eintrag, je Verdrängung oder je Aufräumen unter der Sperre geschrieben, sondern gebündelt und außerhalb der Sperre (`Flush`), die Suche nach einem Opfer ist geordnet statt linear, Geräte-IDs liegen in einem `HashSet`; Messung (Debug-Build, pc-terminal, 200 000 Einträge): 2000 Registrieren+Verbinden mit Verdrängung zusammen 0,25 s, ein Flush 100 ms außerhalb der Sperre; (3) verdrängte, nie bewährte IDs werden nicht gesperrt; (4) offene Reservierungen zählen gegen die verdrängbaren Plätze, ein Eintrag mit lebendem Host wird nicht verdrängt; (5) `DeskIdCleanup` fängt jede Ausnahme je Tick (Protokoll, weiter), der Flush beim Stoppen steht in try/finally; (6) der Begrenzer der Registrierung zählt je Absender (IPv6 je /64); (7) **Größe von Betrachter-Frames:** `AgentLink.SendAsync` misst jede Nachricht, wie sie hinausgeht (nach dem Escapen, mit `session`), und wirft `InvalidOperationException` über `AgentWire.MaxMessageBytes` – nur die Sitzung dieses Betrachters endet (`screen.error`), nicht die Verbindung des Hosts oder Agenten (vorher: 1,3 MB `<` in einem erlaubten Ereignis wurden 7,8 MB, und der Host brach die Verbindung ab; Matgates eigener Browser-Bildschirm war genauso betroffen); außerdem lässt `ScreenOps.SizeAllowed` nur Zwischenablage (`screen.clip.set/chunk`) und Mikrofon über 64 KB, jedes andere Betrachter-Ereignis darüber wird verworfen (DeskRelay und Matgates `/api/agent/{id}/screen-socket`); (8) `Connection` und `DeskGate` schreiben ein verworfenes Ereignis ins Agent-Protokoll (`AgentLog.WriteLimited`, je Op und Ausnahme höchstens alle 10 s).
**Nicht geprüft:** die Seiten Verwaltung → Fernwartung im Browser (nur gebaut; die Zeilen der Geräte-Ereignisse nur im Code), macOS (`ioreg`-Weg gebaut, nicht gelaufen), die echte Dienst-Installation, der Docker-Build. Der Test `A_host_without_an_H264_encoder_…` in `DeskHost.Tests` scheiterte im Gesamtlauf (nicht einzeln): `screen.monitor` des Hosts kam vor dem `screen.ready` des Servers an und ging im Test verloren, sobald der Code warm war – der Test wartet jetzt nicht mehr vorher auf `screen.ready`. Die Matgate-CI führt `DeskHost.Tests` nicht aus.

### Schritt 11 – Unbeaufsichtigter Zugriff auch mit MatDesk, Dauerhafter Zugriff aus QuickDesk, „Meine Computer“ in ThixDesk – **erledigt und live (Matgate 0.72.0, Mat.Agent 0.6.0, Agent 0.20.0 in agent-latest, Mat.Desk.Server 0.3.0, MatCloud-Vertrag 1.25.0, ThixDesk und QuickDesk 0.3.45, MatDesk 0.1.11 auf desk.thixapps.de, 9.12.2026)**. Ende zu Ende geprüft gegen MatDesk und MatCloud nativ mit echtem Agenten (Testmodus). Die Anzeige „Eingaben pausiert, bis der Kunde antwortet.“ im Browser-Betrachter (Hinweis auf dem Bild, Zeiger gesperrt, nichts wird gesendet, Modus bleibt) kam mit Matgate 0.72.1, im Vollbild unter der eingeblendeten Leiste mit 0.72.2 (`tests/desk-input-paused.js`); die Pause endet mit dem Socket, nach einem Neuverbinden während einer laufenden Installation weiß die Seite nichts mehr davon (der Server wiederholt den Stand nicht), der Host hält die Eingaben aber weiter (bekannte Grenze); MatDesk bekommt sie mit dem nächsten Stand von `external/Matgate`. Offen: echte Installation mit UAC/Dienst und Exit 9 auf einem Test-PC, macOS nur über CI, QuickDesk-Signatur (siehe Schritt 6)

**Das ist die verbindliche Spezifikation.** ThixDesk, QuickDesk, MatDesk und MatCloud arbeiten danach und gegen den Code von Matgate `feature/desk-step11` (Submodul `external/Matgate`; der Kern – Verträge, Bibliothek, Agent – steht dort, die Lanes bauen nur noch ihre Seite). Auftrag des Nutzers: *„Wir sollten noch was wie unbeaufsichtigten Zugriff machen, und über die Cloud kann man sich auch Verbindungen speichern“* – TeamViewer-artig. Drei Teile:

| Teil | Was | Wer baut |
|---|---|---|
| **A** | Unbeaufsichtigter Zugriff **auch mit MatDesk** (dieselbe Geräte-API wie Matgate, gemeinsamer Code in `Mat.Desk.Server`), Obergrenze je Konto, Herkunft, Übersicht für Administratoren, Selbst-Deinstallation | Matgate (Kern, fertig), **MatDesk** (Speicher, Seiten) |
| **B** | **Dauerhafter Zugriff aus QuickDesk**: der Supporter bietet in einer laufenden, zugelassenen Sitzung an, der Kunde entscheidet in einem eigenen Dialog, der Server stellt eine einmalige Freigabe aus, der Installer legt den Agenten als Gerät des Supporters an | Matgate (Kern, fertig), **QuickDesk/ThixDesk** (Dialog, Installer-Aufruf, Knopf), **MatDesk** (Weiterleitung im Betrachter, Einstellung) |
| **C** | **„Meine Computer“** in ThixDesk: Geräte aller Server-Konten + gespeicherte Verbindungen, Gruppen, Notizen, Sync über ThixCloud | **ThixDesk**, **MatCloud** (Vertrag 1.25.0, sonst nichts) |

Was der Kern **nicht** tut: er ändert weder ThixDesk noch QuickDesk noch MatDesk noch MatCloud; die Lanes lesen diesen Abschnitt und den Code. Alles unten ist im Kern umgesetzt und getestet, außer den ausdrücklich genannten Aufgaben der Lanes.

#### Konstanten und Features (`Mat.Remote.Contracts/Desk/DeskApi.cs`, `DeskTypes.cs`)

| Name | Wert | Bedeutung |
|---|---|---|
| Feature `unattended` | seit 9.3 | der Server nimmt Geräte (`POST /app/api/desk/devices`); **MatDesk bietet es ab jetzt auch an** (sobald `IDeskDirectory.SupportsDevices` wahr ist) |
| Feature **`quickdesk-unattended`** (`FeatureQuickDeskUnattended`) | neu | ein Betrachter darf in einer laufenden QuickDesk-Sitzung `desk.offerPermanent` senden. Steht nur da, wenn der Server Geräte nimmt **und** die Einstellung „Dauerhafter Zugriff aus QuickDesk“ an ist **und** QuickDesk nicht „Aus“ ist. Ein Betrachter zeigt den Knopf nur, wenn es dasteht |
| Host-Feature **`permanent`** (`HostFeaturePermanent`) | neu, im `hello` des Hosts (`deskFeatures`) | das Programm kann den Kunden fragen und den Installer starten (`DeskHostOptions.ConfirmPermanent` + `InstallPermanent`). Der Server reicht das Angebot nur an einen Host weiter, der es nennt |
| Freigabe-Präfix | `mdp_` + 43 Zeichen (32 Zufallsbytes, base64url) | die einmalige Freigabe („Permit“) |
| Einstellung `MaxDevicesPerAccount` | Standard **25**, 1 bis 500 | Geräte je Konto (war bis Schritt 10 fest zehn in Matgate) |
| Einstellung `QuickDeskUnattended` | Standard **an** | Dauerhafter Zugriff aus QuickDesk erlaubt |
| Fristen | Antwort am PC **3 min**, Freigabe gilt **10 min**, Pause nach „Nein“ **30 s**, **3 Angebote je Host in 10 min**, Rückgängig **15 min** | `DeskApi.PermanentAnswerTime/PermitLifetime/PermanentPause/PermanentOffersPerSession`, `DeskPermits.UndoTime/CountWindow` |
| Herkunft (`DeviceOrigins`) | `thixdesk`, `quickdesk`, leer (von Hand / vor Schritt 11) | **setzt der Server**, der Client sagt sie nicht |

#### A – Geräte mit MatDesk, Grenze, Herkunft, Übersicht, Selbst-Deinstallation

**Gemeinsam statt doppelt.** Alles, was für Matgate **und** MatDesk gleich ist, liegt in `Mat.Desk.Server`: die Wege (`/app/api/desk/devices` …), Bereinigung von Name/System/InstallId, die **Grenze je Konto** (als Einstellung, an den Host gereicht), das Protokoll, die Fehlercodes, die Freigabe (B), die Anweisung zur Selbst-Deinstallation, die Feature-Liste. Was nur der Host kennt, beantwortet er über `IDeskDirectory`/`IDeskStore`: **wo** ein Gerät liegt, **wem** es gehört, **wer** es benutzen darf, **ob** sein Agent verbunden ist. Matgate implementiert das mit seinen Verbindungen (`MatgateDeskDirectory`), MatDesk muss es mit seiner Geräte-Tabelle tun (Aufgabe unten). Rückwärtsgleich: alle neuen Mitglieder haben Vorgaben (`MayRegisterDeviceAsync` = `SupportsDevices`, `AllDevicesAsync` = leer, `RemoveAnyDeviceAsync` = falsch, `DeviceLink` = null), die neuen Felder in den Records sind nachgestellt und optional – ein Host-Programm von vor Schritt 11 baut und läuft weiter (ohne Übersicht, ohne Selbst-Deinstallation).

**Wege (Änderungen gegenüber 9.3)**

| Weg | Änderung |
|---|---|
| `GET /app/api/desk/info` | `features` nennt zusätzlich **`unattended`** (wo `SupportsDevices`) und **`quickdesk-unattended`** (Bedingungen oben). MatDesk nennt jetzt beide. |
| `POST /app/api/desk/devices` | unverändert in der Form (`DeviceRequest` → `DeviceResponse`); neu: die **Grenze** kommt aus `DeskSettings.MaxDevicesPerAccount` (409 `too_many_devices`), das Gerät bekommt **Herkunft `thixdesk`** und **Supporter** (Anzeigename des Kontos), ein erneutes Anmelden (`ReplaceDeskId`) zählt nicht gegen die Grenze. Das Protokoll hat die **Adresse** des Aufrufers. |
| `GET /app/api/desk/devices` | `DeviceEntry` hat neu (alle weggelassen, wenn `null`): `origin`, `supporter`, `created`, `lastSeen` (letzte Zeit, in der der Agent verbunden war; online = jetzt), und – nur in der Übersicht – `owner`. Das sind die **Geräte, die dieses Konto selbst angelegt hat** (online oder nicht). |
| `GET /app/api/desk/devices?scope=all` | **nur Administratoren** (`DeskPerson.IsAdmin`): jedes Gerät jedes Kontos, mit `owner` (Benutzername). Sonst `403 {"error":"forbidden"}`. |
| `DELETE /app/api/desk/devices/{deskId}` | wie bisher 204/404 für das eigene Gerät; mit `?scope=all` darf ein **Administrator** jedes entfernen (sonst 403). Ist der Agent **online**, schickt der Server ihm vorher das Ereignis **`desk.uninstall`** `{ "reason": "removed" }` und wartet 300 ms, bevor das Token ungültig wird. Das Protokoll (`Desk device removed`) hat `Outcome = uninstall`, wenn die Anweisung rausging, sonst `none`. |
| `DeskPerson` | neu `IsAdmin` (nachgestellt, Standard falsch): Matgate setzt es für Administratoren, **MatDesk muss es für seine Administratoren setzen**, sonst gibt es keine Übersicht. |

**Selbst-Deinstallation.** Der Agent eines Geräts, das eine App oder QuickDesk eingerichtet hat (`DeskManaged`), bietet auf seiner Verbindung **nur** das Bildschirm-Plugin und `DeskManagementPlugin` an (`Mat.Agent/Desk/DeskManagementPlugin.cs`); bei `desk.uninstall` startet er seine Entfernung **von außerhalb des Dienstes** (Windows: Kopie von `matgate-agent.exe` im Temp-Ordner führt `uninstall --desk` aus und löscht sich; macOS: `launchctl submit`; Linux: `systemd-run`) und tut es **einmal**. Ein von Hand eingerichteter Agent hört nicht darauf (und `uninstall --desk` lässt ihn stehen, Exit 4). Ist der Agent **offline**, wenn das Gerät entfernt wird, bleibt er „tot“: sein Token geht nicht mehr, er fragt danach nur noch alle 15 Minuten an (`401`), und der Kunde kann ihn entfernen (Programme und Features, macOS-Skript). Der Server schickt die Anweisung nie an einen Agenten, den er nicht kennt.

**Letzte Verbindung.** Matgate merkt `DeskLastSeen` am Gerät (beim Verbinden und beim Trennen des Agenten) – MatDesk tut es mit `Device.LastSeen` (das gibt es schon).

**Hinweis auf dem PC bei Zugriff auf ein geteiltes Gerät** (gilt für **alle** `DeskManaged`-Agenten, auch von ThixDesk): bei `screen.open` für ein Gerät fügt der Server **`viewer`** (Anzeigename, höchstens 60 Zeichen, bereinigt) hinzu. Der Agent merkt ihn (`IAgentScreen.ViewerName`, `ViewerControls`) und liefert ihn in seinem Status (`AgentStatus.Snapshot`: `Desk`, `Viewed`, `Viewer`, `Controls`, `Supporter`, `ServerName` – nie ein Geheimnis). Das **Symbol im Infobereich** (Tray-Prozess in der Sitzung des angemeldeten Benutzers; läuft der Dienst als LocalSystem, kann er selbst nichts zeigen) zeichnet daraus (`Ui/ViewerOverlay.cs`) einen **roten Rahmen um jeden Bildschirm** (vier dünne Fenster je Bildschirm) und eine **Leiste oben** „*Name* sieht diesen PC“ / „*Name* steuert diesen PC“ mit der Zeile „Fernwartung durch *Supporter* (*Server*)“; Fenster immer oben, nicht in der Taskleiste, nicht mit Alt+F4 zu schließen, weg, sobald die Sitzung endet. Prüfung alle 2 s. **Das Symbol lässt sich nicht beenden, solange jemand zusieht:** „Beenden“ im Menü öffnet dann nur das Info-Fenster (`AgentTray.Quit`). Wird der Tray anders beendet (Task-Manager – auch vom Supporter in der Steuerung), startet ihn der **Bildschirm-Helfer** (läuft in der Sitzung des angemeldeten Benutzers, solange jemand zusieht; `DeskNoticeKeeper`/`Ui/NoticeKeeper`, alle 3 s, nach einem Start 20 s Pause, Probe `tray` über die Einzelinstanz mit dem Argument `ensure`, das ein laufender Tray ignoriert) innerhalb weniger Sekunden neu – **nur Windows** (dort läuft der Helfer mit dem Token des angemeldeten Benutzers; unter macOS/Linux kann der Helfer root sein und startet nichts). **Grenze:** nicht angemeldet = niemand sitzt am PC, nichts zu zeigen; der Kunde entfernt das Gerät über die Programme-Liste.

**Was MatDesk tun muss (A)** – die Bibliothek ruft, MatDesk antwortet:

1. `IDeskDirectory` ergänzen (`DeskDirectory`): `SupportsDevices => true`; `MayRegisterDeviceAsync` (aktives Konto); `GroupsOfAsync` (leer – MatDesk hat keine Gruppen, `GroupId` wird mit `unknown_group` abgewiesen); `RegisterDeviceAsync(person, DeskDeviceRequest)` – legt ein `Device` an (Token-Hash, `AssignedUserId` = das Konto, **neue Spalten**: `RegisteredById`, `Origin`, `Supporter`, `InstallId`, `Os`, `Created`), gibt `DeskDeviceRegistration(Registered, Key = Device.Token, Token, Name)` zurück; **`request.Limit`** am Ort des Schreibens prüfen (Anzahl der Geräte mit `RegisteredById == person`, ohne das über `ReplaceKey` genannte → sonst `TooMany`); `ReplaceKey` = neues Token für das eigene Gerät (alte Verbindung trennen, `connections.Drop`); `OwnDevicesAsync` = Geräte mit `RegisteredById == person` (**nicht** die, die ein Administrator von Hand zugewiesen hat), mit `Origin`, `Supporter`, `Created`, `LastSeen`, `Online`; `AllDevicesAsync(admin)` = alle (`Owner` = E-Mail/Benutzername); `RemoveDeviceAsync` (eigenes) und `RemoveAnyDeviceAsync` (Administrator): löschen + `connections.Drop` + die feste ID vergeben die Bibliothek selbst (`ForgetDevice`); `DeviceLink(key)` = `connections.Link(key)`.
2. `DeskPerson`: `IsAdmin = user.Role == Admin`.
3. **Einstellungen** (`IDeskStore.LoadSettings/SaveSettings`): `DeskSettings` hat `MaxDevicesPerAccount` (int, 1–500) und `QuickDeskUnattended` (bool); zwei neue Spalten (Migration, Standard 25/an). Im Einstellungsformular (MatDesk „Einstellungen“) beide Felder; `DeskSettingsStore.Save(DeskSettings)` speichert alle.
4. **Protokoll** (`IDeskAudit`): `DeskLogEntry` hat neu `Address` (string?, die IP) und `Origin` (string?) – zwei nullable Spalten; neue `Kind`-Werte (siehe B) in der Protokoll-Seite lesbar machen; die Geräte-Seite zeigt **Herkunft** und **Supporter** (und `LastSeen`).
5. Der Agent mit Geräte-Token verbindet sich wie bisher über `/api/agent/attach` oder `/api/desk/attach` (`AttachAgent`); beim Verbinden und Trennen `LastSeen` setzen.
6. Tests: Geräte-API gegen MatDesk (Anmelden mit ThixDesk-Token, Grenze, Herkunft, fremde Geräte unsichtbar, Übersicht nur Administrator, Entfernen mit `desk.uninstall` an einen verbundenen Fake-Agenten).

#### B – Dauerhafter Zugriff aus QuickDesk

**Grundsatz.** QuickDesk bietet das **nie von sich aus** an. Es geschieht nur in einer **laufenden, am Host zugelassenen Sitzung**, nur wenn der **Supporter** es anbietet, und nur, wenn der **Kunde** in einem **eigenen Dialog** zustimmt (Standard „Ablehnen“). Danach braucht es **noch** die Zustimmung zur Administrator-Rückfrage von Windows (UAC) bzw. macOS (Kennwortfenster). Bricht der Kunde dort ab, bleibt **nichts** zurück (der Installer tauscht die Freigabe erst **nach** der Rückfrage ein).

```
Supporter (Betrachter)        Server (Matgate/MatDesk)                         Host (QuickDesk)                Installer (erhöht)
        │  desk.offerPermanent ──►│  prüft: Einstellung, Rechte, Grenze,           │                                  │
        │◄── desk.permanent asked │  Host kann „permanent“, hat PcKey, 1 Frage     │                                  │
        │                         │  desk.offerPermanent {offer,supporter,server} ►│  Dialog „Dauerhaften Zugriff …“ │
        │                         │◄──────────── desk.permanentReply {allow} ──────│  (Standard Ablehnen)             │
        │◄── granted / declined   │  bei Ja: Freigabe mdp_… (nur Hash gespeichert) │                                  │
        │                         │  desk.permit {offer,permit,expiresIn} ────────►│  startet Installer (UAC/Kennwort) │
        │                         │                                                │  setup --desk --permit-file ... ─►│
        │                         │◄──────── POST /api/desk/permit {permit,PcKey,…} ─────────────────────────────────│ tauscht EINMAL ein
        │◄── registered {deskId}  │  legt das Gerät für den SUPPORTER an (Herkunft quickdesk), antwortet mit Token ───►│ installiert den Dienst
        │                         │◄──────────── desk.permitResult {ok} ───────────│◄──────── Exit 0                    │
        │◄── done {deskId}        │                                                │                                  │
```

**Nachrichten** (alle sind Ereignisse der Bildschirm-Leitung, `evt`, mit `session`; Typen in `DeskTypes.cs`, Namen in `DeskOps`)

| Op | Richtung | Inhalt |
|---|---|---|
| `desk.offerPermanent` | Betrachter → Server | `{}` (die Sitzung ist die, in der er ist; alles andere im Frame wird ignoriert). **Nur nach `desk.accepted`**, sonst `desk.permanent refused not_accepted`. Im Modus „nur ansehen“ erlaubt (der Kunde entscheidet). |
| `desk.offerPermanent` | Server → Host | `{ session, offer, supporter, server }` – `supporter` = Anzeigename des Kontos, `server` = Anzeigename des Servers: **was nur der Server sagen kann**, der Betrachter kann es nicht beeinflussen. `offer` = Nummer (16 Hex-Zeichen), die die Antwort tragen muss. |
| `desk.permanentReply` | Host → Server | `{ session, offer, allow }`. Zählt nur für die **offene** Frage dieser Sitzung mit dieser Nummer; sonst ignoriert. |
| `desk.permit` | Server → Host | `{ session, offer, permit, expiresIn: 600, supporter, server }` – **nur nach einem Ja**, nur über den eigenen Socket des Hosts. |
| `desk.permanentCancel` | Server → Host | `{ session, offer }` – die Frage ist hinfällig (Supporter weg, Zeit um, Einstellung inzwischen aus): der Dialog schließt sich. |
| `desk.permitResult` | Host → Server | `{ session, offer, ok, reason? }` – Ende der Installation: `ok`, oder `reason` = `cancelled` (Administrator-Rückfrage abgelehnt) / `install_failed`. |
| `desk.permanent` | Server → Betrachter | `{ session, state, reason?, deskId? }` – Zustand des Angebots: `asked` (Frage steht am PC), `granted` (Kunde hat Ja gesagt, Installation läuft), `registered` (Installer hat die Freigabe eingetauscht, `deskId` = die feste ID des PCs), `done` (Host meldet: installiert), `declined`, `timeout`, `failed` (`reason`: `cancelled`, `install_failed`, `session_ended`, `off`, `limit`, `not_allowed`), `refused` (nichts gefragt; `reason`: `off`, `not_supported`, `not_a_quickdesk`, `host_unsupported`, `no_pckey`, `not_allowed`, `limit`, `pending`, `pause`, `too_many`, `not_accepted`). |
| `desk.uninstall` | Server → Agent eines Geräts | siehe A. |

**Was der Server prüft, bevor er den Kunden fragt** (`DeskPermanentAccess.OfferAsync`; jede Absage ist ein `refused` mit ihrem Grund, und **nichts** erreicht den Host): Server nimmt Geräte (`not_supported`) · Einstellung an und QuickDesk nicht „Aus“ (`off`) · Ziel ist ein **QuickDesk-Host** der laufenden Sitzung (`not_a_quickdesk`; Geräte brauchen kein Angebot) · Host nennt `permanent` (`host_unsupported`) · Host hat sich mit **PC-Schlüssel** angemeldet (`no_pckey` – daran wird die Freigabe gebunden) · das Konto ist aktiv und darf Geräte anlegen (`MayRegisterDeviceAsync`; Matgate: Recht „Verbindungen anlegen“; `not_allowed`) · die **Grenze** je Konto ist nicht erreicht, es sei denn, dieser PC ist schon ein Gerät des Kontos (dann erneuert ein Ja nur; `limit`) · **eine Frage zugleich** je Host (`pending`), **30 s Pause** nach einem Nein (`pause`), **höchstens 3 Angebote je Host in 10 Minuten** (`too_many`; je Host und nicht je Sitzungs-ID, damit ein neues `?session=` nichts zurücksetzt).

**Die Freigabe** (`DeskPermits`) – im Speicher, nie auf der Platte (ein Neustart beendet Sitzungen und damit alles): wird erst **nach dem Ja** ausgestellt; an den Server geht nur ihr **SHA-256**; gebunden an **die Sitzung** (beim Einlösen muss der Socket des Betrachters und der des Hosts noch offen sein, sonst `410 session_ended`), an **den PC-Schlüssel des Hosts** (der Installer muss `PcKey` mitschicken, der zum Host passt – ein falscher Schlüssel verbraucht sie **nicht**), an das **Konto des Supporters**, **10 Minuten**, **einmal**: sie ist in dem Augenblick verbraucht, in dem sie angenommen wird, auch wenn danach etwas scheitert (dann braucht es ein neues Ja). Die Einstellung wird beim Einlösen **noch einmal** geprüft (`403 unattended_off`), ebenso die Rechte des Supporters und die Grenze.

**Neue Wege**

| Weg | Was |
|---|---|
| `POST /api/desk/permit` (anonym – die Freigabe ist der Schlüssel; **10/min je Absender**, derselbe Zähler wie `POST /api/desk/quick`) | Body `PermitRequest { permit, name, os, version, installId, pcKey }` → `PermitResponse { deskId, agentToken, name, supporter, server }`. `agentToken` einmal, nie zwischenspeichern (`Cache-Control: no-store`). Das Gerät gehört dem **Konto des Supporters** (nicht dem, der einlöst), Herkunft `quickdesk`, feste ID des PCs; hat das Konto diesen PC schon als Gerät (gleiche `installId` **oder** gleiche feste ID), wird es **erneuert** (neues Token, zählt nicht gegen die Grenze). Fehler: `400 bad_request` (kein gültiger `pcKey`/Name), `403 permit_invalid` (unbekannt, benutzt, abgelaufen, anderer PC – alles gleich, 300 ms verzögert), `410 session_ended`, `403 unattended_off`, `403 not_allowed`, `409 too_many_devices`, `429 too_many_requests`, `501 not_supported`. |
| `POST /api/desk/permit/undo` (anonym; Freigabe **und** Agent-Token zusammen sind der Schlüssel) | Body `PermitUndoRequest { permit, agentToken }` → `204` und das Gerät ist wieder weg (der Supporter hört `failed install_failed`), sonst `404`. Nur innerhalb von **15 Minuten** nach dem Einlösen, einmal. Für den Fall, dass die Installation **nach** dem Einlösen scheitert. |

**Protokoll** (`IDeskAudit`, je Zeile `Address` = IP des Supporters bzw. des Installers): `Desk permanent access offered` (Frage ging raus), `… granted`, `… declined`, `… timeout`, `… cancelled` (Supporter ging, bevor geantwortet wurde), `… installed` (Gerät gemacht; `Origin = quickdesk`), `… failed` (`Outcome` = Grund), `… refused` (`Outcome` = Grund, wenn der Server nicht weitergab; **nicht** für `pending`, `pause`, `too_many`, `not_accepted` – die kann ein Betrachter beliebig oft auslösen, das Protokoll behält nur die letzten Zeilen), dazu die Zeilen `Desk device registered/renewed/removed` mit `Origin` und `Address`.

**Was QuickDesk/ThixDesk tun müssen (Host-Seite)**

1. **`DeskHostOptions.ConfirmPermanent`** (Dialog) und **`InstallPermanent`** (Installer) setzen – beide, sonst bietet der Host das Feature nicht an (`DeskHost.Permanent` ist dann `null`). Der Kern (`Mat.Agent/Desk/DeskPermanentHost.cs`) hält schon alles Verbindliche: Frage nur in **zugelassener Sitzung**, **eine** Frage zugleich, Namen bereinigt (Steuer-/Formatzeichen wie U+202E raus, 60 Zeichen, sonst `?`), ein **Permit ohne Ja zu genau dieser Nummer wird nie ausgeführt**, ein Ja nach Rücknahme der Frage zählt nicht, jedes Permit einmal, ein Dialog, der wirft, ist ein Nein. `DeskHost.Permanent.Step` (`Idle/Asking/Installing/Done/Failed`), `Supporter`, `Result`, Ereignis `Changed` sind für das Fenster.
2. **Dialog (Pflichtinhalt, `DeskPermanentRequest`, Fenster immer oben, schließt sich bei `Cancelled`)** – Überschrift: **„Dauerhaften Zugriff erlauben?“**. Text: *„**<Supporter>** (<Server – groß, wie in der Zugriffsfrage>) möchte, dass dieser PC **künftig ohne Nachfrage** erreichbar ist – **auch wenn QuickDesk nicht läuft**. Dafür wird ein Programm (der Matgate Agent) als Dienst installiert. Sie sehen jederzeit, wenn jemand zusieht (roter Rahmen). **Entfernen:** Windows: Einstellungen › Apps › „Matgate Agent – Fernwartung durch <Supporter> (<Server>)“ deinstallieren; macOS: „Fernwartung entfernen (Matgate Agent)“ im Ordner Programme.“* Knöpfe **„Ablehnen“ (Standard, Escape)** und „Erlauben“. Ohne Klick passiert nichts; QuickDesk darf das **nie** von sich aus anbieten. **Eingaben des Betrachters pausieren, solange die Frage offen ist** (Asking, Ja ohne Freigabe, Installieren: `DeskPermanentHost.InputPaused`): der Host behandelt die Sitzung wie „Ansehen“ (`DeskGate.HeldToView`), nur Bild/Ton/Qualität gehen – sonst könnte der Supporter in der Steuerung „Erlauben“ selbst klicken oder die UAC-Rückfrage bestätigen; was er gerade hielt, wird losgelassen. Ein Ja ohne Freigabe hält das nur 60 s (`PermitWait`). Der Betrachter zeigt dazu „Eingaben pausiert, bis der Kunde antwortet“, solange `desk.permanent` bei `asked`/`granted`/`registered` steht. **Besteht auf dem PC schon eine Fernwartung** (Status-Pipe des installierten Agents: `Desk`, Supporter, Server), nennt der Dialog sie: *„Dies ersetzt die bestehende Fernwartung durch <A> (<Server>).“* (`DeskPermanentRequest.Replaces`, Standard der Host-Option `ReplacesProvider` = `DeskReplacement.ExistingDescription`); das Ja deckt das, `DeskPermanentGrant.Replaces` lässt den Installer `--replace` übergeben. Nach „Erlauben“ zeigt das Fenster „Wird eingerichtet … (die Rückfrage nach Administratorrechten beantworten)“, danach „Eingerichtet“ oder – bei Abbruch/Fehler – die Meldung (`DeskPermanentResult.Message`, deutsch) und **dass nichts zurückgeblieben ist**.
3. **Installer** = gemeinsamer Weg: `Matgate.Agent.Install.PermanentInstaller.InstallAsync(server, grant, ordner, userAgent, log, ct, rechnername)` in `Mat.Agent` (ThixDesk benutzt dieselben Klassen `AgentPackage`/`ElevatedAgent` statt der eigenen Kopien in `ThixDesk.Core/Infrastructure`; Umstellung ist Aufgabe der ThixDesk-Lane). Er lädt den Agenten aus `agent-latest` (Prüfsumme des Manifests, Datei während der Prüfung gehalten, mindestens **0.20.0**), schreibt die Freigabe in eine Datei, die nur dieser Benutzer lesen kann, startet `matgate-agent setup --desk --matgate-url <Server> --name <PC> --permit-file <Datei> --supporter <Name> --server-name <Server> --origin quickdesk` **mit Administratorrechten** (Windows `runas`/UAC; macOS `osascript … with administrator privileges`, Programm vorher in einem root-eigenen Ordner geprüft), löscht die Datei in jedem Fall und übersetzt den Exit-Code (`PermanentInstaller.ResultOf`). **Abbruch der Rechte-Abfrage → `Cancelled`**, es wurde nichts eingetauscht. Weder die Freigabe noch ein Token stehen je auf der Kommandozeile.
4. **Exit-Codes von `setup --desk`**: `0` eingerichtet · `3` eingerichtet, antwortet noch nicht (bleibt) · `4` ein von Hand eingerichteter Agent ist da (wird nicht überschrieben) · `5` Server nimmt die Freigabe nicht an · `6` Server nicht erreichbar · `7` Sitzung war zu Ende · `8` Regeln des Servers (aus, Grenze, Rechte) · `9` ein Gerät eines anderen (anderer Supporter, anderer Server, ThixDesks eigener Zugriff) ist eingerichtet und `--replace` fehlt (nichts geändert; dasselbe Gerät noch einmal einrichten ist kein Ersetzen) · `97` Paket nach der Prüfung verändert (macOS) · `2`/`1` falsche Argumente / keine Administratorrechte. Der erhöhte Prozess tauscht die Freigabe **erst ein, wenn feststeht, dass er laufen darf** (Rechte da, kein fremder Agent); scheitert die Installation danach, ruft er `permit/undo` – kommt das nicht an, sagt er es, und der Supporter kann das Gerät in der Liste entfernen.
5. **Programmeintrag** (Sichtbarkeit für den Kunden): Windows `Uninstall\MatgateAgent` mit `DisplayName` = **„Matgate Agent – Fernwartung durch <Supporter> (<Server>)“** (Namen aus der Antwort des Servers, bereinigt; ohne `--supporter` bleibt „Matgate Agent“); macOS hat keine Programmliste: das Skript **`/Applications/Fernwartung entfernen (Matgate Agent).command`** (Doppelklick → Kennwortfrage → `uninstall --desk`) und die Zeile „Fernwartung“ im Info-Fenster des Symbols. `AgentConfig.DeskOrigin/DeskSupporter/DeskServerName` halten es für Symbol und Hinweis. ThixDesk darf `--supporter`/`--server-name`/`--origin thixdesk` ebenfalls übergeben (Empfehlung: ja).
6. **ThixDesk-Betrachter**: Knopf **„Dauerhaften Zugriff anbieten“** in der Leiste eines Tabs mit **QuickDesk-Host** (nicht bei Geräten), nur wenn `features` `quickdesk-unattended` nennt; sendet `desk.offerPermanent`, zeigt die Zustände von `desk.permanent` in Worten (Wortlaute stehen in `Matgate/Agent/AgentScreenPage.cs` unter `perm*`, de/en – bitte übernehmen) und sperrt den Knopf, solange `asked/granted/registered`. Bei `done`: Hinweis „Der PC steht jetzt in Meine Computer“ und die Liste neu laden.
7. **Browser-Betrachter** (`AgentScreenPage`, gemeinsam für Matgate und MatDesk): Knopf `#desk-permanent` (verborgen), `window.__screen.allowPermanent(true)` schaltet ihn ein; `desk.permanent` wird ausgewertet (Texte `perm*` im `data-text`). **Matgate zeigt QuickDesk-Hosts im Browser nicht** (nur ThixDesk/MatDesk), der Knopf bleibt dort aus. **MatDesk** (`handshake.js`): nach `desk.accepted` bei einem QuickDesk-Host und `quickdesk-unattended` in `/app/api/desk/info` ruft es `window.__screen.allowPermanent(true)`; `desk.offerPermanent` der Seite geht durch den Socket (wie `desk.requestControl`), `desk.permanent`-Frames **müssen an die Seite weitergegeben** werden (sie werden sonst nicht gesehen); die `perm*`-Texte in `texts.json` ergänzen.
8. **Matgate-App (im Kern fertig):** Einstellung **„Dauerhafter Zugriff aus QuickDesk“** + „Geräte je Konto“ in Verwaltung → Fernwartung (`/admin/desk/settings`: `quickDeskUnattended`, `maxDevices`), ein neuer Abschnitt **„Geräte (dauerhafter Zugriff)“** daselbst (Gerät, ID, **Herkunft**, **Supporter**, online, zuletzt gesehen – alle Konten, nur für Administratoren) und die Protokollzeilen in Worten.

**Sicherheit – was gilt und was bewusst offen ist**

- *Gilt:* kein Weg zum Gerät ohne Ja des Kunden an genau dieser Frage (der Host führt kein Permit ohne Ja aus, der Server stellt keins ohne Ja aus); der Supporter kann Namen/Server in der Frage nicht fälschen; die Freigabe ist 256 Bit zufällig, nur gehasht gespeichert, einmal, 10 Minuten, an Sitzung und PC gebunden; ein manipuliertes `QuickDesk_<code>.exe` ändert daran nichts (es kennt keine Freigabe, die der Server nicht ausgestellt hat – der Server stellt sie aber nur nach einem Ja **dieses** Hosts aus, und ein gepatchter Host könnte „Ja“ lügen: das ist die bekannte Grenze der **fehlenden Signatur** (Schritt 6, „Offen“) und wiegt hier schwerer als bei einer reinen Sitzung, weil das Ergebnis ein Dienst ist. **Vor einer Veröffentlichung: Signatur von QuickDesk (Authenticode, Developer ID + Notarisierung).**
- *Bewusst offen:* wer ein Konto hat und einen PC unter Kontrolle hat, kann sich selbst ein Gerät anlegen – ohnehin möglich; ein Administrator eines Matgate sieht/benutzt jedes Gerät (Matgates Rechte); der Agent nimmt keine Updates vom Server (eine neuere Fassung installiert die App neu); die Erkennung „PC schon Gerät des Kontos“ hängt an `installId`/fester ID.

#### C – „Meine Computer“ in ThixDesk (Vorgabe für die App; der Kern liefert nur die Server-Seite)

**Start-Seite, rechte (ausgehende) Seite „Anderen PC fernsteuern“** bekommt den Bereich **„Meine Computer“** (die Wartenden Sitzungen bleiben für QuickDesk-Hosts; Geräte wandern in die Liste):

1. **Quellen** (je Server-Konto, das angemeldet ist): (a) `GET /app/api/desk/devices` – **Name, feste ID, System (`os`), online/offline, zuletzt gesehen (`lastSeen`; „jetzt“, wenn online), Herkunft/Supporter**; (b) `GET /app/api/desk/sessions` – Geräte (`kind: device`) **anderer** Konten, die man benutzen darf (z. B. Gruppengeräte), nur wenn online; (c) die **gespeicherten Verbindungen** (Favoriten) aus ThixCloud. **Zusammengeführt nach (Server-Adresse, Desk-ID)**: ein Eintrag, der Zustand von (a)/(b) ergänzt die Favoritenangaben. Ein Server, der nicht erreichbar ist, zeigt seine Favoriten als „offline/unbekannt“.
2. **Favoriten erweitert um** (siehe Sync): **eigener Name** (`favorites.name`, wie bisher), **Gruppe**, **Notiz** (höchstens 500 Zeichen), **Standardmodus** (`control` / `view` / leer = wie die Moduswahl der Seite), **zuletzt verbunden**. Gruppen sind **eigene Elemente** (Name, Reihenfolge), **auf-/zuklappbar** (Zustand nur lokal), Einträge ohne Gruppe unter „Ohne Gruppe“.
3. **Suche** (Name, ID, Notiz, Gruppe), **Sortierung** (Name | zuletzt verbunden), Schalter **„Online zuerst“**.
4. **Aktionen je Eintrag:** *Verbinden* (Standardmodus; sonst die Moduswahl der Seite) · *Steuern* · *Nur ansehen* · *Umbenennen* · *In Gruppe …* (Auswahl, „Neue Gruppe …“, „Ohne Gruppe“) · *Notiz …* · *Merken/Vergessen* · *Gerät entfernen* (nur bei Geräten aus (a): `DELETE /app/api/desk/devices/{id}` nach Rückfrage „Der Agent auf dem PC deinstalliert sich dabei selbst, wenn er verbunden ist“; Gruppengeräte anderer Konten: nicht anbieten) · *Dauerhaften Zugriff anbieten* (nur im laufenden Tab mit QuickDesk-Host, siehe B.6). Name/Gruppe/Notiz einer noch nicht gemerkten ID **merkt sie** (legt den Favoriten an).
5. **Nach einer Sitzung mit einer nicht gemerkten ID:** Leiste **„Diesen Computer merken?“** (Name vorbelegt mit dem Namen des Hosts; „Merken“, „Nicht jetzt“; pro ID höchstens einmal je Sitzung fragen, „Nicht jetzt“ merkt sich der Rechner **nicht** dauerhaft – bei der nächsten Sitzung darf wieder gefragt werden, es sei denn der Nutzer wählt „Nie fragen“ in den Einstellungen › Sitzungen).

**Sync über ThixCloud (App `desk`) – vorwärtskompatibel.** Befund (geprüft gegen `CloudSyncItems`): ThixDesk 0.2 liest ein Favoriten-Element in einen **geschlossenen** Datensatz (`FavoriteWire`: `id, serverId, serverUrl, deskId, name, updateDate`) und schreibt beim nächsten Speichern **nur diese Felder** zurück – **neue Felder im Favoriten-Element gingen verloren** und würden von einem älteren Gerät überschrieben. Darum gilt:

| Sammlung (`collection`) | Schlüssel | `data` (JSON, `v` = 1) | Anmerkung |
|---|---|---|---|
| `servers` | GUID | wie bisher | unverändert |
| `favorites` | GUID | **wie bisher, Form unverändert** (`id, serverId, serverUrl, deskId, name, updateDate`) | der eigene Name steht weiter in `name`; ältere Versionen sehen und pflegen die Liste wie vorher |
| **`computers`** (neu) | **dieselbe GUID wie der Favorit** | `{ "v":1, "serverUrl", "deskId", "groupId"?: GUID, "note"?: "…", "mode"?: "control"\|"view", "lastConnected"?: ISO-8601 UTC, "updateDate" }` | die **Erweiterung** eines Favoriten; fehlt das Element, gelten die Vorgaben (keine Gruppe, keine Notiz, kein Modus, nie verbunden) |
| **`groups`** (neu) | GUID | `{ "v":1, "name": "…" (1–60), "order": int, "updateDate" }` | `order`: aufsteigend sortiert, bei Gleichstand nach Name; Lücken von 1024 lassen Einfügen ohne Umnummerieren zu. **`collapsed` wird nicht synchronisiert** |

- **Ältere ThixDesk-Versionen** kennen `computers` und `groups` nicht: `CloudSyncItems.Apply` ignoriert unbekannte Sammlungen (kein `default`-Zweig, kein Fehler), schreibt sie nie und überschreibt sie nie. Sie bleiben beim Sync unberührt.
- **Neue Versionen** müssen für **jedes** synchronisierte Element **unbekannte Felder erhalten**: `[JsonExtensionData] Dictionary<string, JsonElement> Extra` an `computers`- und `groups`-Datensätzen (und beim Schreiben wieder mitschicken), `v > 1` nicht abschneiden – ein Element mit höherem `v` wird gelesen, soweit bekannt, und **unverändert zurückgeschrieben**, wenn die lokale Änderung ein anderes Feld betrifft. Zusatz-Felder einer künftigen Version gehen so nie verloren.
- **Last-Writer-Wins je Element** nach `updatedAt` (Regel von MatCloud, wie bei `favorites`); Löschen ist ein Grabstein. Löscht jemand einen Favoriten, löscht dieselbe App-Instanz auch sein `computers`-Element (eigener Grabstein). Löscht jemand eine **Gruppe**, setzen die Rechner das `groupId` der Einträge zurück (eigene Änderung der `computers`-Elemente) – ein Eintrag mit unbekannter `groupId` steht unter „Ohne Gruppe“ (kein Datenverlust).
- **Doppelte** (zwei PCs merken denselben Computer, zwei GUIDs): Schlüssel der Zusammenführung ist (normalisierte `serverUrl`, `deskId`); es **gewinnt die kleinere GUID** (ordinal), die andere wird ausgetragen (Grabstein) – auf allen PCs derselbe Ausgang.
- **`lastConnected`** wird lokal bei jedem Verbinden gesetzt und **gebündelt** hochgeladen (höchstens alle 5 Minuten je Eintrag), damit der Sync nicht bei jeder Sitzung ein Element schreibt.
- **Nie** ein Kennwort, ein Token, eine Sitzungs-ID, ein Agent-Token: nichts davon steht in diesen Elementen (Server-Konten reisen wie bisher ohne Anmeldung).
- Grenzen (Vertrag, unverändert): `MaxDataLength` 2 MB je Element, `MaxBatchSize` 200, Sammlungsname `^[a-z0-9][a-z0-9._-]{0,63}$` – `computers` und `groups` sind gültig. Der Server schaut nie in `data`; **MatCloud braucht serverseitig nichts Neues** (keine Tabelle, kein neuer Elementtyp, keine Grenze).

**MatCloud (Repo Real-TTX/MatCloud, `src/MatCloud.Contract/CloudContract.cs`):** Beschreibung der App `desk` (Kommentar an `CloudApps.Desk` und der Eintrag in der Liste der Apps, Zeile `new(Desk, "ThixDesk", …)`): **„MatRemote“ streichen** (es gibt nur Matgate und MatDesk), nennen: *Server-Konten (ohne Token), gespeicherte Verbindungen (Favoriten) mit Gruppen, Notizen und Standardmodus* – Wortlaut z. B. `"Fernwartung: Server-Konten (ohne Token), gespeicherte Verbindungen und Gruppen auf allen Geräten"`. **Vertragsversion 1.25.0** (`MatCloudContractVersion` in `MatCloud.Contract.csproj`, Zeilen in `CLAUDE.md` und `docs/CONTRACT.md`; die Kopie in ThixDesk trägt dann `matcloud.version` = 1.25.0: `node <MatCloud>/tools/contract-copy.js src/ThixDesk.Core`). Das ist eine **Dokumentationsänderung am Vertrag** (keine neue Route, kein neuer Typ) – die Version steigt, weil die Kopien in den Apps nach der Regel von MatCloud der Beschreibung folgen. Kein Code im Server; die Tests des Vertrags (Liste der Apps) nachziehen.

**Aufgaben je Lane (Kurzfassung)**

| Lane | Aufgaben |
|---|---|
| **ThixDesk / QuickDesk** | Submodul auf den Kern-Commit; `ElevatedAgent`/`AgentPackage` durch die Klassen aus `Mat.Agent` ersetzen (A: `setup --desk --token-file` weiter, optional mit `--supporter/--server-name/--origin thixdesk`); QuickDesk: Dialog (B.2), `ConfirmPermanent`/`InstallPermanent` über `PermanentInstaller`, Fenster-Zustand `DeskHost.Permanent`; ThixDesk: Knopf (B.6), „Meine Computer“ (C), Favoriten erweitern, Gruppen, Sync (`computers`, `groups`, Extra-Felder), Leiste „Diesen Computer merken?“, Geräte-Liste mit `lastSeen`/Herkunft; UnattendedAccess: `installId`/Herkunft unverändert, aber Vergleich `origin` (QuickDesk-Geräte nicht mit dem eigenen Schalter verwechseln); Tests und Screenshots. |
| **MatDesk** | A (Directory, Einstellungen, Protokoll, Geräte-Seite), B.7 (`handshake.js`, Texte), Migration, Tests, README/APPS-Beschreibung (Feature `unattended` und `quickdesk-unattended`). |
| **MatCloud** | Beschreibung/Version 1.25.0 (oben), Tests der App-Liste, Kopie in ThixDesk. |

**Tests (im Kern)** – `tests/unit/DeskServer.Tests` (106): Einstellungen (ganz, Grenzen 1–500, alte Zwei-Argument-Speicherung), Features (`unattended`, `quickdesk-unattended` folgen Einstellung/QuickDesk aus/Host-Programm ohne Geräte), Geräte über die Bibliothek (Herkunft, Supporter, Grenze je Konto, Erneuern zählt nicht, Administrator-Übersicht und -Entfernen, 403 für andere, `desk.uninstall` an einen verbundenen Agenten, offline ohne Anweisung), Freigabe (ganzer Ablauf mit Gerät des Supporters und fester ID, **einmal**, **Ablauf nach 10 Minuten**, **falscher PC-Schlüssel** verbraucht sie nicht, erfundene Freigabe, **Sitzung zu Ende → 410**, **ohne Ja nichts + Pause**, Antwort auf nie gestellte Frage/falsche Nummer ignoriert, Zeitablauf → `timeout` + `permanentCancel`, eine Frage zugleich, **3 Angebote in 10 Minuten**, **Einstellung aus** vorher und nachher, **Grenze** vorher und beim Einlösen, derselbe PC wird erneuert, Host ohne Feature/ohne Schlüssel/Konto ohne Recht/Server ohne Geräte/noch nicht zugelassen, Rückgängig mit Freigabe **und** Token/zu spät/zweimal, Name des Supporters kommt vom Server, Betrachter geht → Frage schließt, `viewer` bei `screen.open` für Geräte); `tests/unit/Desk.Tests` (91): Matgates Speicher (Herkunft/Supporter am Gerät, Grenze als Einstellung, Übersicht, `desk.uninstall` an den Agenten, `DeskLastSeen`, **`desk-settings.json` bleibt für alte Dateien Zeichen für Zeichen gleich**, neue Felder nur wenn nicht Standard, Rechte „Verbindungen anlegen“); `tests/unit/DeskHost.Tests` (156): `DeskPermanentHost` (Frage nur in zugelassener Sitzung, **Permit ohne Ja ignoriert**, Nein, Rücknahme, Sitzungsende, Namen bereinigt, Fehler gemeldet, einmal, Dialog wirft = Nein), `PermanentInstaller` (Argumente ohne Geheimnis, Datei mit der Freigabe während des Laufs und danach weg, **abgelehnte Rückfrage → `cancelled`, nichts bleibt**, zu alter/veränderter Agent nie gestartet, Exit-Codes in Worten), `DeskManagementPlugin` (Selbst-Deinstallation einmal, nur bei `DeskManaged`, Wiederholung nach fehlgeschlagenem Start), und **Ende zu Ende gegen Matgates echten Relay**: Angebot → Frage mit Namen → Ja → Freigabe → Einlösen über HTTP (`DeskPermitClient`) → Gerät im Speicher (Herkunft quickdesk, Supporter, feste ID) → alle Zustände beim Betrachter → Protokoll mit Adresse; Nein; abgelehnte Administrator-Rückfrage; Rückgängig; Einstellung aus; Recht fehlt; Sitzung zu Ende.

**Nicht geprüft (Stand des Kerns):** die **echte Dienst-Installation** (Windows-Dienst, macOS-LaunchDaemon – nur mit Fakes, `setup --dry-run` und dem Ablauf bis zur Administrator-Prüfung), **UAC/macOS-Kennwortfenster**, die **Selbst-Deinstallation eines laufenden Dienstes** (die Anweisung und die Entscheidung des Agenten sind getestet, das Starten des Entfernens – Temp-Kopie/`launchctl submit`/`systemd-run` – nicht auf einem echten Dienst), der **rote Rahmen und die Leiste im Tray-Prozess** (gebaut, nicht auf einem echten Bildschirm gesehen; Tray in einer Sitzung ohne Bildschirm nicht startbar), **macOS überhaupt** (nur gebaut: Linux/Unix-Teil `-r linux-x64`), die **Seiten** Verwaltung → Fernwartung und der Knopf der Browser-Seite im Browser (nur gebaut; das JavaScript der Seite besteht `node --check`), MatDesk (Lane), ThixDesk (Lane).

### Schritt 12 – Selbstansicht, Auflösung nur auf Wunsch, mehrere Monitore, Hinweis am PC (Matgate 0.73.1, Mat.Agent 0.7.1, Agent 0.21.1, Mat.Desk.Server 0.4.0) – **umgesetzt (PR), nicht live**

Anlass: Der Besitzer hat seinen eigenen PC (ThixDesk „Diesen PC freigeben“, also DeskHost/ScreenPlugin in ThixDesk.exe) im Browser-Betrachter von MatDesk auf demselben PC geöffnet. Die Auflösung „änderte sich zufällig“ (die Standard-Auflösung `auto` schaukelte sich herunter, weil jede Änderung das eigene Browserfenster verkleinerte), riesige rote Balken standen auf einem anderen Bildschirm (Hinweisfenster mit den Maßen von vorher), der Zeiger passte nicht (Spiegel im Spiegel). Die Regeln stehen oben unter „Bildschirm: Selbstansicht, Auflösung, Monitore“.

**Hinweis am PC (Matgate.Agent, `ViewerOverlay`):** Rahmen und Leiste nur auf dem gezeigten Monitor (der Agent-Status sagt jetzt `Monitor`, `MonitorLeft/Top/Width/Height`), auf den anderen ein kleiner Hinweis; neu aufgebaut, sobald sich Monitore ändern (Fingerabdruck aus Lage, Größe, Skalierung, Hauptbildschirm und gezeigtem Monitor bei jedem Tick, dazu `SystemEvents.DisplaySettingsChanged` mit 300 ms Beruhigung); in physischen Pixeln gesetzt (`SetWindowPos` nach dem Anzeigen und nach jedem Skalierungswechsel); Rahmen 2–12 px, Leiste höchstens 40 % der Breite und 8 % der Höhe; aus Aufnahmen ausgenommen (`WDA_EXCLUDEFROMCAPTURE`, ab Windows 10 2004, sonst still ohne). Die Rechnung liegt in `Mat.Agent/Overlay/OverlayLayout.cs` (rein, getestet), die Windows-Teile in `Mat.Agent/Overlay/OverlayWindows.cs` (`Place`, `ExcludeFromCapture`, `WatchDisplays`).

**Was ThixDesk/QuickDesk übernehmen muss (nicht in diesem Repo geändert):**
1. `src/Shared/Share/SessionOverlay.cs`: Fenster aus `OverlayLayout.Plan(screens, captured, barWidth: 900, barHeight: 58)` bauen – der Balken-Teil von `Plan` hat dann ThixDesks 900×58 DIP, gedeckelt auf 40 % der Breite/8 % der Höhe (kein eigenes `OverlayLayout.Bar` daneben). Screens aus Avalonia als `OverlayScreen` mit `Bounds` in Pixeln, `Scaling`, `IsPrimary`; `captured` = `DeskHost.ViewedMonitor` (Name, Lage, Größe des Monitors, den der Betrachter sieht, in physischen Pixeln; `null`, solange niemand schaut) als `OverlayRect(Left, Top, Width, Height)`. **`DeskHost.Changed` kommt jetzt auch, wenn sich der gezeigte Monitor ändert** (anderer Monitor gewählt, Größe/Lage geändert, Ende) – ThixDesk (`ShareCoordinator`, Handler von `Changed`) und QuickDesk (`QuickDeskWindow`) müssen dort also neben dem Zustand auch `ViewedMonitor` vergleichen und bei einer Änderung neu aufbauen (Hide()+Show() oder neu platzieren); einen eigenen Timer braucht es dafür nicht. Nach `Show()` je Fenster `OverlayWindows.Place(hwnd, piece.Area)` und `OverlayWindows.ExcludeFromCapture(hwnd)` (hwnd = `TryGetPlatformHandle()?.Handle`), bei `ScalingChanged` erneut `Place`; dazu `OverlayWindows.WatchDisplays(...)` (an-/abgesteckt, Auflösung) und der Fingerabdruck `OverlayLayout.Fingerprint(screens, captured)` bei jedem `Changed` → neu aufbauen, wenn er sich unterscheidet. Ändert sich nur der Text (sieht → steuert), auch die Hinweise auf den anderen Monitoren mitändern. Die Randfenster dürfen durchklickbar werden, die Leiste bleibt klickbar.
2. Den neuen Stand von `external/Matgate` einbinden: DeskHost bekommt dadurch Selbstansicht, den Schutz von `auto`, das Zurückstellen mit Marker, Hauptbildschirm als Standard, `w`/`h`, Hotspot – ohne Code in ThixDesk.
3. ThixDesks eigener Betrachter (`DeskScreen.cs`, `SessionView*.cs`): `selfMark` in `document`-Titel-Entsprechung setzen (Fenstertitel) und mitsenden, `screen.self` wie der Browser behandeln, `w`/`h` an jede Bewegung, `fitUser` nur bei echter Größenänderung durch den Menschen, Monitorwahl aus `monitors`/`screen.monitors` mit `monitor` in der ScreenUri bzw. `screen.config { monitor }`.
4. MatDesk: nur den neuen `external/Matgate`-Stand übernehmen (die Seite kommt 1:1); in `ViewerEndpoints.cs` `monitor` ohne Angabe als `-1` und `selfMark` in `DeskScreenRequest` durchreichen (bis dahin fängt der Browser beides über `screen.config` auf); in `texts.json` optional die neuen Wörter (`resolutionFitPicture`, `resolutionPc`, `monitorPrimary`, `monitorNext`, `selfView`, `selfControl`, `selfControlled`, `resolutionLoop`, `sessionRdp`) – ohne sie nimmt die Seite ihre eigenen deutschen bzw. englischen.

**Sicherheit:** `NoticeKeeper` startet die Tray aus dem SYSTEM-Helfer nur noch mit dem Token der angemeldeten Person (`WTSQueryUserToken` + `CreateProcessAsUser`, wie die Terminals), an der Anmeldeseite gar nicht. Die Frage „läuft eine Tray?“ klopft an der Pipe **der Person** an (`DeskNoticeKeeper.TrayPipe(Konto)` = MatSingleInstance-Name mit deren Kontonamen; die eigenen Namen des SYSTEM-Helfers erreichten sie nie und startete alle 20 s eine weitere), und die vom Helfer gestartete Tray heißt `tray --ensure`: Läuft doch schon eine, klopft die neue mit `ensure` statt `info` an und endet – kein Info-Fenster springt auf. `AgentTray.Run` startet als SYSTEM gar nicht erst (eine Tray von Agent 0.20, die als SYSTEM lief und sich nach dem Update aus dem neuen Programm neu startet, endet damit; der Helfer startet binnen 20 s die der Person) – als SYSTEM hätte sie Verbindungsdaten samt Token gezeigt, Explorer geöffnet und den Dienst gesteuert. Weitere Starts aus SYSTEM auf den Desktop einer Person gibt es nicht (geprüft: Helfer als SYSTEM ist gewollt, Terminals als Person, Updater in Sitzung 0).

**Matgates RDP im Browser:** Zeigerpositionen des Servers (Fast-Path 8, Slow-Path 3) kommen als `screen.pointer { server: true }` an; die Seite zeichnet den Zeiger dort (Form der Sitzung, sonst ein Pfeil) und blendet den eigenen aus, bis sich die Maus wieder bewegt; ein Echo der eigenen Bewegung (±2 px) zählt nicht.

**Tests:** `tests/unit/DeskHost.Tests/ScreenRulesTests.cs` (Schutz von `auto` mit Uhr, Lage beim Ändern eines von mehreren Monitoren, Marker beendeter Prozesse, Selbstansicht mit falscher Fensterliste inkl. Monitoren links/über dem Hauptbildschirm, Umrechnung mit `w`/`h`, Hauptbildschirm zuerst, Hotspot, Fingerabdruck der Monitore, Sitzungswahl, Hinweis-Rechnung bei 100/150/175 % und nach Verkleinerung), `ScreenSelfViewTests.cs` (Testmodus: Selbstansicht → keine Änderung, feste Auflösung gilt weiter; `auto` wartet nach eigener Änderung, folgt dem Menschen, stellt zurück; `screen.monitors` nach Änderung; Bewegung mit `w`/`h`; Hauptbildschirm ohne Angabe), `tests/unit/Rdp.Tests/PointerPositionTests.cs`, `tests/unit/Desk.Tests` (Relay reicht `selfMark`/`fitUser` weiter, ohne Monitor keiner), `tests/desk-selfview.js` (die Seite ohne Matgate und Agent). `tests/agent-screen.js` und `tests/agent-linux.js` (Docker-Stapel) sind auf die neuen Vorgaben umgestellt, hier aber nicht gelaufen.

**Nachgebessert nach Review (Matgate 0.73.1, Mat.Agent 0.7.1, Agent 0.21.1):** `fitUser` nur noch bei echter Fenster-Änderung (vorher schickte die Seite jede Größe als Wahl und hebelte den Schutz des Hosts aus); erneuter Blick nach 1,2 s, wenn das Fenster auf einen anderen Bildschirm gezogen wurde; Selbstansicht: `viewerMonitor` aus `screen.self` gemerkt, Wechsel auf einen anderen Monitor auch nach `screen.ready`/`screen.monitor(s)` und nach neuem Socket; `w`/`h` aus dem Moment der Rechnung; Dienst startet bei liegengebliebenem Marker sofort einen Helfer zum Zurückstellen; `DeskHost.ViewedMonitor` und `Changed` bei Monitorwechsel, `OverlayLayout.Plan` mit Balkengröße; Hinweise auf den anderen Monitoren folgen dem Text; Windows-Monitorliste nach Index (Hauptbildschirm zuerst); Tray-Sonde an der Pipe der Person, `tray --ensure`, keine Tray als SYSTEM; Helfer bleibt, solange es kurz keine Konsolensitzung gibt; RDP-Zeigerposition ändert die Sichtbarkeit nicht mehr. Tests: `ScreenRulesTests` (Start des Dienstes mit Marker, Reihenfolge nach Index, `Misplaced`, `TrayPipe`, Balkengröße in `Plan`), `ScreenSelfViewTests` (`DeskHost.ViewedMonitor`/`Changed` beim Monitorwechsel), `tests/desk-selfview.js` (Bildbereich ohne Fensteränderung → `fitUser: false`, Fenster auf anderen Bildschirm → nach kurzer Zeit als Wahl, `screen.self` vor `screen.ready`, anderer Monitor nach neuem Socket, `w`/`h` einer zurückgehaltenen Bewegung, versteckter RDP-Zeiger bleibt versteckt).

**Offen / nur auf echter Hardware zu sehen:** Verhalten von `CDS_UPDATEREGISTRY|CDS_NORESET` beim Ändern eines von mehreren Monitoren (Lage bleibt? Skalierung?), `WDA_EXCLUDEFROMCAPTURE` mit DXGI-Duplikation, physische Platzierung bei gemischter DPI, Hotspot-Korrektur gegen einen echten I-Balken, Sitzungswahl mit leerer Konsole und einer RDP-Sitzung, gedrehte Monitore (Bild und Maus noch falsch: DXGI liefert das Bild ungedreht – nicht umgesetzt), ein gemeinsames Bild „Alle Bildschirme“ (nicht umgesetzt: bräuchte mehrere Duplikationen und einen zusammengesetzten Puffer, passt nicht sauber in diesen Schritt).

### Schritt 13 – Anonym verbinden (15 Minuten), Hauptserver desk.matcloud.info, Weiterleitungs-Knoten – **Kern umgesetzt (Matgate 0.77.0, Mat.Desk.Server 0.5.0, Mat.Agent 0.9.0, Agent 0.23.0, 12.12.2026), Clients, MatDesk und Betrieb offen**

Anlass: echte Testrunde am 11.12.2026 auf pc-terminal (ThixDesk 0.4.56, QuickDesk gegen desk.thixapps.de). Wer nur schnell helfen will, kommt
mit ID und Kennwort nicht weiter: ThixDesk sagt „Dieser Computer ist bei desk.thixapps.de nicht angemeldet“. Wünsche des Besitzers (wörtlich):
„wie bei Teamviewer die Software auch Anonym nutzen können. Ist dann halt immer 15min begrenzt und es wird ANONYME VERBINDUNG bzw in Englisch
eingeblendet beim Empfänger“, „Nach 15min muss man sich immer neu verbinden!“, „desk.matcloud.info (musst auch noch umziehen!) – Wichtig ist, dass
die eigentliche Verbindung über ein Forward funktioniert, damit ich später mehrere Nodes einbauen kann. desk.matcloud.info sieht trotzdem alle
Verbindungen z. B. server1.desk.matcloud.info“.

#### 13 A – Anonyme Verbindung

- **Wer:** ein Betrachter **ohne Anmeldung** (ThixDesk ohne Konto auf dem Server, später auch der Browser-Betrachter von MatDesk). Er kennt nur
  Desk-ID und Kennwort.
- **Wohin:** nur zu Hosts, die ein Kennwort zeigen: QuickDesk und „Diesen PC freigeben“ (beaufsichtigt). **Nie** zu Geräten des unbeaufsichtigten
  Zugriffs (die brauchen ein Konto mit Recht). *Umgesetzt (siehe „Kern“ unten):* auch zu einem Host, der mit einer Einladung gestartet ist – die
  Einladung gehört einem angemeldeten Supporter und zählt für den anonymen Betrachter nicht, er wird also immer nach dem Kennwort gefragt.
- **Immer mit Kennwort und immer mit Nachfrage am PC.** Drei Fehlversuche sperren wie heute 30 s (der Host zählt).
- **Höchstens 15 Minuten je Verbindung.** Danach trennt der Weiterleitungs-Knoten beide Seiten (und der Host selbst, falls der Server es nicht
  tut – der Host ist die Seite, die der Kunde vor sich hat). Neu verbinden geht sofort, wieder mit Kennwort und Nachfrage. Die Zeit läuft ab
  `desk.accepted`, nicht ab dem Öffnen.
- **Beim Empfänger sichtbar:** in der Nachfrage („**ANONYME VERBINDUNG** – jemand ohne Konto möchte …“) und in der roten Leiste die ganze Zeit
  („ANONYME VERBINDUNG · noch 12:41“), Englisch „ANONYMOUS CONNECTION · 12:41 left“, nach der Sprache des Programms (`MatText.IsGerman`). Der Name des
  Betrachters ist bei anonymen Verbindungen immer „Anonym“ / „Anonymous“ – ein selbst gewählter Name wird nicht gezeigt (Betrug: „Microsoft Support“).
- **Beim Betrachter:** ThixDesk verbindet ohne Anmeldung, wenn der Server `anonymous` in `features` nennt, zeigt in der Sitzungsleiste „Anonym · noch
  12:41“ und am Ende „Die anonyme Verbindung endet nach 15 Minuten. Neu verbinden?“ mit dem Knopf „Neu verbinden“ (fragt das Kennwort wieder ab).
  Angemeldet bleibt alles wie bisher (ohne Zeitgrenze).
- **Server:** Einstellung „Anonyme Verbindungen“ (an/aus, im Code überall Standard **aus**; auf desk.matcloud.info beim Live-Gang anschalten);
  Dauer fest 15 Minuten (nicht einstellbar in v1). Bremse: 10 anonyme Verbindungsversuche je Minute und IP, 30 je Stunde und Desk-ID.
  Protokoll: „anonym“, IP, Desk-ID, von–bis, Ergebnis der Nachfrage.

Desk-API (zusätzlich, abwärtskompatibel):

| Weg | Was |
|---|---|
| `GET /app/api/desk/info` | `features` + `"anonymous"` (wenn erlaubt) und `"relay"` (wenn der Server Knoten vergibt, 13 C) |
| `POST /api/desk/anonymous` (anonym, gebremst) | `{ "deskId": "908764520", "mode": "control"\|"view" }` → `{ "session": "…", "relay": "wss://server1.desk.matcloud.info/r/…", "ticket": "…", "expires": "…", "limit": 900 }`; 404 `unknown_id`, 403 `anonymous_off`, 403 `not_anonymous` (Gerät), 403 `host_too_old`, 409 `busy`, 429 `too_many_requests` |
| Bildschirm-Socket | `desk.hello { anonymous: true, limit: 900 }` an den Host; `desk.accepted { until }`; `screen.ended { reason: "time_limit" }` |

So gebaut, wie unten unter „Kern – so umgesetzt“ beschrieben.

#### 13 B – Hauptserver desk.matcloud.info

- MatDesk auf server1 bekommt die Adresse **https://desk.matcloud.info** (Matcad-Route, Zertifikat; DNS zeigt schon auf server1, auch
  `*.desk.matcloud.info`). **desk.thixapps.de bleibt** als zweite Adresse derselben Instanz (ältere QuickDesk-Dateien tragen sie im Namen, ältere
  ThixDesk haben sie als Hauptserver). Keine Daten ziehen um.
- ThixDesk/QuickDesk: `QuickDeskName.MasterUrl = https://desk.matcloud.info`; `DeskServers.IsMaster` erkennt beide Adressen; ein Konto mit der
  alten Adresse wird beim Start auf die neue umgestellt (Anmeldung bleibt – derselbe Server). Der Name im Katalog/Store bleibt.

#### 13 C – Weiterleitungs-Knoten (Forward)

```
 Host (QuickDesk)                     desk.matcloud.info (Vermittlung)                 Betrachter (ThixDesk)
   │ attach (Steuerkanal, wie heute) ──►  IDs, Konten, Einladungen, Rechte,  ◄── /app/api/desk/… / anonymous
   │                                      Protokoll, WAHL DES KNOTENS
   │ ◄── „öffne Sitzung S auf Knoten K mit Ticket H“
   │                                               │ Knoten meldet Beginn/Ende/Bytes
   ▼                                               ▼
 wss://server1.desk.matcloud.info/r/S  ◄──── Knoten (nur Weiterleitung) ────►  wss://server1.desk.matcloud.info/r/S
                                        Ticket prüfen, beide Seiten koppeln,
                                        Bytes durchreichen, 15-Minuten-Grenze
```

- **Steuerkanal bleibt bei der Vermittlung:** Anmelden, ID, Einladungen, „wer wartet“, Rechte, Protokoll und die Wahl des Knotens. Die
  **Bildschirmdaten** (Handshake `desk.hello`…, Bild, Eingaben, Ton, Dateien) laufen über einen **Knoten**: ein kleiner Dienst ohne Datenbank
  (*umgesetzt:* kein eigenes Projekt `Mat.Desk.Relay`, sondern `Mat.Desk.Server/Nodes/` – jede Web-App wird mit `AddDeskRelayNode`/`MapDeskRelayNode`
  zum Knoten, für MatDesk z. B. dasselbe Image mit `MATDESK_ROLE=relay`), der zwei WebSockets mit demselben Sitzungsschlüssel koppelt und die
  Sitzung mit demselben Relay-Code wie die Vermittlung führt (Handshake, Modus-Filter, Grenze). Der Handshake bleibt Ende zu Ende zwischen Betrachter und Host – der Knoten sieht kein Kennwort im Klartext außer dem, was heute
  auch die Vermittlung durchreicht (TLS bis zum Knoten).
- **Tickets:** die Vermittlung stellt je Sitzung zwei Tickets aus (Host, Betrachter): Sitzung, Rolle, Desk-ID, Modus, `anonymous`, Ablauf
  (60 s zum Verbinden), Grenze (900 s bei anonym), signiert mit **Ed25519** (privater Schlüssel nur bei der Vermittlung, Knoten kennen den
  öffentlichen). Ein Knoten nimmt jedes Ticket nur einmal.
- **Die Vermittlung sieht alle Verbindungen:** Knoten melden sich mit Schlüssel an (`POST /api/desk/nodes/heartbeat` alle 15 s: Name, Adresse,
  Last, offene Sitzungen) und melden Beginn, Ende, Grund und Bytes jeder Sitzung. Die Admin-Seite von MatDesk zeigt Knoten und laufende
  Sitzungen (auch „über server1“); „Beenden“ dort schickt dem Knoten `close S`.
- **Knotenwahl v1:** der einzige gesunde Knoten (`server1.desk.matcloud.info`); später der mit der geringsten Last bzw. der nächste zur IP.
  Ohne gesunden Knoten reicht die Vermittlung selbst weiter wie heute (`/app/api/desk/{id}/screen`) – der Weg bleibt für ältere Apps und für
  Matgate, das keine Knoten hat.
- **Ältere Apps:** ThixDesk ≤ 0.4 und der Browser-Betrachter nutzen weiter `/app/api/desk/{id}/screen`; die Vermittlung reicht dann selbst
  weiter (oder ab 13 C.2 über den Knoten als Proxy). Ältere QuickDesk/Agenten ohne `relay` bekommen keinen Knotenauftrag.

#### Reihenfolge

1. **Kern (Matgate)** – **erledigt 12.12.2026**, siehe „Kern – so umgesetzt“: Desk-API-Typen in `Mat.Remote.Contracts/Desk` (anonymous, relay, Tickets),
   `Mat.Desk.Server`: Einstellung, `POST /api/desk/anonymous`, Tickets, Knotenregister + Heartbeat, Weiterleitung über die Vermittlung als Rückfall,
   der Knoten in `Mat.Desk.Server/Nodes/`; `Mat.Agent` `DeskHost`: Knotenauftrag, `anonymous` an die Nachfrage, 15-Minuten-Grenze am Host.
   Tests mit Vermittlung und Knoten als zwei Listener in einem Prozess.
2. **Clients (ThixDesk):** Verbinden ohne Anmeldung, Restzeit, „Neu verbinden“; Nachfrage und rote Leiste „ANONYME VERBINDUNG“
   (`src/Shared/Share`, auch QuickDesk); `MasterUrl` → desk.matcloud.info mit Umstellung des alten Kontos.
3. **MatDesk:** Submodul nachziehen, `MATDESK_ROLE=relay`, Admin-Seite „Knoten“, Browser-Betrachter anonym.
4. **Live:** Route desk.matcloud.info + server1.desk.matcloud.info (Matcad per SSH/REST), zweiter Container `matdesk-relay` auf server1,
   Einstellung „Anonyme Verbindungen: an“, ThixDesk/QuickDesk-Release, quickdesk-latest nach Real-TTX/Matgate.

Erst den Kern fertig und gemergt, dann die Clients (Lehre aus Schritt 11).

#### Kern – so umgesetzt (12.12.2026; verbindlich für ThixDesk, QuickDesk und MatDesk)

Branch `feature/desk-step13` (Matgate 0.77.0, Mat.Desk.Server 0.5.0, Mat.Agent 0.9.0, Agent 0.23.0). Typen: `Mat.Remote.Contracts/Desk/DeskApi.cs`
(Block „step 13“), `DeskTypes.cs` (`DeskHello.Anonymous/Limit`, `DeskAccepted.Until`, `DeskOps.Relay/RelayFailed`), `DeskRelayTypes.cs` (alles Übrige).

**Entschieden beim Bau:**
- **Anonym zu jedem QuickDesk-Host** (Art `quick`: QuickDesk und „Diesen PC freigeben“), auch zu einem, der mit einer Einladung gestartet ist. Die
  Einladung zählt für den anonymen Betrachter nicht: **immer Kennwort** (`inviteOwner` ist immer `false`, der Host übergeht es bei `anonymous` ohnehin)
  und **immer die Nachfrage**. Nie zu Geräten (403 `not_anonymous`). Der Name zum Host ist immer `DeskApi.AnonymousViewer` („Anonym“), was der
  Betrachter auch in sein `desk.hello` schreibt.
- **Der Knoten ist kein eigenes Projekt**, sondern `Mat.Desk.Server/Nodes/` (`DeskTickets`, `DeskNodes`, `DeskRelayNode`): jede Web-App wird mit
  `AddDeskRelayNode(options)` + `MapDeskRelayNode()` (+ `UseWebSockets()`) zum Knoten und führt die Sitzung mit demselben `DeskRelay.ServeViewerAsync`
  wie die Vermittlung, mit dem, was das Ticket sagt, statt einer Datenbank.
- **Angemeldete Betrachter bleiben in v1 auf der Vermittlung** (`/app/api/desk/{id}/screen`, unverändert); über Knoten laufen nur anonyme
  Sitzungen. Angemeldete Sitzungen über Knoten sind **13 C.2 (später)**.
- Ein Host ohne Host-Feature `relay` – oder kein gesunder Knoten – bekommt die anonyme Sitzung über seinen Attach-Socket: die Vermittlung bedient
  dann `/r/{session}` selbst (gleiche Adressform, gleiches Ticket, Knotenname im Ticket `-`). Ein Host ohne Host-Feature `anonymous` bekommt
  keinen anonymen Betrachter (403 `host_too_old`).
- **Anonym nur, wo das Programm es zeigt:** Mat.Agent nennt das Host-Feature `anonymous` erst, wenn das Programm `DeskHostOptions.AllowAnonymous`
  setzt (Standard **aus**) – und das tut es erst, wenn sein Fenster `DeskRequest.Anonymous` („ANONYME VERBINDUNG“), `DeskHost.ViewerAnonymous` und den
  Countdown zu `DeskHost.SessionUntil` zeigt. Ein QuickDesk, das nur das Submodul nachzieht, bekommt so keine anonymen Betrachter ohne Kennzeichnung.
  Kommt trotzdem ein `desk.hello { anonymous: true }` an einen solchen Host (ein Server oder Knoten, der sich nicht daran hält), lehnt er ab
  (`desk.denied { reason: "declined" }`) und fragt niemanden. `matgate-agent desk` (die Konsole) setzt es (sie schreibt „ANONYMOUS CONNECTION“).
- Eine anonyme Sitzung „beweist“ keine PC-ID (sonst könnte jemand mit einem selbst angemeldeten Host gefälschte PC-ID-Einträge vor dem Verfall schützen).
- `desk.offerPermanent` eines anonymen Betrachters: `desk.permanent { state: "refused", reason: "not_allowed" }`, nicht protokolliert; der Host
  verwirft es für eine anonyme Sitzung ebenfalls (niemand wird gefragt).

**Wege:**

| Weg | Was |
|---|---|
| `GET /app/api/desk/info` | `features` + `anonymous` (Einstellung an **und** QuickDesk nicht aus), + `relay` (solange ein Knoten gesund ist: letzter Heartbeat jünger als 45 s) |
| `POST /api/desk/anonymous` (anonym) | `AnonymousRequest { deskId, mode? }` → `AnonymousResponse { session, relay, ticket, expires, limit }`. `session` = `a` + 32 Hex; `relay` = `<Knotenadresse>/r/<session>` oder die eigene Adresse der Vermittlung (`https`→`wss`, `http`→`ws`) + `/r/<session>`; `limit` = 900. Prüfreihenfolge: **Bremse** (10/min je Adressgruppe – IPv4-Adresse bzw. IPv6-/64 –, 30/h je Desk-ID; jeder Versuch zählt) → 429 `too_many_requests`; **Einstellung** → 403 `anonymous_off`; **ID** (verbundener QuickDesk-Host; ein Gerät → 403 `not_anonymous`; sonst 404 `unknown_id`); **Host-Programm** → 403 `host_too_old`; **frei** → 409 `busy`. Abgelehntes wird nicht protokolliert. Ab dem Ticket ist der Host für diesen einen Betrachter reserviert; ein ungenutztes Ticket gibt ihn nach Ablauf wieder frei. |
| `GET /r/{session}` (WebSocket) | auf dem Knoten und auf der Vermittlung: Ticket als `Authorization: Bearer` oder Query `ticket` (der Browser kann keine Kopfzeilen setzen), dazu die Query des Bildschirms (`picture`, `quality`, `resolution`, `monitor`, `maxWidth`, `fitWidth`, `fitHeight`, `mode`, `selfMark`). Jedes ungültige Ticket: 401 ohne Grund. Was an der Anfrage selbst nicht stimmt (kein WebSocket, ein unbekanntes `picture`), wird vorher mit 400 abgelehnt – das Ticket bleibt dann ungenutzt; auf der Vermittlung gibt ein Socket, der sein Ticket genommen, aber keinen Relay bekommen hat (Upgrade gescheitert), den Host sofort wieder frei (spätestens beim Ablauf des Tickets). Auf dem Knoten kommen Host (Rolle `host`) und Betrachter (Rolle `viewer`) an dieselbe Adresse; wer zuerst da ist, wartet bis zum Ablauf des Tickets auf den anderen (sonst `desk.denied { reason: "gone" }` an den Betrachter). |
| `POST /api/desk/nodes/heartbeat` | Bearer = der Schlüssel des Knotens. `NodeHeartbeat { name, address, version, sessions[] }` → `NodeHeartbeatAnswer { close[], publicKey }`; 404 ohne Knotenschlüssel auf dem Server, 401 falscher Schlüssel, 400 kaputter Body, 403 ein `name`, der nicht der des Schlüssels ist; der Name `-` ist gesperrt. Eine Sitzung, die ein Heartbeat nicht mehr nennt, gibt den Host frei. |
| `POST /api/desk/nodes/report` | `NodeSessionReport` → 204; 403 für einen `name`, der nicht der des Schlüssels ist; nur für eine Sitzung, die diesem Knoten gegeben wurde; wird protokolliert und gibt den Host frei. |
| Matgate `POST /admin/desk/close` | Formularfeld `session`: „Beenden“ einer anonymen Sitzung oder einer Sitzung auf einem Knoten (`DeskService.CloseSession`). |

**Rahmen:**
- **Host-Features** im Agent-`hello` (`deskFeatures`): `anonymous` (liest `desk.hello.anonymous/limit`, zeigt „ANONYME VERBINDUNG“, beendet selbst nach der
  Grenze) und `relay` (öffnet auf `desk.relay` ein Relay-Bein). Mat.Agent 0.9.0 nennt immer `viewmode` und `relay`, `anonymous` nur mit
  `DeskHostOptions.AllowAnonymous` (siehe oben), `permanent` nur mit beiden Rückrufen von Schritt 11 B.
- **`desk.hello`** (Server/Knoten → Host): `viewer: "Anonym"`, `inviteOwner: false`, `anonymous: true`, `limit: 900`. Der Host nimmt die Grenze als
  1–900 s (fehlt, 0, negativ oder keine Zahl = 900); ohne `anonymous` übergeht er `limit` (unbegrenzt wie bisher).
- **`desk.accepted { until }`**: der Host setzt `until` = Zeitpunkt seines Ja + Grenze und beendet die Sitzung selbst, wenn seine Uhr so weit ist
  (Wartezeit höchstens 30 s am Stück, danach Uhr neu gelesen – ein PC im Ruhezustand verlängert nichts). Der Relay reicht `until` weiter, nie später als
  seine eigene Grenze (Annahme + 900 s); ein Host ohne `until` bekommt die des Relays.
- **`screen.ended { session, reason }`**: `time_limit` vom Host (sein Bildschirm-Plugin) **und** vom Relay; war der Host zuerst, sagt es der Relay nicht
  noch einmal und protokolliert trotzdem `time_limit`. `admin` nach „Beenden“. Danach schließt der Relay den Betrachter-Socket und schickt dem Host
  `screen.close` + `desk.bye`.
- **`desk.relay`** (Vermittlung → Host, auf dem Attach-Socket): `DeskRelayOrder { session, relay, ticket, expires }`. Der Host prüft die Adresse (`wss`,
  `ws` nur auf loopback/`localhost`, keine Benutzerinfo, kein Fragment, Pfad endet auf `/r/<session>`), öffnet binnen 15 s einen zweiten Socket – das
  **Relay-Bein** – mit `Authorization: Bearer <ticket>`, sagt dort **zuerst sein Agent-`hello`** wie auf `/api/desk/attach` (der Knoten nimmt den
  Socket als `AgentLink`) und bedient dort genau diese eine Sitzung (alle `desk.*`/`screen.*` der Sitzung gehen über das Bein, nichts über den
  Attach-Socket). Das Bein schließt mit dem Ende der Sitzung, oder wenn binnen Ticketdauer + 30 s kein `desk.hello` kam. Fällt der Attach-Socket weg,
  läuft die Sitzung auf dem Bein weiter; fällt das Bein weg, endet nur seine Sitzung. `desk.bye` gilt von beiden Sockets. „Beenden“ einer Sitzung auf
  einem Knoten schickt dem Host **kein** `desk.bye` über den Attach-Socket (er beendete sonst selbst mit „closed“): die Vermittlung gibt dem Knoten mit der
  nächsten Heartbeat-Antwort `close` (höchstens ein Heartbeat-Abstand, 15 s), der Knoten beendet mit `screen.ended { reason: "admin" }`, schickt dem Host
  über das Bein `screen.close` + `desk.bye` und meldet `admin`.
- **`desk.relayFailed { session, reason }`** (Host → Vermittlung): `bad_order` (Auftrag nicht zu befolgen), `unreachable`, `refused` (401/403 des Knotens).
  Der Host schickt es auf dem Attach-Socket, den er **in dem Moment** hat – nicht auf dem des Auftrags, der während der bis zu 15 s zum Knoten
  abgebrochen sein kann (wackelt das Netz, ist das oft auch der Grund, warum der Knoten nicht erreichbar war); zwischen zwei Attach-Sockets wartet er
  bis zu 15 s auf den nächsten. Die Vermittlung hört es auf jedem Attach-Socket des Hosts (auch auf einem, der den des Auftrags inzwischen ersetzt hat), gibt den Host frei und schickt dem Knoten mit der nächsten Heartbeat-Antwort `close`; ein wartender Betrachter bekommt
  `desk.denied { reason: "gone" }` (spätestens nach einem Heartbeat-Abstand, 15 s), einer, der erst danach kommt, sofort.

**Tickets:** Ed25519 (`BouncyCastle.Cryptography` 2.7.0). Text = base64url(JSON des `DeskTicket`) + `.` + base64url(Signatur), höchstens 4096 Zeichen
(`DeskTicketText`). Felder: `v`, `id`, `session`, `role` (`host`/`viewer`), `deskId`, `node` (Name des Knotens, `-` = die Vermittlung selbst), `expires`
(60 s), `hostName` (nur im Host-Ticket: ein anonymer Betrachter erfährt vor dem Kennwort nichts vom PC), `hostKind`, `hostViewMode`, `viewer`, `server`, `anonymous`, `limit`, `mode`, `address` (nur im Betrachter-Ticket: das Host-Ticket geht an den PC; der Knoten nimmt den Namen aus dem einen, die Adresse aus dem anderen, die Vermittlung hält beides für ihr Protokoll). Geprüft: Signatur, Knoten, Sitzung = Pfad,
Ablauf, Rolle, **einmal** (gesehene IDs bis zum Ablauf). Je Sitzung ein Betrachter-Ticket und – nur für einen Knoten – ein Host-Ticket. Schlüssel der
Vermittlung: `DeskServerOptions.TicketPrivateKey` (base64url, 32 Byte roh) oder `TicketKeyFile` (beim ersten Gebrauch erzeugt; unter Unix mit Modus 600);
ohne beides ein neuer Schlüssel je Start. **Matgate** hält ihn als `desk-ticket.key` im Datenordner. Der Knoten nimmt den öffentlichen Schlüssel aus
`DeskRelayNodeOptions.PublicKey` oder aus der Heartbeat-Antwort.

**Einstellungen und Optionen:**
- `DeskSettings.AnonymousConnections` (Standard aus; in `desk-settings.json` als `anonymousConnections` nur, wenn an). Matgate: Verwaltung →
  Fernwartung „Anonyme Verbindungen“ / „Anonymous connections“.
- `DeskServerOptions`: `TicketPrivateKey`, `TicketKeyFile`, `TicketLifetime` (60 s), `AnonymousLimit` (15 min), `NodeKeys` (keine = keine Knoten, beide
  Knotenwege 404), `NodeHealthyFor` (45 s), `NodeReportGrace` (30 s), `SweepInterval` (5 s), `Clock`.
- `NodeKeys` sind Paare `name=schlüssel` (`server1=geheim1`): ein Schlüssel spricht nur für seinen Knoten (Heartbeat und Bericht mit einem anderen Namen: 403);
  ein Eintrag ohne Namen gilt nicht.
- **Matgate:** `MATGATE_DESK_NODE_KEYS` (Paare `name=schlüssel`, durch Kommas getrennt) → `NodeKeys`.
- **Knoten** (`DeskRelayNodeOptions`): `Name`, `PublicAddress` (wss-Basis; ohne sie kein Heartbeat), `Coordinator` (https-Basis der Vermittlung),
  `NodeKey`, `PublicKey` (optional), `Version`, `HeartbeatInterval` (15 s, dazu sofort bei Beginn und Ende einer Sitzung), `ReportTries` (4),
  `ReportPause` (2 s), `Clock`. Gezählt werden die Bytes beider Richtungen.
- **Was keine Sitzung festhalten kann:** die Warteschlange zum Betrachter ist begrenzt (2000 Nachrichten bzw. 32 MB – ein Betrachter, der so weit zurückfällt,
  wird getrennt; Ton und Mauszeiger weichen wie bisher ab 400); am Ende einer Sitzung (Zeitgrenze, „Beenden“, Host weg) hat das noch Wartende
  `CloseGrace` (3 s), danach wird der Socket abgebrochen – ein Betrachter, der nicht mehr liest, hält weder die Sitzung noch den Host. Auf dem Knoten bricht
  `close` einen laufenden Relay nach vier `CloseGrace` ab, falls sein Ende bis dahin nicht kam; eine Sitzung, die der Knoten beendet hat, während eine
  Seite wartete, merkt er sich, sodass die später kommende Seite sofort geht. Die Bremse hält höchstens 50 000 Schlüssel (ein neuer wird bei voller
  Tabelle abgelehnt – nur nicht die Desk-ID eines Hosts, der online ist: erfundene IDs füllen die Tabelle, sperren aber keinen echten Host aus; sie zählt
  trotzdem) und sucht ruhige Schlüssel höchstens alle 10 s oder wenn sich ihre Zahl verdoppelt hat.

**Übersicht und Protokoll:** `DeskActiveSession` + `Session`, `Anonymous`, `Until`, `Node` (Knotensitzungen aus dem Heartbeat, mit Modus);
`DeskLogEntry` + `Anonymous`, `EndReason` (`closed`, `time_limit`, `admin`, `gone`, …), `Node`, bei anonymen Sitzungen die Adresse. Sitzungen auf der
Vermittlung protokolliert die Vermittlung, die eines Knotens sein Bericht. Matgate zeigt unter „Laufende Sitzungen“ anonym, „bis HH:mm“, „über
<Knoten>“ und „Beenden“, im Protokoll anonym mit Adresse und Knoten und ein Ende durch Zeitgrenze oder Administrator in Worten.

**Tests:** `tests/unit/DeskServer.Tests/DeskAnonymousTests.cs` (19: Vermittlung und Knoten als zwei Kestrel-Listener in einem Prozess, der Host roh auf
dem Draht – Features, alle Ablehnungen, Bremse, Tickets auf Vermittlung und Knoten, ganze Sitzung auf beiden Wegen, Zeitgrenze, Host zuerst bei der
Zeitgrenze, Beenden mit einem Host, der auf `desk.bye` wie der echte endet, kranker Knoten, Host ohne `relay`, `desk.relayFailed` mit wartendem und später kommendem Betrachter, Knotenschlüssel an Namen gebunden) und `DeskAnonymousTests.Ends.cs` (falsche Query und kein WebSocket auf `/r/{session}`, genommenes Ticket ohne Relay, ein Betrachter, der nicht mehr liest – Zeitgrenze, Beenden, zu weit zurück, auf Vermittlung und Knoten –, was die Tickets verraten, `close` mit wartender Seite, `desk.relayFailed` nach neuem Attach-Socket, Bremse),
`tests/unit/Desk.Tests/DeskEndpointTests.Anonymous.cs` (2: Matgates Einstellung, `desk-ticket.key`), `tests/unit/DeskHost.Tests/DeskHandshakeTests.cs`
(+17, darunter ein Host ohne `AllowAnonymous`: kein Feature, `declined` ohne Frage) und `DeskHostRelayTests.cs` (7, gegen einen nachgebauten Knoten,
darunter `desk.relayFailed` auf dem neuen Attach-Socket, wenn dieser während des Verbindens zum Knoten neu aufgebaut wurde, und ein Host ohne
`AllowAnonymous` auf Attach-Socket und Bein) und **Ende zu Ende** `DeskHostEndToEndTests.Anonymous.cs` (8): ein echter
`DeskHost` gegen Matgates echte Vermittlung (`AddMatgateDesk`) und einen echten Knoten (zweiter Listener mit `AddDeskRelayNode`/`MapDeskRelayNode`) –
anonym über die Vermittlung (Frage mit `Anonymous`, „Anonym“ trotz anderem Namen, 900 s, `until`, Kacheln, Protokoll), über den Knoten (Relay-Bein,
Heartbeat, laufende Sitzung, Bericht im Protokoll, Host bleibt online), die Zeitgrenze auf beiden Wegen (`screen.ended time_limit`, Host wieder frei) und
ein Host mit Einladung, der trotzdem nach dem Kennwort fragt, „Beenden“ einer Sitzung auf dem Knoten mit dem echten Host (`admin` beim Betrachter und im Protokoll),
ein Host ohne `AllowAnonymous` (403 `host_too_old`, Host bleibt frei) und ein Host, dessen Attach-Socket abbricht, während er einen stummen Knoten
versucht: Matgate hört `desk.relayFailed` auf dem neuen Socket, der Host ist sofort wieder frei.

**Offen nach dem Kern:** ThixDesk/QuickDesk (ANONYME VERBINDUNG und Restzeit aus `DeskRequest.Anonymous/Limit` bzw. `DeskHost.ViewerAnonymous/SessionUntil`,
erst dann `DeskHostOptions.AllowAnonymous = true`; Verbinden ohne Anmeldung, „Neu verbinden“, `MasterUrl`); MatDesk (Spalte `AnonymousConnections`, `TicketKeyFile`, `NodeKeys`, Knotenrolle mit
`AddDeskRelayNode`, Admin-Seite „Knoten“ – `DeskService.Nodes()` gibt es –, Submodul); Matgate hat keine Liste der Knoten selbst (nur deren Sitzungen)
und keinen automatischen Test des Formulars und von `/admin/desk/close`; stürzt ein Knoten vor
seinem Bericht ab, wird der Host frei, die Sitzung aber nicht protokolliert; die Schlüsseldatei hat unter Windows die Standardrechte; das `screen.ended`
mit Grund aus dem Bildschirm-Helfer (Dienst) ist nur gebaut, nicht getestet (der Testmodus führt den Bildschirm im Prozess); angemeldete Sitzungen
können von Administratoren weiterhin nicht beendet werden.

---

## Entscheidungen (festgelegt am 7.12.2026)

| Frage | Entscheidung |
|---|---|
| Wer prüft das Kennwort? | Der Host (der Server kennt es nie). Bei einer Einladung des eigenen Supporters kein Kennwort, die Nachfrage am PC bleibt immer. |
| QuickDesk ohne Einladung erlauben? | Ja, pro Server abschaltbar; MatDesk-Standard „nur mit Einladung“. |
| Bildformat v1 | `tiles` (fertiger Code aus ThixGate), `h264` in Schritt 9. |
| QuickDesk mit Admin-Rechten? | Nein in v1. Für UAC/Sperrbildschirm: „Unbeaufsichtigter Zugriff“ (Dienst). |
| Akzentfarbe ThixDesk | **`#9333EA` Lila** – der Vorschlag `#0E7C86` lag zu nah an ThixDock, ThixInstall und ThixSpace (alle Petrol). Kleinster OKLab-Abstand×10 zu allen Thix-/Mat-Akzenten 1,05, Kontrast zu Weiß 5,4:1. |
| MatDesk-Port | **7093** – nächster nach den letzten Projekten (MatRoom 7081/7082/7092, MatVote 7083/7090/7091, MatGit/MatContactHub 7084–7089); 7093 ist in keinem Projekt belegt. Braucht MatDesk später eine Datenbank, nimmt sie die nächsten freien Ports. |
| Name des Servers | **Matgate und MatDesk** – ein Server namens MatRemote entfällt (Schritt 10 A). |
| Modi einer Sitzung | **Steuern** (Standard) oder **Nur ansehen**; die Person am PC wird nach dem Modus gefragt, kann Steuerung später anfordern lassen und wieder entziehen (Schritt 10 B). |
| Desk-ID | **pro PC fest**, vom Server vergeben, 90 Tage ohne Nutzung, danach ein Jahr gesperrt; der Server kennt nur Hashes (Schritt 10 C). |
| Dauerhafter Zugriff aus QuickDesk | **Nur auf Angebot des Supporters in einer laufenden, zugelassenen Sitzung und nur mit dem Ja des Kunden in einem eigenen Dialog (Standard „Ablehnen“)**; danach noch die Rückfrage nach Administratorrechten. QuickDesk bietet es nie von sich aus an. Einmalige Freigabe (10 Minuten, einmal, an Sitzung, PC-Schlüssel und Supporter gebunden); das Gerät gehört dem Supporter; sichtbar für den Kunden (Programmeintrag „Fernwartung durch …“, roter Rahmen). Standard der Server-Einstellung: an (Schritt 11 B). |
| Geräte je Konto | Einstellung, Standard **25** (1–500), für Matgate und MatDesk gleich (Schritt 11 A). |
| Favoriten erweitern | Neue Felder (Gruppe, Notiz, Modus, zuletzt verbunden) in **neuen Sammlungen** `computers` und `groups`, **nicht** im Element `favorites` – ältere ThixDesk-Versionen würden unbekannte Felder dort beim Schreiben verlieren (Schritt 11 C). |
| Anonym verbinden (11.12.2026) | **Ja**, ohne Konto nur mit Desk-ID + Kennwort + Nachfrage, **höchstens 15 Minuten je Verbindung**, danach neu verbinden; beim Empfänger immer „ANONYME VERBINDUNG“ / „ANONYMOUS CONNECTION“; nie zu Geräten; zu jedem QuickDesk-Host, auch einem mit Einladung, aber immer mit Kennwort (12.12.2026, Schritt 13 A und „Kern“). |
| Hauptserver (11.12.2026) | **desk.matcloud.info**; desk.thixapps.de bleibt als zweite Adresse derselben Instanz (Schritt 13 B). |
| Weiterleitung (11.12.2026) | Bildschirmdaten über **Knoten** (`server1.desk.matcloud.info`, später mehrere), die Vermittlung desk.matcloud.info vergibt Tickets und sieht alle Verbindungen (Schritt 13 C). |

## Risiken

- **Tiles über Internet** bei bewegtem Bild zu viel Daten → H.264 früh nachziehen, wenn Tests zäh sind.
- **macOS-Host** (Bildschirmaufnahme, Bedienungshilfen, Signatur nach Umbenennen) ist nur auf dem CI-Runner prüfbar.
- **Missbrauch** von QuickDesk für Betrug: siehe Gegenmaßnahmen; Protokoll und „nur mit Einladung“ als Standard. **Ohne Signatur** (Schritt 6, offen) kann jeder die veröffentlichte Datei patchen und weitergeben.
- Schritt 2 und 7 sind Umbauten in Matgate: ohne Verhaltensänderung, Matgates Daten bleiben lesbar.
- **Feste Desk-ID** hängt an der Maschinen-ID des PCs: wer sie kennt, kann die ID eines ausgeschalteten PCs belegen; Klone teilen sie (Schritt 10 C, Grenzen).
