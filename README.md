<div align="center">

<img src="docs/images/logo.png" width="104" alt="Matgate" />

# Matgate

### One login for your whole network – in the browser.

Remote desktops, terminals, files, databases and internal web UIs behind one self-hosted gateway.<br/>
One Docker stack. No cloud. No client to install.

[![Docker image](https://github.com/Real-TTX/Matgate/actions/workflows/docker-image.yml/badge.svg)](https://github.com/Real-TTX/Matgate/actions/workflows/docker-image.yml)
[![Agent](https://github.com/Real-TTX/Matgate/actions/workflows/agent.yml/badge.svg)](https://github.com/Real-TTX/Matgate/actions/workflows/agent.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Docker](https://img.shields.io/badge/runs%20in-Docker-2496ED?logo=docker&logoColor=white)
![PWA](https://img.shields.io/badge/installable-PWA-5A0FC8?logo=pwa&logoColor=white)
[![License: MIT](https://img.shields.io/badge/license-MIT-22c55e)](LICENSE)

**[Quick start](#-quick-start)** ·
**[Features](#-features)** ·
**[Screenshots](#-screenshots)** ·
**[Agent](agent/README.md)** ·
**[Configuration](#%EF%B8%8F-configuration)**

<br/>

<img src="docs/images/session.png" alt="Matgate: a remote desktop in a tab, the connections by folder in the side panel" />

</div>

---

## 💡 Why Matgate

Your network is full of things you sometimes need to reach: a Windows box over RDP, a Linux server over
SSH, the NAS share, a database, the router's web UI. Usually that means an RDP client here, an SSH client
there, a VPN, a bookmark and a password list.

Matgate puts all of it behind **one web UI and one login**. Every machine is a tile, every session is a
tab, and every credential is stored **encrypted** in one place. It runs on a home or office server in
Docker, works from a laptop or a phone, and can be installed as an app (PWA).

<table>
<tr>
<td width="33%" valign="top">

**🖥️ Remote sessions**<br/>
RDP, VNC and SSH through Matgate's own engine (H.264 in the browser) or Apache Guacamole.

</td>
<td width="33%" valign="top">

**📁 Files**<br/>
SFTP, FTP, SMB and agent folders in one file manager: copy between connections, zip, preview.

</td>
<td width="33%" valign="top">

**🌐 Websites**<br/>
Internal admin UIs through Matgate's proxy, each under its own address if you like, plus a built-in browser.

</td>
</tr>
<tr>
<td valign="top">

**🛰️ Agent**<br/>
A small program for Windows, Linux and macOS: screen, terminals (Claude Code), folders, a tunnel, CPU/RAM.

</td>
<td valign="top">

**🗄️ Databases**<br/>
SQL Server, MySQL/MariaDB and PostgreSQL: tables, rows and your own statements.

</td>
<td valign="top">

**🔐 Users & groups**<br/>
Levels from read-only to manage, inherited through folders, groups, "who has access and why", encryption at rest.

</td>
</tr>
</table>

---

## 🚀 Quick start

```bash
curl -fsSLO https://raw.githubusercontent.com/Real-TTX/Matgate/main/docker-compose.simple.yml
docker compose -f docker-compose.simple.yml up -d
```

Open **http://localhost:8088**. On the first start a **setup wizard** creates your administrator account.
Then add your first connection and click it. Matgate **generates and keeps its own keys**, so there is
nothing to configure.

Three ready-made stacks are in this repo, all with prebuilt images:

| File | What you get |
|---|---|
| [`docker-compose.simple.yml`](docker-compose.simple.yml) | RDP, VNC and SSH through Matgate's own engine, files, native websites. **Without Guacamole**, nothing to configure |
| [`docker-compose.yml`](docker-compose.yml) | **Both engines** (a choice per connection), plus the usual options: own admin, HTTPS, home DNS, pinned keys |
| [`docker-compose.full.yml`](docker-compose.full.yml) | All of that **plus the browser farm** ("via Chromium / Firefox VNC" websites) |

| Image | Tag |
|---|---|
| `ghcr.io/real-ttx/matgate` | `latest`, a version such as `0.55.0`, or `sha-…` |
| `ghcr.io/real-ttx/matgate-browser-farm` | `latest` (optional) |

<details>
<summary><b>The whole <code>docker-compose.simple.yml</code></b></summary>

```yaml
name: matgate

services:
  # The single entrance on 8088; it also compresses what Matgate sends.
  edge:
    image: caddy:2
    depends_on: [matgate]
    ports:
      - "8088:8088"
    entrypoint:
      - /bin/sh
      - -c
      - |
        printf "%s\n" \
          ":8088 {" \
          "  encode zstd gzip" \
          "  reverse_proxy matgate:8080" \
          "}" > /tmp/Caddyfile && exec caddy run --config /tmp/Caddyfile --adapter caddyfile
    restart: unless-stopped

  matgate:
    image: ghcr.io/real-ttx/matgate:latest
    environment:
      # No Guacamole in this stack: every connection opens with Matgate's own engine.
      MATGATE_GUACAMOLE: "off"
    volumes:
      - ./data:/data
      - matgate-files:/files
      - matgate-secrets:/run/matgate-secrets
    extra_hosts:
      - "host.docker.internal:host-gateway"
    restart: unless-stopped

volumes:
  # The encryption keys. Back this up - without it, stored passwords cannot be decrypted.
  matgate-secrets:
  # Files exchanged with sessions. Point it at a path of your own to keep them elsewhere.
  matgate-files:
```

</details>

> [!TIP]
> Pin your keys once so they survive any redeploy - see [Pin your keys](#-pin-your-keys).

---

## ✨ Features

### 🖥️ Remote sessions

- **RDP, VNC and SSH in the browser.** Use Matgate's own engine or Guacamole, chosen per connection
  ([compare them](#-two-engines)).
- **RDP clipboard for text, pictures and files**, both ways. Ctrl+V puts files into the Explorer window that
  is open on the remote desktop. Copied and pasted inside the session, it stays the session's own clipboard -
  files, formatting and large tables included. Files copied there are never downloaded by themselves: a button
  (in the shell the clipboard button) lists them for download. Sound works, and the resolution **follows the
  window without reconnecting**.
- **The clipboard, for the session in front**: the status bar shows what is on this device's clipboard ("Picture ·
  PNG 1280×720", "Text · 42 characters") - only while there is something. A click (or the toolbar's clipboard
  button) opens a panel with a preview and what to do with it: a picture as a PNG or JPG file, as a picture or
  downloaded; text as text, typed, or as a TXT file, edited first; or something else typed in or picked. RDP and
  the agent's screen get files as real files on their clipboard, SSH in the shell's current folder (OSC 7; else
  the home) with the path typed, a Guacamole session through its drive.
- **Tabs** that you can drag, and **sessions that outlive the browser**. A reload, a lost network or a closed
  app finds the very same session again, on another device too.
- **Already open?** If you open a connection that already has a session somewhere, Matgate asks whether to
  *bring it here* or start a *new session*, so the same Windows user is not signed in twice.
- **Fastest response** quality: fewer colours (16 bit) and short buffers for the lowest latency.
- **Pop a session out** into a window of its own and hand it back with one click, handy on several monitors.
- **Real fullscreen** (safe-area aware on iPhone), clipboard sync and a compact status bar - a dot for the state, frames a second, latency (coloured) and data rate; a click shows frame time, picture, encoder and Matgate's own latency and a graph of the last minute (frames a second, latency, data rate; a small line of it in the bar), and switches the numbers into the picture - small (one line), medium (two) or large (two and the graph). It can be switched off under *Settings → Sessions*.
- **A scale instead of a resolution**: fit to window at 50 %, 100 %, 150 %, …
- **A password that is not stored** is asked for when connecting.

### 📱 On phones and tablets

- **Touchpad or direct touch**, pinch to zoom, two fingers to scroll.
- **Right click you can see**: hold a finger still and a ring fills up. When it is full, it is a right
  click. Choose hold, two-finger tap or both, how long to hold (short, medium, long) and whether the ring shows at all, under *Settings → Sessions → Touch*.
- **Select and drag with a finger**: tap, then touch again and hold - the left button stays down while the finger
  does, to select text or move a window (also after a double tap). Works on the touchpad and with direct touch.
- **A key bar of your own** under every session: Esc, Tab, Ctrl, Alt, the arrows and your own shortcuts.
- The **device keyboard** leaves the picture reachable. A swipe on the key bar or another control does not
  move the app around it. Nothing of the app is selected by accident.

### 🛰️ The Matgate agent

A small program on a machine that Matgate connects to, or that connects to Matgate (no open port
needed). [→ Agent documentation](agent/README.md)

- **The real screen** of a Windows or Linux machine (sign-in screen included) and a first version for macOS.
- **Microphone and game controllers** from the browser on Windows (Xbox 360 controller with rumble).
- **Programs in a terminal**, for example **Claude Code** or PowerShell, which keep running without a browser.
- **Shared folders** in the file manager, and a **tunnel** into the agent's network.
- **How busy the machine is**: CPU and RAM in the status bar, on a phone too. Click it for memory in
  MB/GB, swap and uptime.
- **Updates itself** through Matgate. The agent needs no internet access of its own.

### 📁 Files

- **SFTP, FTP and SMB**, with no extra privileges in the container.
- Upload, download, **zip / unzip**, copy, move, delete.
- **Between file tabs as in Explorer**: Ctrl+C in one tab, Ctrl+V in another, even between different
  connections. You can also drag rows onto a folder or a tab.
- **Preview** for images, video, audio, PDF and text.

### 🌐 Websites

- **Native** mode for internal admin UIs (router, NAS, hypervisor, …). Matgate fetches the pages, so the
  browser never talks to the device itself.
- **An address of its own** per website (`<label>.web.example.com`), for apps that no path proxy can show
  ([setup](#-websites-under-an-address-of-their-own)).
- **Name and password** in the connection, used for Basic auth and the Proxmox sign-in.
- **A built-in browser**: quick connect without an address opens a tab with an address bar.
- **Browser farm** (optional): the page opens in a real Chromium or Firefox and is streamed over VNC.

### 🗄️ Databases

- **SQL Server, MySQL / MariaDB and PostgreSQL** in one small **SQL studio**: an object explorer with
  databases, tables and views (columns, keys, indexes, foreign keys), procedures and functions, each with a
  menu - rows, a SELECT, **script as CREATE**, the structure.
- A real **SQL editor** (CodeMirror, served by Matgate itself): colours per server, **completion** of tables and
  columns, queries in tabs that are there again after a reload, run the **selection** (Ctrl+Enter / F5),
  **several results**, **cancel**, a **history**, and **export** of every row as CSV or JSON.
- Rows a page at a time, sorted by a column. **Read only** stays read only, in the editor too.
- A **table designer**: columns (type, NULL, default, primary key, identity), indexes and foreign keys - for a new
  table or one that is there. It shows the statements first and runs them when asked; on PostgreSQL and SQL Server
  all of them or none (one transaction).
- **Edit rows** in a table's data view: change a cell (or set it to NULL), add a row, remove one. The SQL preview
  shows the statements; saving runs them in one transaction, found by the primary key - if a row was changed or
  removed meanwhile, nothing is saved. Tables without a primary key, binary data and automatic numbers are not
  edited here.
- An **execution plan** (Plan, Ctrl+L) without running the statement: a tree of steps with each one's share of the
  cost, the most costly marked (PostgreSQL, SQL Server; MySQL/MariaDB as its table, full scans marked). On
  PostgreSQL also **with run times** - run inside a transaction that is rolled back.
- Also through **quick connect**, with nothing saved.

### 🗂️ Organizing & sharing

- A **side panel** with favorites, recently used, folders, places and shares, all searchable. A dot marks
  an open session.
- **Into other networks without a VPN on the gateway**: through an agent's tunnel or through a
  **WireGuard** peer (run by wireproxy, without any rights on the host).
- **Credentials** stored once and used in many connections, personal or shared by an administrator.
- **SSH keys** (OpenSSH, PEM or PuTTY `.ppk`) for SSH and SFTP.
- **Folders** with icons, per-user **favorites**, search across names, folders and hosts.
- **Drag to sort**: drag a connection in the side panel or on the start page to put it in **your own order**
  (nobody else's changes), or onto another folder to move it there (for whoever may edit it). Mouse on the
  whole row, a finger on its grip.
- **Workspaces**: bundles to share, with public links, password protection, shared text and file exchange.
- Live **network tools**: ping, DNS lookup, port check, download test.
- **Desktop app ThixGate**: a remote manager for Windows and macOS signs in through the browser (password, second
  factor, single sign-on as always, then *Allow ThixGate on this device*), shows the RDP, VNC and SSH connections
  you may work in – without passwords – and connects to them **through Matgate** with its own engine. A remote
  desktop whose password only Matgate knows, or that you may only watch, runs **as a session on Matgate** and its
  picture goes to the app. With the rights to, the app also creates, changes and deletes connections here (never a
  password). Each device is listed under *Settings → Security → Devices* and signed out there with one click.
- **Remote maintenance for ThixDesk and QuickDesk** (the *Desk-API v1*, [docs/thixdesk-plan.md](docs/thixdesk-plan.md)): a customer
  starts a small program that needs no installation (QuickDesk) and shows an ID; a supporter signs in with the app
  ThixDesk (the same browser sign-in as ThixGate, client_id=thixdesk), sees the waiting machines – the ones that started with
  *their own invitation*, every machine with the right *Remote maintenance: see all sessions* – and opens one. The
  password of a session is checked by the machine alone (the server never knows it), and the person at the machine is **always**
  asked first. Installed agents with *Connect* are listed too. QuickDesk can be switched on, off or limited to invitations
  under *Administration → Remote maintenance*, where the journal of the sessions is. Both sides connect outwards, so no port is opened.
  **QuickDesk without an app:** under *Administration → Remote maintenance → QuickDesk erstellen* (or `/desk/quick`) anybody signed in makes an invitation
  and loads the program for Windows or the Mac (Apple Silicon, Intel). There is **one** signed QuickDesk per system; the server only hands it out
  *renamed* – `QuickDesk_<code>.exe`, or a zip with `QuickDesk_<code>.app` –, the code being the server's address and the invitation (base64url of
  `{"v":1,"u":"https://desk.example.com","i":"K7Q2"}`), which QuickDesk reads from its own name. `GET /desk/quick/{invitation}/{windows|macos|macos-x64}` is open to
  whoever has the invitation's code (seven days) - **ten requests a minute per address, a good code or a wrong one (429)**, so that nobody can find a live invitation by trying. The program comes from the release feed `MATGATE_QUICKDESK_URL` (default:
  `https://github.com/Real-TTX/Matgate/releases/download/quickdesk-latest/` - this repository's public release, which ThixDesk's CI fills; an address, or a folder with `quickdesk.json` and the files), is checked
  against the manifest (sha256, size) once when it is kept in the data folder (`quickdesk/`), and is sent from there; the Mac zip gets its app folder renamed on the way, on the zip's bytes (nothing is unpacked or packed again, nothing is held in memory). The server's own address in the name is
  `MAT_PUBLIC_URL` where it is set, else the address of the request – it must be one the other computer can use (https; a name is shorter than 200 characters).
  **Watch or control, and one ID per PC** (step 10 of the plan): a supporter connects *view only* (picture and sound, nothing reaches the machine - the host program, this server and the agent of an installed device each drop the input) or *control* (the default); the person at the machine is asked with the mode named ("wants to **watch** your screen" / "wants to **control** your PC"), a watching viewer can *request control* (the person is asked again, default no) and the person can take it back at any time while the session goes on. Matgate's browser screen shows the mode (the pill *View only* / *Controlling*) and offers *Request control*, and *Administration → Remote maintenance* lists the running sessions with their mode and has a *Mode* column in the journal. A PC computes a key from its machine id and this server's address (`PcKey`, nothing is written to disk) and gets **the same Desk-ID every time** from this server (`desk-pcids.json`: only the hash of the key, the id and the last use); an id that nobody used for 90 days expires and is not given to another PC for a year (`desk-retired.json`: hashes only). A second host of the same PC is turned away with `409 id_in_use` while the first one is connected; the host program then takes a random ID for that start (`FixedIdBusy`). The entry of a PC is made when its host connects, not by the registration alone. `GET /app/api/desk/info` lists the features `viewmode` and `pcid`. 
![View only](docs/images/desk-mode-view.png) ![Controlling](docs/images/desk-mode-control.png)
  Endpoints: GET /app/api/desk/info, POST /api/desk/quick (10 a minute per address), /api/desk/attach,
  GET /app/api/desk/sessions, POST /app/api/desk/invites, /app/api/desk/{id}/screen, GET /desk/quick/{invitation}/{system}; the types are in Mat.Remote.Contracts/Desk, the server side in the library `Mat.Desk.Server` (`AddDeskServer` and `MapDeskApi` put it into a web application; what is kept goes through `IDeskStore`, the journal through `IDeskAudit`, people and installed devices through `IDeskDirectory` - Matgate answers all three with its data folder, its users and its rights, and MatDesk will with its own). The endpoints stay at the addresses they always had.

  **Permanent access from QuickDesk, devices per account, the administrator's overview** (step 11 of the plan): in a running, accepted QuickDesk session the supporter can *offer permanent access*; the person at the machine decides in a dialog of its own (default *Decline*, nothing happens without their yes), the server then issues a one-time permit (10 minutes, once, bound to the session, the PC's key and the supporter), and the installer - started with administrator rights, so the question of Windows or macOS is the second yes - trades it for a device of the **supporter's** account (origin *quickdesk*, the PC's fixed ID) and installs the agent as a service; the Programs list then says "Matgate Agent - Fernwartung durch <supporter> (<server>)", and a PC that is shared without anybody being asked shows a red frame and a bar while somebody looks. A device that is taken away on the server makes its agent remove itself. *Administration → Remote maintenance* has the setting *Permanent access from QuickDesk* (default on), *Devices per account* (default 25; it was ten) and a list of all devices with their origin and supporter. The features `unattended` and `quickdesk-unattended` of `GET /app/api/desk/info` say what a server does; the library `Mat.Desk.Server` does all of it for Matgate and MatDesk alike (the host program only answers where a device lives and whose it is).

  **Anonymous connections and relay nodes** (step 13 of the plan): when an administrator switches on *Anonymous connections* under *Administration → Remote maintenance* (default off), a viewer without an account reaches a QuickDesk host - QuickDesk or "share this PC", also one that started with an invitation - with its ID and password: `POST /api/desk/anonymous` (ten tries a minute per address, thirty an hour per ID) answers the session, the address of its socket (`…/r/{session}`) and a signed one-time ticket (Ed25519, 60 seconds). Never a device of the unattended access (`403 not_anonymous`), always the password and the question at the machine, which names the viewer "Anonym" and shows ANONYME VERBINDUNG / ANONYMOUS CONNECTION, and at most **15 minutes per connection** from the yes: the host and the server both end the session then (`screen.ended` with `time_limit`); connecting again asks the password and the question again. *Remote maintenance* lists running anonymous sessions with their end and can end them (*Beenden*); the journal names them with the address they came from. The screen of such a session runs on a **relay node** when one is healthy and the host can open a second socket there (a node is a web application with `AddDeskRelayNode`/`MapDeskRelayNode` from `Mat.Desk.Server` that reports to Matgate with its own key from `MATGATE_DESK_NODE_KEYS`), otherwise on Matgate itself over the host's attach socket. Signed-in viewers stay on Matgate. `GET /app/api/desk/info` lists `anonymous` while it is allowed and `relay` while a node is healthy.

### 🔐 Users & operation

- Local users with username, email and password, plus a **first-run setup wizard**. **Single sign-on** with MatIdentity and Microsoft Entra ID, with their groups mapped onto Matgate groups.
- **Permissions with levels and inheritance**: read only, connect, edit or manage - per connection, per folder (and everything below) or on all connections, for users and groups. Every connection and folder shows **who has access and why**.
- **Groups** with members; **read only** really is read only - screen and terminal only to watch, files and SQL only to read.
- Credentials **encrypted at rest** (AES-GCM). `/guacamole` sits behind the Matgate login.
- **One settings page** with sections. A save bar shows what is unsaved. Light, dark or system theme
  with your own colours.
- **English and German**, installable **PWA**.

---

## 📸 Screenshots

As in the picture at the top, every connection opens as a tab with its own toolbar (fullscreen, clipboard, display, keyboards, sound,
disconnect) and a status bar with tunnel state and latency. The side panel on the left lists everything
there is to open; a dot marks an open session.

<table>
<tr>
<td width="50%"><img src="docs/images/ssh.png" alt="An SSH terminal in the browser" /><br/><sub><b>SSH</b> in Matgate's own terminal</sub></td>
<td width="50%"><img src="docs/images/database.png" alt="The database browser" /><br/><sub><b>Databases</b>: tables, rows and your own SQL</sub></td>
</tr>
<tr>
<td><img src="docs/images/files.png" alt="The file manager" /><br/><sub><b>Files</b> over SFTP, FTP, SMB, WebDAV and the agent</sub></td>
<td><img src="docs/images/agent-system.png" alt="An agent's start page with CPU and RAM" /><br/><sub>An <b>agent</b>: screen, files, programs, and how busy it is</sub></td>
</tr>
<tr>
<td><img src="docs/images/quick-connect.png" alt="Quick connect" /><br/><sub><b>Quick connect</b>: a one-off session, nothing saved</sub></td>
<td><img src="docs/images/new-server.png" alt="Connection editor" /><br/><sub>The <b>connection editor</b>, one for every type</sub></td>
</tr>
<tr>
<td><img src="docs/images/settings.png" alt="Settings" /><br/><sub><b>Settings</b> in sections, here the touch right click</sub></td>
<td><img src="docs/images/login.png" alt="Sign in" /><br/><sub>One <b>sign-in</b> for everything</sub></td>
</tr>
</table>

### On a phone

<table>
<tr>
<td width="25%"><img src="docs/images/mobile-home.png" alt="Start page on a phone" /></td>
<td width="25%"><img src="docs/images/mobile-session.png" alt="A remote desktop on a phone" /></td>
<td width="25%"><img src="docs/images/mobile-side-panel.png" alt="The side panel as a sheet" /></td>
<td width="25%"><img src="docs/images/mobile-settings.png" alt="Settings on a phone" /></td>
</tr>
<tr>
<td align="center"><sub>Start page</sub></td>
<td align="center"><sub>Remote desktop</sub></td>
<td align="center"><sub>Side panel</sub></td>
<td align="center"><sub>Settings</sub></td>
</tr>
</table>

### The agent

<table>
<tr>
<td width="50%"><img src="docs/images/agent-overview-desktop.png" alt="An agent's start page in Matgate" /><br/><sub>An agent's <b>start page</b>: screen, terminals, folders</sub></td>
<td width="50%"><img src="docs/images/agent-setup-connection.png" alt="The agent's setup" /><br/><sub>The <b>setup</b> on Windows, Linux and macOS</sub></td>
</tr>
</table>

---

## 🔀 Two engines

Every RDP, VNC and SSH connection has an **Open as** setting:

| | **Matgate** (own engine) | **Guacamole** |
|---|---|---|
| RDP | Matgate's own RDP client (TLS, NLA with NTLM), the picture as H.264 decoded by the browser (WebCodecs) | guacd and the Guacamole client |
| RDP clipboard | text, pictures and **files**, both ways | text; files through the session's drive |
| RDP window size | follows the window without reconnecting (Display Control) | reconnects at the new size |
| RDP sound, drive | sound; no drive yet | the drive `Files` with the file areas |
| VNC | own client (VNC password, VeNCrypt, Apple Remote Desktop); text clipboard; resizes where the server can | guacd; per-session scale |
| SSH | in Matgate (SSH.NET, xterm.js); asks for a missing user or password; pasted files go to the home folder | Guacamole's terminal; files through its SFTP dialog |
| Needs | nothing, it is part of Matgate | the `guacd` and `guacamole` containers |

The engine a connection asks for is the one that opens it. If that engine is not installed, the other one
takes over, and the connection form says so. "Via Chromium / Firefox VNC" websites need Guacamole and the
browser farm. Matgate's own engine needs a browser with WebCodecs: a current Edge, Chrome, Firefox or
Safari.

Guacamole is still the way for what Matgate's RDP client does not do yet: a drive in the session, terminal
servers that hand out Remote Desktop licences, sign-in through Kerberos only, and servers that only know
the old RDP encryption or the CredSSP scheme from before 2018.

---

## ⚙️ Configuration

| Variable | Default | Meaning |
|---|---|---|
| `MATGATE_DATA_DIR` | `/data` | Persistent data directory inside the container |
| `MATGATE_ADMIN_USER` / `_PASSWORD` / `_EMAIL` | – | Create the admin unattended and skip the setup wizard |
| `MATGATE_GUACAMOLE` | on | `off` for a stack without Guacamole |
| `MATGATE_GUACAMOLE_JSON_SECRET_KEY` | auto | 32 hex characters for Guacamole JSON auth |
| `MATGATE_SECRET_KEY` | auto | 64 hex characters for the encryption of stored credentials |
| `MATGATE_REQUIRE_HTTPS` | `false` | Force HTTPS and secure cookies behind a TLS proxy |
| `MATGATE_WEBSITE_HOST` | – | Host names for websites, like `*.web.example.com` |
| `MATGATE_DNS_SERVER` / `MATGATE_DNS_SEARCH` | – | Your home DNS, so names like `nas` or `pc-terminal` resolve |
| `BrowserFarm__BaseUrl` | – | Where the optional browser farm lives, until it is set under Administration → Browser farm |
| `MAT_API_KEY` | – | The key of the platform API `/api/*` (MatOS sets it), see [On MatOS](#-on-matos) |
| `MAT_FRAME_ANCESTORS` | – | The origins that may show Matgate in a frame (MatOS's window), separated by spaces |
| `MATGATE_TERMINAL_HOST` | – | The machine of the **Terminal** app, reached over SSH (MatOS sets `host.docker.internal`); without it there is no Terminal |
| `MATGATE_TERMINAL_PORT` | `22` | Its SSH port |
| `MATGATE_DESK_NODE_KEYS` | – | The desk relay nodes that may report to this server, as `name=key` pairs separated by commas (`server1=secret1,server2=secret2`; a key speaks for its own node only, an entry without a name counts for nothing); without it every desk session runs on Matgate itself |

### 🧩 On MatOS

Matgate speaks the platform contract of the Mat apps (contract 2, [MatDesign](https://github.com/Real-TTX/MatDesign)
`docs/PLATFORM.md`, through a copy of its package in `Matgate/MatPlatform/`), so MatOS installs it from its store and
connects it by itself. None of it is needed on its own: without the variables Matgate is what it always was.

- **`GET /api`** describes Matgate (its tiles, links and what it adds to a home screen), **`GET /api/health`** says whether it
  is well (`ok`, or `degraded` without an engine for remote sessions), both without a sign-in; **`GET /api/state`** answers the
  numbers (connections by kind, open screens, users) with the key `MAT_API_KEY` in `X-Api-Key`.
- **Apps on the home screen that connect with one click**: Matgate itself, the **Terminal** (with `MATGATE_TERMINAL_HOST`) and
  three **focused views** of it - **SSH** (`/view/ssh`), **Remote Desktop** (`/view/rdp`) and **VNC** (`/view/vnc`) - each
  with a picture of its own (`/launcher/<kind>.svg`). A view is Matgate for one kind of connection, not a copy: the same
  connections, engine, stored credentials and rights. On the left the connections of that kind (search, favourites, recently
  used, folders), on the right the sessions as tabs, no menus of the gateway around it; on a phone the list first and then the
  session over the whole screen. Its tabs are its own, kept apart from the start page's.
  - **SSH, Remote Desktop and VNC** open their view with the quick connect of their kind already open and the cursor in the
    host (`/view/ssh?quick=1`): click the icon, type the host, Enter. SSH needs no user name or password there - the terminal
    asks `login as:` and the password. Closing the dialog leaves the view with the saved connections. Without the right to
    connect quickly the view opens as it is.
  - **Terminal** (`/view/terminal`) opens a shell on the machine Matgate runs on at once: SSH to `MATGATE_TERMINAL_HOST`
    (`MATGATE_TERMINAL_PORT`, 22), named *Terminal*, the login asked in the terminal. The address comes only from the variable;
    each user has one such connection, stored nowhere, that comes back with the tabs. It needs the right to connect quickly
    (else the view says so); *Open terminal* starts another once the tab is closed. Without the variable there is no Terminal
    app and no `/view/terminal`.
  - The menu of each icon: *Saved connections* (the view), *New saved connection* (`?new=1`) and *All of Matgate*; Matgate's
    own menu has the Terminal, SSH, Remote Desktop and VNC. Administrators get a tile with the open screens and the
    connections by kind.
- **The window of MatOS**: with `MAT_FRAME_ANCESTORS` Matgate may be shown in it. In a frame of another app Matgate stays a
  whole page with its own header; only its own tabs hide theirs.
- **The one sign-in**: MatOS binds MatIdentity and hands Matgate the `MATIDENTITY_*` variables below. Then those hold for
  MatIdentity whatever *Administration → Sign-in* saved (the card shows them, not to be changed), and the sign-in page goes
  straight on to MatIdentity - a person comes from MatOS signed in. `/login?local=1` is the way in with a password,
  as always; after signing out the page stays. What was saved for MatIdentity holds again once the variables are gone.
- **MatIdentity decides, also later**: bound by MatOS (which registers Matgate there with the roles of its `/api`), MatIdentity's
  role `admin` or `user` is followed at every sign-in (the last administrator stays one). MatIdentity set up by hand under
  *Administration → Sign-in* leaves the rights to Matgate's groups, as before.
  A session that came from MatIdentity:
  - ends at once when MatIdentity says so (back-channel logout, `POST /signout-backchannel`: *sign out everywhere*, a
    disabled account, access taken away). At that moment:
    - its open terminals and remote screens close;
    - the sessions it left running for the browser to come back to end, those of that session (sid) or person (sub) only;
    - the person's websites under host names of their own close. They are shared by all of the person's sessions; another
      session opens them anew with its next tab.
  - bound by MatOS, it also lasts at most twelve hours and does not slide; then it goes through MatIdentity again, unseen
    while MatIdentity's own session holds, and access and role are read anew. At that moment its open connections close and
    the websites it opened end with it. What it left running for the browser can be taken back only after that new sign-in.
    Set up by hand, a session keeps the usual 30 days (sliding), as before;
  - stays all of this when its cookie is issued anew (another language, theme or name).

  Signing out in Matgate ends the session at MatIdentity too (end-session, back through `/signout-callback-oidc`). `/api/*`
  takes MatIdentity's tokens for Matgate's client as well as the key.
- **A view's menu** (the dots at the end of its tab row) has the theme, the whole of Matgate and signing out.
- Websites under host names of their own get no frame headers of `MAT_FRAME_ANCESTORS`: they are framed by Matgate's page.
- The catalog entry for MatOS is [`docs/matos/matgate.yml`](docs/matos/matgate.yml): Matgate alone, its own engine, no
  Guacamole, and the Terminal on the host (`MATGATE_TERMINAL_HOST: host.docker.internal`, mapped to the host by its
  `extra_hosts`; the host needs an SSH server).

### 🪪 Single sign-on

Both are optional and can be on at the same time. The sign-in page then has a button for each. Set them up in
**Administration → Sign-in**: per service a switch, its fields (the client secret is stored encrypted), the
redirect URI to copy and **Check the connection**. A change applies at once, without a restart. Until saved
there, these environment variables do the same (a stack set up that way keeps working):

| Variable | Meaning |
|---|---|
| `MATIDENTITY_AUTHORITY` / `_CLIENT_ID` / `_CLIENT_SECRET` | Sign in with **MatIdentity**. Redirect URI: `https://<matgate>/signin-oidc` |
| `MATIDENTITY_INTERNAL_URL` | Where Matgate itself reaches MatIdentity, when that is not the public address (a container next to it) |
| `MATGATE_ENTRA_TENANT_ID` / `_CLIENT_ID` / `_CLIENT_SECRET` | Sign in with **Microsoft Entra ID**. Redirect URI: `https://<matgate>/signin-entra` |
| `MATGATE_SSO_ONLY` | `true` hides the password form; `/login?local=1` still shows it, as the way in when the service is down |

- **Someone new** gets a Matgate user on the first sign-in, with **no rights**. Those come from groups.
- **An existing user** with the same e-mail address is linked only after **its password** has been entered
  once. The address alone does not prove that it is the same person.
- **Groups**: under Administration → Sign-in, *Groups of the services* lists every group (or app role) a
  service named at a sign-in. Each gets a name there (Entra sends object IDs) and the Matgate group that stands
  for it; whoever signed in before is sorted in at once. At every sign-in the user is put into the linked groups
  the service names, and taken out of those it no longer names.
- **MatIdentity** sends the groups when *Send the person's groups to the app* is ticked on the app's access
  page.
- **Entra** sends them once the app registration has a *groups claim* (Token configuration); the Entra card
  lists the steps of the registration. App roles count as well, as `entra:<role>`, and arrive with their name.
  With more than 200 groups Entra sends none: Matgate then leaves the user's groups as they were and says so on
  the user page and the Sign-in page. Choose *Groups assigned to the application* there.
- A second factor is the service's business. Matgate's own TOTP applies to its password sign-in.

### 🔑 Pin your keys

On the first start Matgate puts two keys into the `matgate-secrets` volume:

- `master.key` encrypts stored passwords **at rest**.
- `guac.key` signs the Guacamole session tokens and **must match** between `matgate` and `guacamole`.

If that volume is lost, new keys are made and the **stored passwords can no longer be decrypted**. Pin the
current keys into a `.env` next to the compose file, once:

```bash
docker exec matgate-matgate-1 sh -c \
  'printf "MATGATE_GUACAMOLE_JSON_SECRET_KEY=%s\nMATGATE_SECRET_KEY=%s\n" \
   "$(cat /run/matgate-secrets/guac.key)" "$(cat /run/matgate-secrets/master.key)"' >> .env

docker compose up -d
```

From then on the keys come from `.env` and are never made again.

### 🌍 Websites under an address of their own

A native website can be shown in two ways.

**Under a path of Matgate's address** (`https://matgate.example.com/website/<id>/…/proxy/`) works with
nothing but Matgate's own host name. Matgate rewrites every address in the pages. That is enough for pages
that only link to themselves. It cannot work for apps that read their own address or send the browser to
`/login` at the root. UniFi is one of those.

**Under a host name of its own** (`https://<label>.web.example.com/`) the website keeps its own paths,
cookies and storage, and nothing has to be rewritten. Its scripts also run outside Matgate's origin. It
needs three things, once, for all websites:

1. A **wildcard DNS** record that points where Matgate's own name points: `*.web.example.com`.
2. A **certificate** for that wildcard and **one route in your reverse proxy** that sends those names to
   Matgate with the host name unchanged.
3. `MATGATE_WEBSITE_HOST=*.web.example.com`. Matgate puts a 20-character label where the `*` is.
   `web-*.example.com` works too, and so does `*.example.com` if your wildcard already catches everything.

The names must belong to the **same site** as Matgate (the same registered domain), because browsers only
keep cookies for a framed page within one site. If they do not, Matgate falls back to the path. Locally,
`*.mg.localhost` with Matgate opened as `http://mg.localhost:8088` works without any DNS.

Access is checked per host: the label names the user and the connection, and a cookie for that host name
(handed out against a one-time ticket) proves the browser is that user's. Signing out, deleting the
connection or switching the account off closes the address. A connection can also ask for the path
explicitly ("Open under Matgate's own address").

---

## 💾 Data & files

Everything Matgate keeps lives under the data directory (`./data`, mounted at `/data`):

```
/data
├─ users.json               users, roles, favorites
├─ groups.json              groups and their members
├─ grants.json              who may do what: users and groups on connections, folders, everything
├─ folders.json             folders (also empty ones), and which of them do not inherit
├─ servers.json             connections and folders
├─ workspaces.json          workspaces and share settings
├─ app-devices.json         devices of the desktop apps (ThixGate, ThixDesk): only the hash of each token
├─ desk-invites.json        invitations for QuickDesk (seven days), who made them
├─ desk-devices.json        the fixed Desk ID of each installed agent
├─ desk-settings.json       QuickDesk on / off / only with an invitation, the name apps show, anonymous connections
├─ desk-ticket.key          the key the tickets of anonymous desk sessions are signed with (made when first needed)
├─ quickdesk/               the QuickDesk programs of the release, checked and kept (one per system)
├─ desk-log.json            the last 500 desk sessions (who, which machine, when, the answer at the machine)
├─ guacamole.properties     generated Guacamole config
└─ user-mapping.xml         generated Guacamole mapping (no cleartext credentials)
```

Files exchanged with sessions have their own volume (`matgate-files`):

```
/files
├─ global/                  shared by everyone who is allowed in
├─ connection/<id>/         one connection, shared by everyone who may open it
├─ user/<id>/               private to one user, the same in every session
└─ session/<id>/            one session: what the session sees as its drive
```

An RDP session through Guacamole gets a drive named **Matgate** with the areas the user may use, next to a
`Session` folder for this sitting alone. An admin hands out each area per user under *Administration →
Users*. There is no read-only in between on purpose: one system user serves the drive to every session, so
the filesystem cannot tell two Matgate users apart.

- **Changes take effect on the next connect.** A running session keeps what it was given.
- **Quick connect gets `Session` only**, because its target host is typed in at connect time.
- The areas are mounted **into the remote machine**. Anyone else with a session on that machine can reach
  them. That is how drive redirection works on any gateway.

The shipped compose files give the volume to `matgate` and `guacd` at the same path. If a compose file of
your own skips that, nothing breaks: Guacamole sessions fall back to the `Session` folder alone. Session
folders are cleaned up on their own.

> [!IMPORTANT]
> The encryption keys live **outside** `./data`, in the `matgate-secrets` volume, so a stolen backup of
> `./data` cannot decrypt your passwords. Back up **both**, or pin the keys in `.env`.

### Permissions

Who may use a shared connection is decided by **entries**: a user or a group gets a **level** on one
connection, on a **folder** or on **all connections**.

| Level | Allows |
|---|---|
| **Read only** | open it, change nothing: screen and terminal only to watch, files and databases only to read |
| **Connect** | open it and work in it |
| **Edit** | also change the connection itself (address, login, folder) |
| **Manage** | also decide who else may, and delete it |

- **Inheritance**: an entry on a folder holds for everything in it and below, also what is filed there
  later. A folder can **stop inheriting**: then only what is given on it and below holds there.
- There is no "deny": the **highest** level that reaches someone counts.
- **Administration → Connections** is a tree like the side panel: all connections, folders and subfolders, the
  connections in them (or, switched to **List**, one table to search and sort). Beside it what is chosen: a
  folder (its content, a connection or subfolder in it, edit, dissolve), a connection (overview, connect, edit,
  delete) or all connections - each with its **access**: the entries (the level changed and saved at once, a row
  to add one, the switch "inherit from above") and **who has access in the end, with every reason**. "Access
  ..." in the side panel's right-click menu leads there as well.
- **Administration → Users** and **→ Groups** work the same way: a list to search on the left, the chosen one
  beside it. A user shows how they sign in (password, SSO, two-factor), their groups (put in and taken out
  right there) and **what they may use**, each with the reason. A group shows its members (added and removed
  right there), the SSO groups it stands for, and **what it may do** - entries on all connections, folders or
  single connections, the level changed and saved at once. `/admin/users` is still the table of every user.
- **Administration → Workspaces** too: the list shows how long each share is still open (or that it expired);
  the chosen one has its public link to copy, the facts (password, uploads, owner, folder) and, right there,
  open, edit, log, delete, **extend** by 1, 7 or 30 days and **end the public access now**. "List" is the table.
- **Administration → Browser farm** is there for every admin: the farm switched on and off, its address, the
  host for VNC and a token (stored encrypted), with "Check the connection" - saved, it applies at once. With a
  farm: its places as tiles (free, or in use by whom), the counts, the number of places and the resolution, the
  sessions running (each can be ended) and the ones before.
- **Signs**: a connection is shown by its mark alone, in the protocol's colour - the Windows window for RDP,
  the prompt for SSH, a cylinder with PG / My / MS for a database, and for an agent the system it last said it
  runs on (Windows, Linux, macOS). Windows, Linux and Apple can also be chosen as a connection's own icon.
- **On a phone** the start page is a list: one row per connection, a tap connects, "⋮" holds the rest (favourite,
  settings, access, copy the address). Quick connect and the folders are chips instead of tiles.
- **Read only on a database** runs one reading statement at a time inside a read-only transaction that is
  rolled back. A database login that cannot write is still the safest answer.
- Roles on the user: `Admin` (everything), `Manage servers` (edits every shared connection, makes shared
  folders), `Create own servers` (personal connections), `Quick connect`.
- **Personal** connections belong to their user alone (and the admins, for support).
- Access kept before 0.41.0 (all connections, single connections, group folders) is moved into entries on
  the first start, without anyone getting more or less.

---

## 🛠️ How it's built

| Part | Technology |
|---|---|
| Server | **ASP.NET Core (.NET 10)**, server-rendered HTML, the client is **plain JavaScript** with no build step |
| RDP / VNC | Matgate's own clients in C# (`Matgate/Display`), written from Microsoft's and the RFB specification, encoded as H.264 with OpenH264, decoded by the browser with WebCodecs |
| SSH | in-process with SSH.NET, shown in xterm.js |
| Guacamole | Matgate mints short-lived, encrypted auth tokens per launch |
| Files | in-process **SFTP** (SSH.NET), **FTP** (FluentFTP), **SMB** (SMBLibrary) |
| Desk-API | Mat.Remote.Contracts/Desk (the shared types), Mat.Desk.Server (the server side as a library for Matgate and MatDesk: DeskRegistry ids and invitations, DeskService, DeskRelay the handshake between viewer and host, AppDeviceStore the tokens of apps, QuickDeskFiles the QuickDesk program renamed, the throttles, AgentLink the connection of a host, DeskAnonymous the anonymous viewers, Nodes/ the tickets, the coordinator's node registry and the relay node, `MapDeskApi` the ways), Services/DeskJsonStore + MatgateDesk (Matgate's files, users and rights for it), Web/EndpointMapping.Desk.cs (Matgate's pages and settings form) |
| Agent | one Avalonia program for Windows, Linux and macOS ([details](agent/README.md)) |
| Browser farm | a small Python control API over a pool of `Xvfb + x11vnc + browser` slots, no Docker socket |
| Storage | JSON files; passwords encrypted with AES-GCM |

### Development

```bash
docker compose up --build -d                     # build this checkout and run it
dotnet build Matgate/Matgate.csproj              # build without Docker
```

The end-to-end tests drive a real browser against a separate test stack - see [tests/README.md](tests/README.md).
GitHub Actions builds and publishes the images on pushes and tags (amd64 and arm64), and the agent for every
system.

---

<div align="center">

Matgate is actively developed and licensed under the [MIT License](LICENSE).

</div>
