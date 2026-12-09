# UI tests

End-to-end tests that drive a real browser against a real Matgate. They exist because almost
everything in Matgate only breaks in a browser: a tab that takes every open session down with it,
a select that closes before you can pick anything, a toolbar that is 4.5 points out of line. None
of that shows up in a unit test.

## Running them

```bash
cd tests && npm install
docker compose -f docker-compose.yml up -d --build
node run-all.js
```

The runner seeds the stack first (`seed.js`): one SSH connection to the stack's own ssh container
and one 180 MB file in the global place, both of which several scripts expect to find. Seeding is
idempotent and can also be run on its own with `node seed.js`.

Remote sessions have two engines, and both are in the stack. The seeded SSH connection is set to
**Guacamole**, because the scripts that use it test how a Guacamole session behaves; Matgate's own engine
(its own RDP, VNC and SSH clients, all inside Matgate) is covered by `display.js`, which connects to the
stack's `desktop` container - xrdp on 3389, TigerVNC on 5901, an xterm in each, and the VNC desktop once
more on 3390 from a server that insists on Network Level Authentication - and reads there with
`docker exec` what really arrived. The engine's parts have unit tests of their own in `tests/unit`
(`dotnet test tests/unit/<part>.Tests`); so have the permissions - levels, inheritance through folders, the move of the old access and the lock on read-only SQL (`Access.Tests`, with `access.js` going through the pages); so has the key bar's translation of a button's keys into scan codes,
terminal bytes and keysyms (`KeyBar.Tests`); so has the Desk-API of the remote maintenance - ids and how they run out, invitations, who sees what, the handshake between a fake host and a fake viewer on WebSocket pairs, the throttle, the endpoints on a real listener and the files of the data folder as the version before the library wrote them (`Desk.Tests`), the library `Mat.Desk.Server` on its own with a store and people in memory, as MatDesk will use it (`DeskServer.Tests`), and the agent's side of it - the tile picture, the handshake with the person at the machine (password, three tries, the lock, the invitation, the question), the gate in front of the screen, the screen in test mode as tiles, and a desk host against Matgate's real server side with a fake viewer (`DeskHost.Tests`) - while `key-bar.js` presses the buttons in real sessions. That script waits for a busy remote desktop rather than assuming a
quiet machine: a resize that takes xrdp a tenth of a second alone takes half a minute beside eighty other
containers.

The stack serves <http://127.0.0.1:18091>. It is separate from the development stack on purpose:
the tests create and delete users, places and shares.

A single test runs on its own:

```bash
node add-tab-plus.js
```

Requirements: Node, Docker, and Playwright's own test browser: `npm install` in this folder, then once
`npx playwright-core install chromium-headless-shell` (about 100 MB, into %LOCALAPPDATA%\ms-playwright).
The scripts launch it with `chromium.launch({ headless: true })` - never with `channel: "msedge"` or
`"chrome"`. Edge and Chrome check on their first start with a fresh profile whether the Windows password
is empty, by signing in with an empty one, and Windows counts every such start as a wrong password. The
scripts start dozens of browsers in a row; with the default lockout policy (10 attempts in 10 minutes)
that locked the Windows account of whoever ran them. The test browser has no password manager and does
not check; it decodes H.264 and plays sound like the others.

## Pictures

`gallery.js` is not a check but a tour: it walks through the application - the sign-in page, the start
page, the menu, the dialogs, real RDP, VNC and SSH sessions with their toolbar, the display dialog, the
browser, the server manager, the settings - once on a desktop and once on a phone, and writes a picture of
every stop into `tests/gallery/`, with an `index.html` that shows desktop and phone side by side.

```bash
node gallery.js            # every stop
node gallery.js phone      # only the phone
```

Nothing is compared. The pictures are for looking at - before and after a change to the interface, which is
what no `ok` line can show. It is not part of `run-all.js`.

`readme-pictures.js` makes the pictures of the README (`docs/images`). The tour's pictures show the tests'
leftovers, so this one starts a Matgate of its own: the test stack's image with an empty data directory
(container `matgate-readme`, port 18095). Its connections have tidy names, sit in folders and lead to the
stack's machines: the remote desktop, the SSH server, the Linux agent, PostgreSQL. It opens real sessions,
takes the pictures on a desktop and on a phone, and removes the container again.

```bash
node readme-pictures.js            # every picture
node readme-pictures.js database   # only one stop
```

