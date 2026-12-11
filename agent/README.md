<div align="center">

<img src="../docs/images/logo.png" width="88" alt="Matgate" />

# Matgate agent

**The machine itself, in a Matgate tab: its screen, its programs, its folders.**

Windows · Linux · macOS - one self-contained file, updated by Matgate.

**[Install](#-installing-it)** ·
**[Linux & macOS](#-linux-and-macos)** ·
**[The screen](#%EF%B8%8F-the-screen)** ·
**[Configuration](#%EF%B8%8F-configuration)** ·
**[Desk device](#%EF%B8%8F-as-a-device-for-a-desk-server-thixdesk-unbeaufsichtigter-zugriff)** ·
**[Security](#-security)** ·
**[← Matgate](../README.md)**

<br/>

<img src="../docs/images/agent-overview-desktop.png" alt="An agent's start page in Matgate" />

</div>

---

A small program on a machine that Matgate connects to, like an RDP server: host, port and a password (the
agent's token). It can also connect to Matgate itself, so no port has to be open. The agent says what the
machine offers, and Matgate shows exactly that.

| | What it does |
|---|---|
| 🖥️ **Screen** | the machine's real desktop in the browser, as if sitting in front of it ([details](#%EF%B8%8F-the-screen)) |
| ⌨️ **Terminals** | programs in a browser tab, e.g. **Claude Code** or PowerShell. They keep running when the tab closes; the agent overview lists them with *Fortsetzen* and *Beenden*. Claude Code also offers "Letzte Unterhaltung fortsetzen" (`--continue`) and "Unterhaltung auswählen" (`--resume`) |
| 📁 **Files** | the configured folders in Matgate's file manager: browse, upload, download, create, delete, copy between places |
| 🔀 **Tunnel** | Matgate reaches other machines in this machine's network through the agent ([details](#-the-tunnel)) |
| 📊 **How busy it is** | CPU and RAM in Matgate's status bar while one of the machine's tabs is in front; a click shows memory in MB/GB, swap (Linux) and uptime |
| 🔄 **Updates** | Matgate brings new versions; the agent needs no internet access ([details](#-updates)) |

### What runs where

| | Windows | Linux | macOS |
|---|:---:|:---:|:---:|
| Files, terminals, tunnel, updates | ✅ | ✅ | ✅ |
| Screen | ✅ | ✅ X11 (not Wayland yet) | 🧪 not yet on a real Mac |
| Resolution follows the window | ✅ | ✅ | 🧪 |
| List of windows, one as the picture | ✅ | ✅ | 🧪 |
| Sign-in and lock screen | ✅ as a system service | ✅ | 🧪 the sign-in window |
| Sound from the machine | ✅ | – | 🧪 macOS 13 or later |
| Microphone and game controllers from the browser | ✅ | – | – |
| Clipboard | text, pictures, files | text out; text, pictures, files in | text |
| CPU / RAM in the status bar | ✅ | ✅ | – |
| Setup window and tray icon | ✅ | ✅ | ✅, also as an app on a disk image |

macOS is built by the CI and has been tested on GitHub's macOS runner, not yet on a real Mac.

## 🖥️ The screen

What the monitor shows, in a tab of Matgate - like AnyDesk rather than RDP: it is the real desktop of
the signed-in user, not a session of its own, so whoever sits at the machine sees the same. In Matgate it
behaves like an RDP session: the same session toolbar (fullscreen, pointer mode, right click, keyboards,
resolution, sound, paste, Ctrl+Alt+Del, disconnect), the same status bar - the page has no bar of its own
there (it only shows one when opened on its own, outside Matgate).

- **Picture:** DXGI desktop duplication (only changed pictures are captured), encoded as H.264 in
  low-latency mode (baseline profile, no B-frames, one picture in, one out) and decoded by the browser
  itself (WebCodecs) onto a canvas. The encoder is the graphics card's (NVIDIA, AMD, Intel - through Media
  Foundation, asynchronous, so a finished picture leaves the moment it is done) and Windows' software
  encoder where there is none or it fails. Up to 60 pictures a second ("Flüssig"), 30 or 20 to save data.
  At most three pictures are on the way: a slow network gets fewer pictures, never older ones. When the
  screen stands still the last picture is sent once or twice more, sharper.
- **Microphone:** the microphone of the device in front of the browser, as a microphone of the machine
  (the toolbar's microphone button). A program cannot *be* a microphone in Windows - that takes a driver -,
  so the agent plays the voice into the playback end of a **virtual audio cable** (VB-CABLE, VoiceMeeter,
  Steam's streaming microphone): what is played there comes out of the cable's other end, which every
  program can pick as its microphone. Without such a cable the button says what is missing. Opus where
  the browser encodes it (48 kHz mono, 20 ms packets), plain samples otherwise. See `Microphone` below;
  `matgate-agent screen-probe --microphone` tells where the voice would go on this machine.
- **Game controllers:** a controller connected to the device in front of the browser is an **Xbox 360
  controller on the machine** - up to four, with rumble on the way back. That takes the
  [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases) driver (the virtual gamepad bus most
  remote-play tools use); the agent speaks to it directly. Without it the page says so when a controller
  is connected. `matgate-agent screen-probe --gamepad [--plug]` tells whether the driver is there (and
  plugs a controller in for three seconds).
- **Resolution - only when asked for:** the machine keeps its resolution by default; "An Fenster anpassen"
  only scales the picture. "Auflösung des PCs anpassen" (a choice of its own) sets the monitor to the largest
  mode that fits the picture area of the browser, and follows the window when the person resizes it - not when
  the picture area shrinks by itself: never within 5 s of its own change, never back to the size it set last,
  at most once per session to a smaller one (otherwise a browser on the monitor it shows would chase it down to
  800 x 600). A mode can also be picked by hand. Changing one of several monitors writes all of them with their
  places and applies them at once, so the others stay where they are. The change is temporary: when the viewer
  leaves - however it leaves (socket gone, another viewer, an update, the program ending) - the monitor gets
  its own mode back; a process that could not (killed, crashed) leaves `display-changed-<pid>.json` and the
  next one puts it back - the service, when it starts with such a file left, starts a screen helper at once just
  for that (an update ends the helper hard). Every change and every putting back is in the agent's log. A size
  goes out as the person's (`fitUser`) only when the browser window itself was resized or moved to another
  screen; a picture area that changed by itself (a bar, the keyboard) is left to the agent's guard.
- **The viewer at the PC it shows:** the page puts a random mark into its window title; the agent finds that
  window on its desktop (at once and every 3 s) and says so (`screen.self`). The page then sends no input and
  says why until the person clicks "Trotzdem steuern", "auto" changes nothing for the rest of the session, and
  another monitor is shown where there is one (docs/thixdesk-plan.md, Desk-API "Selbstansicht").
- **Full screen:** Matgate's own, as for RDP - the picture takes the whole screen, the toolbar slides away
  and comes back through the handle at the top. The browser then also hands over keys it otherwise keeps for
  itself (Esc, Alt+Tab, the Windows key; holding Esc leaves full screen).
- **Statistics:** pictures per second and the round trip (agent -> browser -> acknowledgement) in the bar;
  the tooltip adds data rate, time per picture on the machine and which encoder works.
- **Mouse pointer:** the machine's cursor shape becomes the browser's cursor, so it moves without waiting
  for a picture.
- **Keyboard:** keys travel as key positions (scan codes) and the machine's layout applies - a German
  keyboard in front of a German Windows types what is on its keys, AltGr included. Nothing stays pressed
  when the page loses the keyboard. In full screen the browser also passes on keys it otherwise keeps.
- **Sound:** what the machine plays (WASAPI loopback), as Opus where the browser can decode it, else PCM.
  Starts with the first click into the picture (browsers want one); the speaker button switches it.
- **Clipboard, both ways:** Ctrl+V with text, a picture or files on this device's clipboard puts them on
  the machine's clipboard (files as real files, as Explorer copies them) and presses Ctrl+V there - so
  files land in the folder that is open on the machine. Text and pictures copied on the machine land on
  this device's clipboard; files copied there are offered for download (a browser cannot put files on a
  clipboard).
- **Several monitors:** the primary monitor unless one is chosen (the list comes primary-first); a choice in the
  bar with a "next monitor" button and Ctrl+Alt+Shift+→/←; the list follows when a monitor comes, goes or
  changes (`screen.monitors`).
  Moves carry the picture size they were computed for (`w`/`h`), so they land right after a change of
  resolution too.
- **Windows:** a list of the machine's windows in the bar (what Alt+Tab offers there) - picking one brings it
  to the front, a minimised one comes back first. With "show the chosen window only" that window is the whole
  picture and stays it wherever it is moved or resized; the mouse then moves inside it. What covers the window
  on the machine covers it in the picture too - it is the window's place on the monitor that is shown.
  `matgate-agent screen-probe --windows` lists what would be offered (programs and sizes, no titles).
- **Ctrl+Alt+Del:** a button in the bar (and in a phone's key bar) - for the sign-in screen and the lock
  screen, when the agent runs as a system service.
- **Phone and tablet:** the pointer mode of the toolbar, shared with RDP sessions. *Touchpad* (a phone's
  default): the screen is one large trackpad - a finger moves the cursor on from where it is (faster when
  quicker), a tap clicks there, tap and then touch again to drag, two fingers tapped are the right button,
  two fingers moving scroll; zoomed in, the picture follows the cursor. *Direct touch* (a tablet's default):
  a tap clicks where the finger is, a long press is the right button, a moving finger drags. Pinching zooms
  in both. While a finger is held still a ring fills (under the finger, or at the cursor on the touchpad):
  full, it is a right click. Settings -> Sessions -> Touch chooses hold, two-finger tap or both, and how long
  holding takes. The keyboard buttons open the device's keyboard or the key bar - the user's own buttons
  (Account -> Key bar; by default Esc, Tab, Ctrl, Alt, Windows, Del, the arrows, Ctrl+C, Ctrl+V and
  Ctrl+Alt+Del). A letter typed while Ctrl, Alt or the Windows key is held is pressed as the key it sits on in
  the machine's keyboard layout, so it is a shortcut there.
- **One viewer at a time:** a second window takes the screen over; the first says so and can take it back.

Where it works depends on how the agent runs:

| | as the signed-in user | as a system service |
|---|---|---|
| desktop of whoever is signed in | yes | yes |
| nobody signed in: the sign-in screen | - (the agent is not running) | yes |
| lock screen, UAC prompts | no - the page says so and continues afterwards | yes |
| windows that run as administrator | shown, but they take no input | yes |
| Ctrl+Alt+Del | no | yes |

As a system service (LocalSystem, session 0, no screen of its own) the agent starts a helper as SYSTEM in
the session the monitor shows - the console; when nobody is signed in there but exactly one remote desktop
session has somebody in it, that session (the viewer is told: `sessionKind: "rdp"`) - and follows it from desktop to desktop (sign-in, lock screen, UAC); when the
monitor shows another session - someone signs out, the sign-in screen gives way to a desktop - a new helper
takes over there and the picture comes back by itself. Programs in a terminal still run as the person who is
signed in, through a second helper with their token in their session: Claude Code keeps their login, as in
user mode. While nobody is signed in, programs cannot start (the screen can).

It can be switched off in the setup ("Bildschirm") or with `"Screen": false`.

`matgate-agent screen-probe` captures and encodes for three seconds and prints the numbers (frames, sizes,
milliseconds per picture) - whether and how fast a machine can share its screen. The picture itself is not
kept.

## 🐧 Linux and macOS

The same agent, as the system's own service - the way it is a LocalSystem service on Windows: it starts
with the machine, before and without anyone signing in. It offers the **shared folders**, **programs in a
terminal** and the **screen** (see "The screen on Linux" and "The screen on a Mac" below - no Mac has been
operated through the Mac's yet).

**On a Mac with a window (optional):** `matgate-agent-osx-arm64.dmg` (Apple chip) or `matgate-agent-osx-x64.dmg`
(Intel) from the same release - open it and double-click **Matgate Agent**: the setup window (install, change
the settings, update). **Matgate Agent entfernen** on the same disk image removes it again. The app is not
notarised by Apple (that needs a paid developer account): the first time, macOS refuses it - System Settings >
Privacy & Security > **Open Anyway**. The agent in the app is the very program that is downloaded below; the
setup copies it to the same place. Built by `agent/macos/make-app.sh` in the CI.

```sh
curl -fsSL -o matgate-agent https://github.com/Real-TTX/Matgate/releases/download/agent-latest/matgate-agent-linux-x64
chmod +x matgate-agent && sudo ./matgate-agent setup
```

Programs for `linux-x64`, `linux-arm64`, `osx-arm64` and `osx-x64`, one self-contained file each. The
setup prints host, port, connection password and the certificate's fingerprint for Matgate.

| | Linux | macOS |
|---|---|---|
| Program | `/opt/matgate-agent/matgate-agent` | `/usr/local/lib/matgate-agent/matgate-agent` |
| Settings (root only) | `/etc/matgate-agent/` | `/Library/Application Support/Matgate Agent/` |
| Service | systemd unit `matgate-agent.service`, as root | LaunchDaemon `com.matgate.agent`, as root |

- `sudo matgate-agent setup [--port 7488] [--root Name=/path ...] [--user name] [--no-claude] [--shell]
  [--no-auto-update] [--tunnel|--no-tunnel] [--matgate-url url] [--logo picture|--no-logo] [--dry-run]` -
  again any time to change something; token and certificate stay.
- `sudo matgate-agent uninstall [--keep-config]`, `sudo matgate-agent start|stop|restart`,
  `matgate-agent status`.
- **Who programs run as:** the service is root, a program in a terminal is not - it runs as the user of
  `--user` (by default whoever called `sudo`; `RunAs` in the settings), with that user's rights, home
  folder and shell. The agent does the change of user itself: `su` would take the terminal away from the
  program, and Ctrl+C would end everything.
- **The screen on Linux** is the machine's X display, with mouse, keyboard and the clipboard - the sign-in
  screen of the display manager as well as the desktop of whoever is signed in. The service has no display
  of its own; as root it finds the X server the monitor shows (its process, its display, the file with its
  key, the virtual terminal) and looks at it through a helper process that belongs to that display. When
  somebody signs in or out the X server changes, the helper ends with the old one and a new one shows the
  new one - the viewer stays. It needs X11's client libraries and the H.264 encoder OpenH264 from the
  distribution (Debian/Ubuntu: `apt install libx11-6 libxext6 libxfixes3 libxtst6 libxdamage1 libxrandr2` and
  `libopenh264-7` or, on the newer ones, `libopenh264-8`; Fedora: `dnf install openh264`); what is missing, the agent's log says at the start, and
  `sudo matgate-agent screen-probe` says which display it would show and whether a picture comes out.
  **Not yet:** a desktop on **Wayland** (the agent says so when the screen is opened - choose an Xorg
  session at the sign-in screen, or set `WaylandEnable=false` in GDM), the machine's sound, the browser's
  microphone and controllers. Copying from the machine brings text; pasting to it takes text, pictures and
  files. A machine without any X server (a server without a desktop) has no screen to show.
- **The screen on a Mac:** the picture of the monitor (CoreGraphics), H.264 from the Mac's own encoder
  (VideoToolbox), mouse and keys as the system's own events (Ctrl is Control, Alt is Option, the Windows key
  is Command; pasting presses Command+V), text on the clipboard in both directions. Like on Windows:
  - **the resolution follows the window** ("Fit to window"): the largest of the monitor's modes that fits,
    Retina modes included - of the modes with the pixels asked for the one with the text size the monitor
    had, so the desktop does not suddenly get huge or tiny. The mode belongs to the agent's helper: the
    viewer leaving puts the system's setting back, and so does macOS when the helper ends.
  - **the windows as a list** (as the Dock knows them; minimised ones too), brought to the front through the
    accessibility API, and one of them as the whole picture.
  - **the sound** of every program, from ScreenCaptureKit (macOS 13 or later), Opus or PCM as on Windows.
  The service starts a helper in the session of whoever is signed in at the screen (`launchctl asuser`).
  **The sign-in window** belongs to nobody's session: there a LaunchAgent macOS starts in that window's own
  session (`LimitLoadToSessionType LoginWindow`, `matgate-agent login-window`) waits on a socket only root
  may open and starts the helper when the service asks (`Unix/Screen/MacLoginWindow.cs`). macOS loads it the
  next time it shows the sign-in window - right after installing, after the next restart or sign-out.
  **macOS asks a person for two permissions**, for the program `/usr/local/lib/matgate-agent/matgate-agent`:
  **Screen & System Audio Recording** (picture and sound; "Screen Recording" before macOS 15) and
  **Accessibility** (mouse, keys, windows). The agent asks for both right after it starts, on the screen of
  whoever is signed in - switch them on under System Settings > Privacy & Security. Without the first one
  Matgate shows the way there instead of a picture; without the second the picture comes and Matgate says
  that mouse and keys are blocked. **The permissions stay over updates:** macOS binds them to the program's
  signature, and the agent signs itself on each Mac with a certificate of its own - made at the first
  installation, kept in a keychain in the settings folder (root only), the key never leaves the Mac; the
  setup and every update sign the new program with it (`Unix/MacSigning.cs`). Should that fail, the program
  stays as it came and macOS asks again after that update. Recent macOS versions also ask every month
  whether the recording may go on - Apple's rule for every program that records the screen.
  `sudo matgate-agent screen-probe [--windows] [--display] [--audio] [--login-window]` says what the agent
  sees and is allowed, and tries the list of windows, another mode, the sound and the way to the sign-in
  window's helper. **What is known:** GitHub's macOS 26 runner captures, encodes, lists and switches in the
  CI (the probe's notices). **What is not:** a Mac operated through Matgate from beginning to end, the
  permissions as a person grants them and whether they survive an update, the sign-in window itself, a
  Retina display, more than one monitor, an Intel Mac. **Not:** the pointer's real shape (an arrow is
  shown), the browser's microphone (needs a virtual audio device on the Mac) and controllers (macOS allows
  virtual controllers only with a permission from Apple), pictures and files on the clipboard.
- **Terminals** are real pseudo terminals (window size, Ctrl+C, colours); a session keeps running without
  a browser, as on Windows. The default programs are Claude Code (`claude`) and, switched off, a login
  shell (`$SHELL -l`).
- **Updates** come from Matgate as on Windows - the program for the machine's own system. The new file is
  checked (size, SHA-256, its own `--version`), put in place of the running one (the one before stays as
  `matgate-agent.previous`), and the service manager starts the agent again.
- **The same program as on Windows** (`agent/Matgate.Agent`), with the same windows: started without
  arguments on a desktop it opens the setup window (it asks for an administrator's password when it
  installs - through polkit on Linux, the system's own dialog on macOS); `matgate-agent tray` is the icon in
  the notification area, started for whoever signs in. On a machine without a desktop the commands above
  do everything.
- Tested on Linux (a container of the test stack, `tests/agent-linux.js`). **macOS is built by the CI and
  has not run on a Mac yet.**

## 📦 Installing it

![Setup](../docs/images/agent-setup-welcome.png)

Download `matgate-agent.exe` (the link is on the Agent connection form in Matgate, or the release
`agent-latest` on GitHub), double-click it and confirm the administrator prompt. The setup asks for:

- **Port** (default 7488) and whether other computers may reach it (one Windows firewall rule,
  "Matgate Agent").
- **How it runs:**
  - *as the signed-in user* - a task that starts it at logon, with that user's rights. Claude Code
    finds the user's login. No password needed; it runs while the user is signed in.
  - *as a system service* - a Windows service under LocalSystem that runs without anyone signed in: the
    screen like remote maintenance (sign-in and lock screen, administrator windows, Ctrl+Alt+Del - the setup
    allows services to send it, policy `SoftwareSASGeneration`, and uninstall puts the policy back). Programs
    run as whoever is signed in (see "The screen").
  - *as a Windows service under an account* (`.\name`, `DOMAIN\name` or `LocalSystem`) - runs
    without anyone signed in. The password goes straight to Windows (service configuration); the
    account gets "log on as a service". LocalSystem works but runs every program as SYSTEM.
- **Shared folders** for the file manager, which **programs** (Claude Code, PowerShell) it offers, and
  whether Matgate may show and use the **screen**.

It is a wizard like MatMon's setup: Welcome, connection and how it runs, what Matgate may see, progress,
and a last page with everything Matgate needs:

![How it runs](../docs/images/agent-setup-connection.png)

![Ready](../docs/images/agent-setup-finish.png)

Afterwards it shows host, port, token and certificate fingerprint to copy into Matgate (connection
type *Agent*, the token as connection password, "Ignore certificate"). Running the setup again
updates the installed agent and keeps its token.

What it puts where:

| | |
|---|---|
| Program | `%ProgramFiles%\Matgate Agent\matgate-agent.exe` |
| Settings, token, certificate, `agent.log` | `%ProgramData%\Matgate Agent` (only SYSTEM, administrators and the agent's account) |
| Start | task "Matgate Agent" (user mode) or service "Matgate Agent" (service mode, restarts on failure; an installation from 0.7 or older keeps its service "MatgateAgent" until the setup runs again) |
| Tray icon | autostart value "Matgate Agent Tray" (HKLM Run) and the Start menu entry "Matgate Agent" |
| Status | the pipe `matgate-agent-status` (state, version, port, started, open terminals - never the token) |
| Firewall | rule "Matgate Agent" for the port, if allowed |
| Apps & Features | "Matgate Agent" - the uninstaller |

Unattended (administrator console):

```bash
matgate-agent.exe setup --port 7488 --firewall --root "Projekte=D:\Projekte"
matgate-agent.exe setup --mode system                 # LocalSystem service, the screen also without sign-in
matgate-agent.exe setup --mode service --account ".\matgate" --password "..." --no-firewall
matgate-agent.exe setup --dry-run      # says what it would do, changes nothing
```

## 🔔 The tray icon

The Matgate mark in the notification area, started at every logon (it can be switched off in the setup). It
follows the desktop rules of the Mat family (MatDesign, areas TRAY and AGENT): the colours are MatUi's tokens
for Matgate's accent, copied as MatDesktop's token files into `MatDesktop/` (never edited here - copy them
again with `node tools/matdesktop-copy.js <this folder> --tokens-only` in MatDesign), in the light or dark
mode of Windows.

Its dot says the state, and the second line of the menu, the tooltip (`Matgate Agent: Läuft`) and Info say it
in words: green *Läuft* - the agent answers; amber *Wartet* - it is starting or stopping (at sign-in, after
*Dienst starten*); red *Gestoppt* - installed but not answering; grey *Nicht eingerichtet*. Whether Matgate is
connected right now is not shown (Matgate keeps its connection open while idle); who connected when is in
`agent.log`.

A left click opens *Info*, the right click the menu:

| | |
|---|---|
| Matgate Agent 0.8.0.17 | the version (disabled) |
| Läuft | the state (disabled) |
| **Matgate Agent öffnen** | Info - the agent has no page of its own |
| Verbindungsdaten … | host, port, password, fingerprint to copy (for a service this asks for administrator rights) |
| Info … · Einrichten … · Log-Ordner öffnen | Einrichten is the setup again (administrator rights) |
| Dienst starten … / beenden … / neu starten … | with the shield, whichever applies now; *Agent …* in user mode |
| Beenden | ends the icon, never the agent |

There is no uninstall in the menu (Settings > Apps does that). The icon only looks at the agent through the
local pipe `matgate-agent-status`, which carries no secret; `matgate-agent status` shows the same in a
console. Stopping or restarting the agent leaves every icon running.

![Info](../docs/images/agent-tray-info.png) ![Connection details](../docs/images/agent-tray-connection.png)

`matgate-agent snapshot <folder>` draws every window - the setup steps, the update, the uninstall, Info,
the connection details, the tray menu and the icon in its four states - into PNG files, light and dark, from
sample data (the computer ANNA-PC, the user Anna, a sample password): nothing of the machine it runs on, so
the pictures may be published. The ones in `docs/images` are made that way.

## 🔄 Updates

Matgate brings new versions to its agents itself - the agent needs no internet access of its own. It reads the
release `agent-latest` (`matgate-agent.json`: version, SHA-256, size), fetches and checks the exe once and sends it
over the connection the agent already trusts. The agent checks size, SHA-256 and that the new exe answers
`--version` with the announced version, then a separate copy swaps the program, starts it and waits for it to
answer; if it does not within two minutes, the previous version (kept as `.bak`) is put back. The swap moves
the old program aside rather than overwriting it - the tray icon of every signed-in user runs from the same
file, and a running program can be renamed but not overwritten; the icons then restart from the new one.

- **Automatically:** every hour, for every agent that allows it (setup: "Automatisch aktualisieren", config
  `AutoUpdate`) and has no terminal open.
- **Now:** the agent overview in Matgate shows a new version with "Jetzt aktualisieren" (for whoever may edit
  the connection).

Only the installed single-file agent updates itself; its account may write its program folder for that.

## 🗑️ Uninstalling it

![Uninstall](../docs/images/agent-uninstall-confirm.png)

Settings > Apps > Installed apps > **Matgate Agent** > Uninstall opens the same wizard. It asks whether to
delete the settings too (token, certificate - kept by default, so a later install keeps the same token),
then removes the service or the logon task, the tray icon and its Start menu entry, the firewall rule, the
Apps & Features entry, the settings if asked to, and the program folder - from a copy in %TEMP%, which
removes itself afterwards. Unattended: `"%ProgramFiles%\Matgate Agent\matgate-agent.exe" uninstall [--keep-config]`.

The connection in Matgate stays until it is deleted there.

## 🛠️ Building it

```bash
dotnet publish agent/Matgate.Agent -c Release -r win-x64 -o publish/agent     # or linux-x64, linux-arm64, osx-arm64, osx-x64
```

One project for every system, on top of the library **`agent/Mat.Agent`** (`dotnet build` builds both). `Mat.Agent` is what
every agent for Matgate shares - and what ThixDesk and QuickDesk will build on, so that they need not carry files, terminals and
a tunnel: the connection (`Connection`, which only knows the plugins it is given: `IAgentPlugin`), the wire format
(`AgentWire`), the machine's screen (`Screen/`, `Unix/Screen/`, `SessionNative`, `HostLink`), the log, `Machine` and the part of
the configuration that belongs to the connection and the screen (`AgentCoreConfig`: `Name`, `Token`, `MatgateUrl`, `Screen`,
`Microphone`, `Gamepads`; `AgentConfig` continues it, the file is one). The namespaces stay `Matgate.Agent.*`. What this agent
offers on a connection is the list `Offer()` in `Program.cs` hands to `Connection` - files, the screen, the tunnel, terminals,
updates and the machine's own information (`AgentPlugins.cs`); a program that offers only the screen gives it just that one -
that is the **desk mode** below.

### Desk mode (ThixDesk, QuickDesk)

`Mat.Agent/Desk/` lets a machine share its screen with a supporter through a desk server (Matgate, later MatDesk; the Desk-API v1 of
[docs/thixdesk-plan.md](../docs/thixdesk-plan.md)) without any of the agent's other plugins and without an open port:

- **`DeskHost`** asks the server for an ID (`POST /api/desk/quick`), connects outwards (`/api/desk/attach`, Bearer `mdq_…`, the same
  AgentWire as everywhere) and keeps the connection: when it breaks, the host comes back with the same token - for two minutes the ID is still
  its own -, after that (or when the server has forgotten it) it asks for a new ID. `Server` is `https`, or `http` for this machine only.
  `State`, `DeskId`, `Password`, `Viewer`, `Problem` and `Changed` are what a window shows; `Failed` means the server turned the host away
  (`quickdesk_off`, `invite_required`, `invite_unknown`).
- **`DeskHandshake`** is the host's side of the handshake (`desk.hello` → `desk.auth` → `desk.password` → the question → `desk.accepted`
  / `desk.denied`). The **host checks the password** (six characters from the 57 that cannot be mistaken for each other, no 0 O 1 I l; the
  server never sees it; `NewPassword()` rolls it again), **three wrong tries** end in `desk.denied "password"` and a **lock of 30 s**, a viewer
  whose invitation the host started with (`inviteOwner`, said by the server) needs **no password - the question stays**, always. The
  question is the callback `Func<DeskRequest, Task<bool>> Confirm` (viewer, server, invited, and a `Cancelled` token that fires when the
  viewer leaves, so a dialog can close). **One viewer at a time** (`busy` for the next); `desk.bye` and a lost connection end a question
  or a session and stop the screen.
- **`matgate-agent desk --server https://desk.example.com [--invite K7Q2] [--name PC]`** tries it out (`DeskConsole`): ID and password on the
  console, the question "Allow? [y/N]" on the console, `new` for a new password, `quit` to stop; exit status 1 when the server turns the host
  away, 2 for a wrong address. QuickDesk's window (ThixDesk repo, `src/QuickDesk`) does the same with buttons - it is the same `DeskHost`.
- **Modes and the PC's ID (step 10).** The viewer says in its `desk.hello` whether it wants to *watch* (`mode: "view"`) or *control* (the default); the question to the person names it (`DeskRequest.Mode`) and `desk.accepted` carries it. In *view* the gate drops everything that would reach the machine (mouse, keys, Ctrl+Alt+Del, clipboard, files, windows, controller, microphone, and any change of the machine's resolution - `ViewOnly`); picture and sound go. A watching viewer may ask for control (`desk.requestControl`): the person is asked again (`DeskRequest.Kind == ControlRequest`, default no, `ControlRequestTimeout` 60 s, 10 s pause after a no), and `RevokeControlAsync()` takes control back at any time (`desk.mode view revoked`; held keys are let go; the session stays). `DeskHost.ViewerMode`, `HasSession`, `ControlRequested`, `IdIsFixed` and `IdKeptDays` are what a window shows. The hello of a desk host says `deskFeatures: ["viewmode"]`, so the server does not ask an older host for *view*. The installed agent of a device holds itself to `screen.open { viewOnly }` and `screen.mode { viewOnly }` in `ScreenPlugin` too. `DeskHost` sends the PC's key (`PcKey.Compute`: `HMAC-SHA256(machine id, "matdesk-pc-v1|" + the server's origin)`, base64url; nothing is stored) with `POST /api/desk/quick` and gets the same ID every time (`IdIsFixed`); a second host of the same PC gets `409 id_in_use` and asks again without the key: it is online with a random ID for this start (`IdIsFixed` false, `FixedIdBusy` true). `MATDESK_MACHINE_ID` replaces the machine id and `MATDESK_NO_PCKEY=1` switches the key off - for scripts and tests that run several hosts on one PC; `matgate-agent desk` understands `revoke` as well.
- **`DeskGate`** is the plugin in front of the screen: `screen.open` and every `screen.*` event of the viewer (mouse, keyboard, clipboard)
  get through **only for the session the person said yes to** - the server holds back as well (`DeskRelay`), but the host does not rely on it.
  It also holds what a session may do with the machine beyond looking and steering (`DeskPolicy`: **clipboard, sound, files** - all on by default, the
  person can switch each off at any time, also while somebody watches, and what is off stops at once whatever the viewer sends):
  - **Clipboard** (`screen.clip*`): text and pictures (PNG) both ways - what the machine copies goes to the viewer (`screen.clip`), what the viewer
    pastes lands on the clipboard (`screen.clip.set`; a picture as `screen.clip.begin/chunk/end` with `kind: "image"`). **Files** on the machine's
    clipboard never go to the viewer, and a viewer cannot put files on the clipboard.
  - **Sound** (`screen.audio`): the viewer asks (`on`, `codec` - ThixDesk takes `pcm`, 48 kHz stereo 16 bit), the machine's output goes to it.
  - **Files** (`DeskFiles`): the viewer sends files with `screen.clip.begin { id, to: "downloads", files: [{ name, size }] }`, `screen.clip.chunk
    { id, index, offset }` + bytes, `screen.clip.end { id }`; they land **in the person's Downloads folder (FOLDERID_Downloads / `~/Downloads`) and
    nowhere else** - only a plain file name is taken from the viewer (no path, no reserved names), a file there is never replaced (`name (2).ext`), at most
    100 files and 2 GB each, and a transfer is **all or nothing** (hidden `*.matgate-part` files, renamed at the end, deleted when the session ends or
    files are switched off). On Windows a saved file carries the internet zone mark; with `MATGATE_AGENT_SCREEN_TEST=1` the folder is a temp folder (`Matgate Agent/Downloads (Test)`), never the real Downloads. The host answers `screen.file.done` / `screen.file.failed`.
  - **Notices:** `DeskHost.Notice` (`DeskNotice`: clipboard from/to the viewer, a file coming, a file saved with its path, a refusal, sound on/off) -
    QuickDesk shows every one; nothing of this happens unnoticed (and never with the content of a clipboard).
  - The viewer learns what the host allows with `screen.desk.features` (`DeskSessionFeatures`) when the screen opens and when the person switches
    something - a viewer that never gets it (an older host) shows no switches. `Matgate`'s `GET /app/api/desk/info` lists `features`:
    `screen`, `clipboard`, `audio`, `files` (what the server passes on; the server itself only relays these events).
- **Picture `tiles`** (`"picture": "tiles"` in `screen.open`, the default of the Desk-API): no H.264 and no scaling - the rectangle of the
  screen that changed since the last picture, as BGRX rows in zlib (`Screen/TileEncoder.cs`; the capture says that the screen changed, the
  rectangle is found by comparing with the picture before). The packing is `ScreenTiles` in `Mat.Remote.Contracts`, the class
  Matgate's own session for apps and the viewers use too (`screen.tiles`: `seq`, `key`, `format`, `x`, `y`, `width`, `height`,
  `screenWidth`, `screenHeight`). Paced like the video: at most three tiles on their way, each acknowledged with `screen.ack`; at most 30 pictures a
  second. `screen.open` without `picture` is the video as before.
- **Picture `h264`** (`"picture": "h264"`): the same H.264 as for the browser - Annex B in `screen.video` events (`seq`, `key`, `width`, `height`; a key frame
  starts with the parameter sets) - from Media Foundation (Windows, the graphics card's encoder or Windows' own), VideoToolbox (macOS) or OpenH264 (Linux). A viewer of the
  desk mode takes either picture, so a host **without** an H.264 encoder (OpenH264 not installed, Windows without the media feature) sends tiles for `h264`, and
  every `screen.monitor` event carries the `picture` the host really makes (`tiles` or `h264`; `width`/`height` are the screen the mouse moves in, `videoWidth`/`videoHeight`
  the video, which is halved where the screen is wider than `maxWidth`). The viewer can change its mind while the session runs: `screen.config { "picture": "tiles" }`
  (its decoder failed) or `"h264"` makes a new encoder that starts with a key picture. The browser (no `picture`) is never switched.
  ThixDesk decodes with Cisco's OpenH264 (`Mat.Remote/Video/OpenH264Decoder`, fetched from Cisco's server by `OpenH264Binary` on Windows and macOS: a condition of
  Cisco's patent licence, which is why the library is never part of a program's own files).

`Matgate.Agent`'s windows are **Avalonia** in the look of **MatDesktop** (`MatDesktop/`,
the desktop toolkit of MatDesign - a copy, never edited here: change it in MatDesign and copy it again with
`node tools/matdesktop-copy.js <this folder>`): `Ui/AgentSetup.cs` (the setup window), `Ui/AgentTray.cs` (the
icon, Info, the connection details), `Ui/Snapshot.cs` (the pictures). What talks to Matgate is the same
everywhere; what belongs to a system is compiled only for it - Windows: `ConPty`, `PtyLauncher`, `SessionHost`,
`UpdatePlugin`, `Setup/Installer` (and, in `Mat.Agent`, `Screen/ScreenProbe` and `SessionNative`);
Linux and macOS: `Unix/` (and `Mat.Agent`'s `Unix/Screen/`). `Setup/AgentInstall.cs` is the one door to either installer.

One self-contained file. `matgate-agent.exe run [--config path]` starts the agent by hand (a
`matgate-agent.json` next to the exe is created if missing).

## 🔀 The tunnel

With **Tunnel** switched on (setup, or `"Tunnel": true` in the configuration), Matgate reaches other
machines in this machine's network through the agent - an RDP server, a share, a database - as if it stood here.
In Matgate a connection is set to *Connect via: Tunnel through <agent>*. `TunnelAllow` limits where it may lead
(`["10.0.0.0/8", "nas.local"]`; empty: anywhere this machine reaches). Off by default: it opens this network to
whoever may use the agent's connection in Matgate.

**Without an open port:** with `MatgateUrl` set (`"https://matgate.example.com"`, also in the setup) the agent
connects to Matgate itself and keeps that connection, trying again when it breaks. Matgate then uses it for
everything - files, terminals, screen, tunnel - also when it cannot reach the agent's host.

## ⚙️ Configuration

```json
{
  "Port": 7488,
  "ListenAddress": "0.0.0.0",
  "Token": "generated on the first start",
  "Name": "",
  "CertificatePath": "matgate-agent.pfx",
  "CertificatePassword": "",
  "Roots": [ { "Name": "Home", "Path": "C:\\Users\\me" } ],
  "Terminals": [
    { "Id": "claude", "Title": "Claude Code", "Command": "cmd.exe /c claude", "Enabled": true },
    { "Id": "powershell", "Title": "PowerShell", "Command": "powershell.exe -NoLogo", "Enabled": false }
  ],
  "DetachedSessionMinutes": 0,
  "AutoUpdate": true,
  "Screen": true,
  "Logo": "",
  "Microphone": "",
  "Gamepads": true
}
```

- `Roots` - the only folders the file plugin can see. `..` and links cannot lead out of them.
  No roots, no file plugin.
- `Terminals` - each entry is one plugin. `Command` is the whole command line; programs run as the
  user the agent runs as, in a pseudo console with `TERM=xterm-256color`.
- `ListenAddress` - `127.0.0.1` when Matgate runs on the same machine or reaches it through a tunnel.
- `DetachedSessionMinutes` - how long a terminal without a browser keeps running (0, the default =
  until the program ends or is ended in the overview).
- `Screen` - the screen plugin (offered in user mode and as a system service, not under another service
  account).
- `Logo` - the picture on this machine's start page in Matgate: a path to a PNG, JPG, WebP, GIF or SVG of
  at most 1 MB (relative paths start at the folder of this file). The setup's page "Was Matgate sehen
  darf" picks one and keeps a copy; `setup --logo picture` and `--no-logo` do the same. Without the
  setting a file called `logo.png` (or `.jpg`, `.webp`, `.gif`, `.svg`) next to this file is taken -
  dropped there by hand it shows at once, without a restart.
- `Microphone` - where a viewer's microphone is played: empty = into a virtual audio cable if the
  machine has one; a part of a playback device's name = into that device; `speakers` = on the machine's
  loudspeakers (an intercom rather than a microphone); `off` = nowhere.
- `Gamepads` - `false` keeps a viewer's controllers out, driver or not.

## 🖥️ As a device for a desk server (ThixDesk "Unbeaufsichtigter Zugriff")

ThixDesk sets this machine up so that its owner can reach it without anybody sitting at it. That is `setup --desk`, run by the app with administrator
rights - not meant to be typed by hand, but it can be:

```
matgate-agent setup --desk --matgate-url https://desk.example.com --name "Büro-PC" --token-file token.txt
matgate-agent uninstall --desk
```

- The server made the device first (`POST /app/api/desk/devices`: for one user or one of their groups, with a fixed Desk-ID) and gave the token. The token is read from the
  file and the file is deleted - **never put on a command line**, which every process of the machine can read - and it is not printed.
- **The screen and nothing else**: no folders, no terminals, no tunnel. Over the connection the agent offers the screen only - no update plugin either, so the server (its operator,
  or somebody who took it over) cannot bring code that then runs as LocalSystem or root; a newer agent is installed by the app, which checks the package. The agent listens on `127.0.0.1` only and no firewall rule is made; it connects to the server itself.
  A service of the system (Windows `LocalSystem`, macOS LaunchDaemon), so the sign-in screen is shared too.
- The settings carry `"DeskManaged": true`. `uninstall --desk` removes only such an installation (exit code 4 otherwise), and `setup --desk` does not overwrite an agent that
  somebody set up by hand (exit code 4). A setup without `--desk` makes it an ordinary agent again.
- Nobody is asked at the machine - the server's rights decide who may connect (the owner, or the members of the group). So the icon in the notification area says
  **"Bildschirm wird angesehen"** while somebody looks, and Matgate's desk journal records every session.

## 🔐 Security

A terminal or the screen can do whatever the agent's user can. So:

- Prefer "as the signed-in user" or a service account without administrator rights for files and
  programs. As a *system service* the screen has full control of the machine, sign-in screen included -
  that is its point, as with any remote maintenance tool; programs still run as the signed-in person, and
  files are read and written as SYSTEM inside the shared folders. A service under an administrator account
  gives every program in a terminal full control.
- Keep the token secret; it is the only key. Change it by clearing `Token` and restarting.
- With "Ignore certificate" Matgate does not check whom it talks to; on an untrusted network give
  the agent a certificate Matgate trusts (`CertificatePath`).
- In Matgate, a user who is limited to a folder or to reading on this connection gets no terminal and
  no screen.

## 📡 Protocol

One WebSocket (`wss://host:port/matgate`, `Authorization: Bearer <token>`), opened by Matgate.
Every message is binary: a 4-byte header length, a JSON header (request, response or event) and an
optional raw payload. The format is `Mat.Desk.Server/Wire/AgentWire.cs`, compiled into both sides (the agent gets it through `Mat.Agent`).
The desk mode speaks the same wire, opened by the host (see above); its messages are `desk.*` events, defined in `Mat.Remote.Contracts/Desk`.

### Permanent access from QuickDesk (step 11)

`matgate-agent setup --desk --matgate-url <server> --permit-file <file> --supporter <name> --server-name <name> --origin quickdesk` is what QuickDesk starts - with administrator rights, after the person at the PC said yes - instead of `--token-file`: the file holds the **one-time permit** of the QuickDesk session (never on the command line; the file is read and deleted), which the elevated setup trades at `POST /api/desk/permit` for the device and its token **after** it is certain that the setup may run (rights, no agent of somebody's own in the way). If the installation fails after that, `POST /api/desk/permit/undo` takes the device back. Exit codes: 0 installed, 3 installed but does not answer yet, 4 an agent set up by hand is there, 5 the server refused the permit, 6 the server was not reached, 7 the session had ended, 8 the server's rules said no, 9 a device of somebody else (another supporter or server, ThixDesk's own access) is set up here and `--replace` was not given - nothing was changed (the same device set up once more is no replacement), 97 the package changed after the check (macOS).

While the question about permanent access is open (and the installation runs) the host drops everything the viewer sends that would reach the machine (mouse, keys, clipboard, files ...) - as in the mode "view" - so that the supporter cannot click "Erlauben" himself. If another device is set up on the PC, the question names it and the setup is run with `--replace`. A device that is looked at keeps its notice (red frame, bar) up: ending the tray icon from its menu is refused meanwhile, and on Windows the screen helper starts the tray again if it was ended.

The Programs list of Windows then shows **"Matgate Agent – Fernwartung durch <supporter> (<server>)"**; on macOS `/Applications/Fernwartung entfernen (Matgate Agent).command` removes it. A device like this offers the screen and one more thing, `desk.uninstall`: when the supporter removes the device on the server, the online agent removes itself (`uninstall --desk` from outside the service). While somebody looks at such a PC, the tray program draws a **red frame and a bar around the monitor that is shown** ("Name sieht diesen PC" / "… steuert diesen PC", "Fernwartung durch …") and a small hint on every other monitor; the agent's status (`AgentStatus.Snapshot`) carries `Desk`, `Viewed`, `Viewer`, `Controls`, `Supporter`, `ServerName` and the monitor shown (`Monitor`, `MonitorLeft/Top/Width/Height`) for it. The notice is placed in physical pixels, laid out again whenever a monitor changes, kept small (frame 2-12 px, bar at most 40 % of the width) and left out of screen captures; the arithmetic and the Windows parts are `Matgate.Agent.Overlay` in `Mat.Agent`, for ThixDesk's and QuickDesk's notice too. The tray is started from the SYSTEM screen helper with the signed-in person's token only, never as SYSTEM. The shared way to load and start the agent (`Matgate.Agent.Install`: `AgentPackage`, `ElevatedAgent`, `PermanentInstaller`) lives in `Mat.Agent` and is used by QuickDesk and ThixDesk alike.