The pictures of the agent's own windows (setup, tray) come from `matgate-agent snapshot`, see the
[agent's README](../agent/README.md).

## Single sign-on

`sso.js` signs in through a real MatIdentity. It builds MatIdentity's image from the checkout next to this
one (`../../MatIdentity`; without it the script is skipped). It then starts that image
(`matgate-sso-idp`, port 18097) and a Matgate of its own (`matgate-sso`, port 18096) on the test stack's
network, and registers Matgate as an app with the groups sent.

In the browser it checks four things:
- an existing address is linked only after its password;
- a MatIdentity group puts the user into the linked Matgate group;
- taken out of the MatIdentity group, the user drops out at the next sign-in;
- someone new gets a user without rights.

Both containers are removed at the end. It is not part of `run-all.js`.

```bash
node sso.js
```

Microsoft Entra ID cannot be tested this way, so its claims (object and tenant id, sign-in address, groups and
app roles) are covered by the unit tests in `unit/Access.Tests`.

## Matgate on MatOS

`matos-views.js` checks the platform contract, the Terminal and the three focused views a MatOS home screen opens as apps of their own.
- **The contract:** `GET /api` (the launchers Matgate, Terminal, SSH, Remote Desktop and VNC with their one-click addresses, and their
  menus, none leading to a page only some may open; without `MATGATE_TERMINAL_HOST`, on the stack's `matgate-plain`, no Terminal),
  `/api/health`, `/api/state` without and with the key (the stack sets `MAT_API_KEY: test-only-key`), the pictures of the launchers.
- **The frame header:** `MAT_FRAME_ANCESTORS` names the stack's other origin, port 18098, but a website under a host name of its own
  (`*.mg.localhost`) gets no frame-ancestors from it.
- **The views,** on the pages themselves, with connections of its own (`Views-SSH`, `Views-RDP`, `Views-VNC` to the stack's `ssh` and
  `desktop`, removed at the end):
  - every row of a view is of its kind, and fewer than the start page has; no header, but the view's menu (theme, sign-out);
  - real SSH, RDP and VNC sessions in its tabs, with the keys in the session, not in the list's search;
  - the tab comes back after a reload and stays out of the start page's tabs;
  - `?new=1`, and for someone who may not add connections (the script's user `ViewsPlain`, removed again) a note in sight instead;
  - `?quick=1`: the quick connect of the view's kind, open, the cursor in the host; closed, the view's list; SSH with a host only
    and Enter opens a session whose terminal asks `login as:`; without the right to connect quickly, the view as it is;
  - the Terminal (`/view/terminal`; the stack sets `MATGATE_TERMINAL_HOST: ssh`, port 2222): a tab *Terminal* at once, signed in
    in the terminal, a shell that answers, the tab back after a reload and no second one, not in the SSH view's tabs, *Open terminal*
    once it is closed; without the right a note, no session, and no connection on the page;
  - the phone: the list first, the menu reachable, a session under a visible tab row;
  - a frame of another origin, in which a session opens and the whole of Matgate keeps its header.

  Against another Matgate: `MATGATE_TEST_BASE`, `MATGATE_TEST_USER`, `MATGATE_TEST_PASSWORD`, `MATGATE_TEST_API_KEY`,
  `MATGATE_TEST_SSH` (an SSH connection to open instead of its own), `MATGATE_TEST_DESKTOP=""` (no RDP and VNC),
  `MATGATE_TEST_TERMINAL=""` (no Terminal; else the user of its machine, with `MATGATE_TEST_TERMINAL_PASSWORD`),
  `MATGATE_TEST_PLAIN_BASE=""` (no Matgate without the Terminal to compare).

`matos-identity.js` binds a Matgate to a real MatIdentity the way MatOS does: the `MATIDENTITY_*` variables, not *Administration →
Sign-in*. Like `sso.js` it builds MatIdentity from its checkout (or `MATIDENTITY_SOURCE`). It starts its own containers on ports 18093
and 18094 and its own network, and removes them again. The image under test is `matgate-tests-matgate` (or `MATGATE_TEST_IMAGE`).
It checks:
- a view without a session goes straight on to MatIdentity and back, and its role `admin` makes an administrator;
- the Sign-in page shows MatIdentity as set from outside; `?local=1` still has the password form;
- a MatIdentity token is taken on `/api/state` and a forged one isn't; a forged logout token is refused;
- after a new language and theme the cookie still ends within twelve hours: the session stays one from MatIdentity;
- MatIdentity's *sign out everywhere* closes an open SSH terminal at once (a throwaway SSH server on the test's network) and ends
  the Matgate session (back-channel logout);
- signing out in Matgate ends the session at MatIdentity (end-session);
- an unreachable MatIdentity gives the sign-in page with a word.

The description itself (valid in German and English, only icons of MatUi), the values of the tiles, what a view lists, MatIdentity
set by MatOS winning over *Administration → Sign-in*, MatIdentity's role, and the sessions from MatIdentity (twelve hours only when
bound by MatOS, ended by sid or by person, kept across a restart, their live connections closed) are unit tests:
`dotnet test unit/Platform.Tests`.

## What the output means

Every check prints one line, `ok` or `FAIL`, with what it got and what it wanted. A script exits
non-zero when anything failed. `run-all.js` collects the scripts, prints a line per script and ends
with the total.

## The login rate limit

Signing in is limited to **10 attempts per 5 minutes per IP** (`Program.cs`, policy "login").
Several scripts sign in more than once, so `run-all.js` runs them in groups of at most six with a
five-minute pause in between. Without that the last script of a group fails on the rate limit
instead of on the thing it tests - the most useless failure there is. A full run takes about
35 minutes.

Symptom when it happens anyway: a script aborts after a few seconds because the shell never
loaded, usually with "Cannot read properties of null".

## After an aborted run

`totp.js` may have left the second factor switched ON for the test account. Its code and recovery
codes are gone with the process, so every later sign-in stops at the second step (POST /login
answers 200 and the URL stays /login). To get out:

```bash
docker exec matgate-tests-matgate-1 sed -i 's/"totpEnabled": true/"totpEnabled": false/' /data/users.json
docker restart matgate-tests-matgate-1
```

A script that aborts before its cleanup can also leave a user or a share behind. `seed.js` removes
those before every run - by **exact name**, only the ones the tests themselves create (`UmbauTester`,
`Frisch angelegt`, ...; the list is at the top of the file). Anything else in the stack is left alone.
Without that, the next run fails on "name already taken" instead of on the thing it tests.

To start completely clean:

```bash
docker exec matgate-tests-matgate-1 sh -c 'echo "[]" > /data/workspaces.json'
docker restart matgate-tests-matgate-1
```

`desk-input-paused.js` is the exception: it needs no stack, no agent and no login. It takes the screen page
from the source, plays the socket itself and checks that the viewer shows "input paused" and sends no input
while the customer is asked about permanent access (`NODE_PATH=tests/node_modules node tests/desk-input-paused.js`).
`desk-selfview.js` works the same way: an agent's PC keeps its resolution unless the person chooses otherwise
(default `native`, the old stored `auto` is no choice), a size goes out as the person's only when it is (the
browser window resized or moved to another screen - a picture area that changed by itself goes out without
`fitUser`), the mark in the title and what the page does when the agent finds its window (`screen.self`: no input,
the note, "Trotzdem steuern", another monitor - also when `screen.self` comes before `screen.ready`, and again after
the socket is opened anew), `w`/`h` on every move (the size kept from when it was computed), the monitor picker
and its keys, and the pointer a remote desktop moved by itself (it stays hidden when the session hid it).

## Writing another one

Copy the shortest script that is close to what you need (`tab-scrollbar.js` is a good start) and
keep the shape: sign in, do the thing, **measure**, print one line per check. Measuring is the
point - "the button looks right" is not a test, "the button's centre is 69.6 and the tab's centre
is 69.6" is.

## A remote desktop to test against

The stack has an SSH host but no RDP or VNC machine, and a pointer, a scale or a pan can only be checked
against a desktop. `toy-vnc.js` is a minimal VNC server for that: a 1600x900 screen of coloured tiles, a
white marker that follows the pointer, and a log of every pointer and key event it received
(`GET http://127.0.0.1:5902/log`). guacd reaches it as `host.docker.internal:5901`, which needs Docker
Desktop. `toy-vnc-rig.js` starts it, makes the connection `Toy-VNC` through the admin form and removes both
again; `seed.js` clears a connection left behind by an aborted run. The tests that use it
(`touch-pointer.js`, `scale-slider.js`, `pan-and-zoom.js`, `mouse-follows-view.js`) read what the
"remote" received instead of guessing from the picture. It speaks VNC, so RDP's own habits - the reconnect
on a new size, the pointer a fresh connection starts with - are not part of it.

## What the phone tests can and cannot show

`file-manager-phone.js`, `file-area-dialog-phone.js`, `mobile-*.js` and `burger-and-tabstrip.js` run
Chromium at 390 pixels with touch, an iPhone user agent and a faked "installed to the home screen"
(`display-mode: standalone` and `navigator.standalone`). That shows what the LAYOUT does on a phone -
what is on the screen, how big it is, whether a tap reaches it and what the tap opens. It is not an
iPhone: WebKit's own habits (a `<details>` that does not open, fixed elements clipped inside a
scrolling container, safe areas, the soft keyboard) can only be checked on the device. When a phone
bug is reported, the first question is which build the phone is running (the version under the
info button).

`keyboard-and-dialogs.js` is the one place where the soft keyboard is part of a test - and there it is
faked: Chromium has none. iOS is imitated by shrinking (and panning) `window.visualViewport`, Android
by an own `navigator.virtualKeyboard` that reports a rectangle. What the script proves is what the
application does with those two reports (a dialog ends where the keyboard begins), not what a real
phone reports; and it proves that the application's own keyboard goes down when a dialog opens and
never lies on top of one.
