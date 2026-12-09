// The browser viewer of an agent's screen (Matgate's AgentScreenPage, which MatDesk shows as it is) and the rules of docs/thixdesk-plan.md, Desk-API "Bildschirm: Selbstansicht,
// Auflösung, Monitore":
//   - an agent's PC keeps its resolution unless the person chooses otherwise: the default is "native" ("An Fenster anpassen" only scales the picture), "auto" ("Auflösung des PCs
//     anpassen") is a choice of its own, and a stored "auto" from before (the old default, under the old key) is no choice; a remote desktop of Matgate's engine still fits itself;
//   - a size the person chose goes out with fitUser (a choice, the browser window resized or moved to another screen), a picture area that changed by itself (a bar, the
//     keyboard) goes out without it - the machine's guard decides -, and one that changed because the device's own screen or the PC's resolution changed does not go out at all;
//   - the page puts a random mark into its title and sends it (socket address and screen.config); when the machine finds its window (screen.self) the page sends no input,
//     says why, and lets the person control it all the same ("Trotzdem steuern"); it shows another monitor than its own where nobody chose one - also when screen.self comes
//     before screen.ready, and again after the socket was opened anew;
//   - every move says for which picture size it was computed (w/h), the size kept with the point, not the one when it goes out;
//   - the monitor: the primary one unless chosen, a picker with a "next" button and Ctrl+Alt+Shift+arrow, the list kept up to date (screen.monitors);
//   - a remote desktop that moves its pointer by itself (screen.pointer server) gets it drawn there until the mouse moves again - unless the session hid it.
//
// Needs no Matgate and no agent: the page is taken from Matgate/Agent/AgentScreenPage.cs, served by Playwright under a made-up loopback address, its socket played by the test.
//   node tests/desk-selfview.js
const { chromium } = require("playwright-core");
const fs = require("fs");
const path = require("path");
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};

const ROOT = path.join(__dirname, "..", "Matgate");
const source = fs.readFileSync(path.join(ROOT, "Agent", "AgentScreenPage.cs"), "utf8").replace(/\r\n/g, "\n");
const START = 'Html = """\n';
const html = source.slice(source.indexOf(START) + START.length, source.indexOf('\n        """;'))
  .split("\n").map(line => line.startsWith("        ") ? line.slice(8) : line).join("\n");
const endpoint = fs.readFileSync(path.join(ROOT, "Web", "EndpointMapping.AgentScreen.cs"), "utf8");
const word = key => {
  const found = endpoint.match(new RegExp(key + ' = de \\? "([^"]+)" : "([^"]+)"'));
  return found ? { de: found[1], en: found[2] } : null;
};
const SELF = "Sie sehen gerade den PC, an dem Sie sitzen – das Bild zeigt sich selbst. Auflösung und Steuerung sind deshalb aus.";
check("Matgate's text of the self view", word("selfView") && word("selfView").de, SELF);
check("Matgate's word for changing the PC's resolution", word("resolutionPc") && word("resolutionPc").de, "Auflösung des PCs anpassen");

const encodeAttr = value => value.replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;");
const SERVER = "aaaaaaaa-0000-4000-8000-000000000002";
// lang: "de" or "en"; text: the page's words (MatDesk brings its own - an empty set shows the page's fallbacks).
const pageHtml = (kind, lang, text) => html
  .replace("__TOUCHGUARD__", "").replace("__LANG__", lang).replace(/__TITLE__/g, "Testrechner")
  .replace("__SERVER__", SERVER).replace("__KIND__", kind).replace("__BASE__", "/api/agent/" + SERVER)
  .replace("__QUALITY__", "").replace("__RIGHTCLICK__", "long").replace("__HOLDMS__", "550").replace("__HOLDRING__", "on")
  .replace("__CSRF__", "x").replace("__KEYS__", "[]").replace("__TEXT__", encodeAttr(JSON.stringify(text || {})));

const frame = (op, data) => {
  const header = Buffer.from(JSON.stringify({ kind: "evt", op, data }));
  const length = Buffer.alloc(4);
  length.writeInt32BE(header.length);
  return Buffer.concat([length, header]);
};
const readFrame = buffer => {
  const length = buffer.readInt32BE(0);
  return JSON.parse(buffer.subarray(4, 4 + length).toString("utf8"));
};

const ONE = [{ index: 0, name: "DISPLAY1", width: 1600, height: 900, primary: true, left: 0, top: 0 }];
const TWO = [
  { index: 0, name: "DISPLAY2", width: 1600, height: 900, primary: true, left: 0, top: 0 },
  { index: 1, name: "DISPLAY1", width: 1280, height: 1024, primary: false, left: -1280, top: 0 },
];

(async () => {
  let b;
  try { b = await chromium.launch({ headless: true }); }
  catch (e) { console.log("no browser: " + e.message); process.exit(2); }

  // One page. `stored`: localStorage before the page starts; `ready`: what screen.ready says.
  // `before`: frames the socket sends before screen.ready.
  const open = async ({ kind = "agent", lang = "de", text = {}, stored = {}, ready = {}, before = [], viewport = { width: 1200, height: 800 } } = {}) => {
    const context = await b.newContext({ viewport });
    await context.addInitScript(values => { for (const [key, value] of Object.entries(values)) { localStorage.setItem(key, value); } }, stored);
    // The device's own screen: a monitor of its own size (a headless browser's screen is its viewport, which the tests resize); window.__testScreen changes it.
    await context.addInitScript(() => {
      window.__testScreen = { width: 2560, height: 1440 };
      Object.defineProperty(screen, "width", { get: () => window.__testScreen.width });
      Object.defineProperty(screen, "height", { get: () => window.__testScreen.height });
      // The browser window: as large as the page and where it is, unless window.__testWindow says otherwise (a bar of the page that came or went: the window stays as it is).
      window.__testWindow = null;
      for (const [name, fallback] of [["outerWidth", () => window.innerWidth], ["outerHeight", () => window.innerHeight], ["screenX", () => 0], ["screenY", () => 0]]) {
        Object.defineProperty(window, name, { configurable: true, get: () => (window.__testWindow && name in window.__testWindow ? window.__testWindow[name] : fallback()) });
      }
    });
    const page = await context.newPage();
    page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
    const state = { got: [], sockets: [], urls: [] };
    await page.route("http://127.0.0.1:18199/**", route => {
      const url = route.request().url();
      if (/\/open-sessions/.test(url)) { return route.fulfill({ json: { sessions: [] } }); }
      if (/\/screen(\?|$)/.test(url)) { return route.fulfill({ contentType: "text/html; charset=utf-8", body: pageHtml(kind, lang, text) }); }
      return route.fulfill({ status: 404, body: "" });
    });
    await page.routeWebSocket(/screen-socket/, ws => {
      state.sockets.push(ws);
      state.urls.push(ws.url());
      ws.onMessage(message => { state.got.push(readFrame(Buffer.isBuffer(message) ? message : Buffer.from(message))); });
      before.forEach(([op, data]) => ws.send(frame(op, { session: "s", ...data })));
      ws.send(frame("screen.ready", { width: 1600, height: 900, monitor: 0, monitors: ONE, audio: false, ...ready }));
    });
    await page.goto("http://127.0.0.1:18199/agent/" + SERVER + "/screen", { waitUntil: "load" });
    for (let i = 0; i < 40 && !state.sockets.length; i++) { await sleep(100); }
    await sleep(300);
    // No video comes: the "connecting" notice would stay over the picture and take the mouse.
    await page.evaluate(() => document.getElementById("notice").classList.add("hidden"));
    state.page = page;
    state.context = context;
    state.send = async (op, data) => { state.sockets[state.sockets.length - 1].send(frame(op, { session: "s", ...data })); await sleep(150); };
    state.query = () => new URL(state.urls[state.urls.length - 1]).searchParams;
    state.sent = op => state.got.filter(f => f.op === op);
    state.useInput = async () => {
      state.got.length = 0;
      const box = await page.locator("#screen").boundingBox();
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      await page.mouse.move(box.x + box.width / 2 + 40, box.y + box.height / 2 + 20);
      await page.mouse.down();
      await page.mouse.up();
      await page.keyboard.press("a");
      await sleep(350);
      return state.got.filter(f => f.op === "screen.input").length;
    };
    return state;
  };

  // ---- an agent's PC keeps its resolution -------------------------------------------------------------------------------
  {
    const s = await open();
    const q = s.query();
    check("agent: the default is native", q.get("resolution"), "native");
    check("agent: no monitor is asked for (the primary one)", q.has("monitor"), false);
    const mark = q.get("selfMark") || "";
    check("agent: a mark goes with the socket", /^mg[a-z0-9]{8}$/.test(mark), true);
    check("agent: the mark is in the page's title", (await s.page.title()).includes(mark), true);
    check("agent: the mark is said again after screen.ready", s.sent("screen.config").some(f => f.data.selfMark === mark), true);
    const options = await s.page.evaluate(() => [...document.getElementById("resolution").options].map(o => [o.value, o.textContent]));
    check("agent: the choices (German without Matgate's words: the page's own)", options.slice(0, 2), [["native", "An Fenster anpassen"], ["auto", "Auflösung des PCs anpassen"]]);
    check("agent: native is chosen", await s.page.evaluate(() => document.getElementById("resolution").value), "native");

    // Resizing the window with "native": nothing asks the PC for anything.
    s.got.length = 0;
    await s.page.setViewportSize({ width: 1000, height: 700 });
    await sleep(1100);
    check("native: a resize asks nothing of the PC", s.sent("screen.config").length, 0);

    // Choosing "auto" is the person's: it goes out with fitUser and is kept under the new key.
    await s.page.selectOption("#resolution", "auto");
    await sleep(200);
    const chosen = s.sent("screen.config").pop();
    check("auto chosen: sent as the person's choice", [chosen && chosen.data.resolution, chosen && chosen.data.fitUser], ["auto", true]);
    check("auto chosen: kept under the v2 key", await s.page.evaluate(server => localStorage.getItem("matgate.screen.resolution.v2." + server), SERVER), "auto");

    // The person resizes the window: followed (fitUser).
    s.got.length = 0;
    await s.page.setViewportSize({ width: 1150, height: 760 });
    await sleep(1100);
    const resized = s.sent("screen.config").pop();
    check("auto: the window resized by hand goes out as the person's", resized && resized.data.fitUser, true);

    // The picture area changed, the browser window did not (a bar of the page, the keyboard): it goes out, but not as the person's - the machine's guard decides.
    await s.page.evaluate(() => { window.__testWindow = { outerWidth: 1400, outerHeight: 900, screenX: 0, screenY: 0 }; });
    await s.page.setViewportSize({ width: 1150, height: 700 });
    await sleep(1100);
    s.got.length = 0;
    await s.page.setViewportSize({ width: 1060, height: 640 });
    await sleep(1100);
    const byItself = s.sent("screen.config").pop();
    check("auto: a picture area that changed by itself goes out without fitUser", byItself && [byItself.data.resolution, byItself.data.fitUser], ["auto", false]);

    // The window went to another screen of this device (of another size) and was made to fit there: the person's - once things have settled.
    s.got.length = 0;
    await s.page.evaluate(() => { window.__testScreen = { width: 1920, height: 1200 }; window.__testWindow = { outerWidth: 1920, outerHeight: 1160, screenX: 2560, screenY: 0 }; });
    await s.page.setViewportSize({ width: 1180, height: 780 });
    await sleep(900);
    check("auto: moved to another screen - not at once", s.sent("screen.config").length, 0);
    await sleep(1400);
    const moved = s.sent("screen.config").pop();
    check("auto: moved to another screen - then as the person's", moved && [moved.data.fitWidth > 0, moved.data.fitUser], [true, true]);
    await s.page.evaluate(() => { window.__testWindow = null; });

    // This device's own screen changed (it is the PC shown, and the machine just changed it): the picture area that changes with it is not the person's doing - the
    // machine's change says itself (screen.monitor) before the page looks again.
    await s.page.evaluate(() => { window.__testScreen = { width: 1280, height: 720 }; });
    s.got.length = 0;
    await s.page.setViewportSize({ width: 1100, height: 720 });
    await sleep(800);
    await s.send("screen.monitor", { monitor: 0, width: 1440, height: 900, monitorWidth: 1440, monitorHeight: 900, monitors: ONE });
    await sleep(1500);
    check("auto: when this device's own screen changed nothing goes out", s.sent("screen.config").length, 0);

    // The PC's resolution changed just now: the picture area that changes with it is not the person's doing - nothing goes out.
    await s.send("screen.monitor", { monitor: 0, width: 1280, height: 720, monitorWidth: 1280, monitorHeight: 720, modes: ["1600x900", "1280x720"], monitors: ONE });
    s.got.length = 0;
    await s.page.setViewportSize({ width: 900, height: 640 });
    await sleep(1100);
    check("auto: right after a change of the PC nothing goes out", s.sent("screen.config").length, 0);
    check("auto: and it is counted as skipped", (await s.page.evaluate(() => window.__screen.fitSkipped || 0)) > 0, true);

    // The machine refused to shrink further: said.
    await s.send("screen.monitor", { monitor: 0, width: 1280, height: 720, monitorWidth: 1280, monitorHeight: 720, resolutionHeld: "loop", monitors: ONE });
    check("loop: the page says the resolution stays", (await s.page.locator("#status").textContent()).includes("bleibt jetzt"), true);
    await s.context.close();
  }

  // ---- what was stored before ----------------------------------------------------------------------------------------------
  {
    let s = await open({ stored: { ["matgate.screen.resolution." + SERVER]: "auto" } });
    check("old key with auto (the old default): native now", s.query().get("resolution"), "native");
    await s.context.close();
    s = await open({ stored: { ["matgate.screen.resolution." + SERVER]: "1600x900" } });
    check("old key with a mode chosen by hand: kept", s.query().get("resolution"), "1600x900");
    await s.context.close();
    s = await open({ stored: { ["matgate.screen.resolution.v2." + SERVER]: "auto", ["matgate.screen.monitor." + SERVER]: "0" } });
    check("v2 key with auto: auto", s.query().get("resolution"), "auto");
    check("the old monitor key (stored for every monitor shown) is no choice", s.query().has("monitor"), false);
    await s.context.close();
    s = await open({ kind: "display", lang: "en", text: { resolutionAuto: "Fit to window", resolutionNative: "As on the machine" } });
    check("remote desktop: still fits itself", s.query().get("resolution"), "auto");
    check("remote desktop: no mark", s.query().has("selfMark"), false);
    check("remote desktop: its choices", await s.page.evaluate(() => [...document.getElementById("resolution").options].slice(0, 2).map(o => o.value)), ["auto", "native"]);
    await s.context.close();
  }

  // ---- moves say for which picture they were computed ------------------------------------------------------------------------
  {
    const s = await open();
    await s.useInput();
    const moves = s.sent("screen.input").filter(f => f.data.t === "m");
    check("moves carry w/h", moves.length > 0 && moves.every(f => f.data.w === 1600 && f.data.h === 900), true);

    // A move computed for 1600 x 900 goes out a frame later - after the machine said 1280 x 720 in between: it still says 1600 x 900, with x/y of that picture (the machine scales it).
    s.got.length = 0;
    const box = await s.page.locator("#screen").boundingBox();
    await s.page.evaluate(() => {
      const raf = window.requestAnimationFrame.bind(window);
      window.__held = [];
      window.requestAnimationFrame = callback => { window.__held.push(callback); return 0; };
      window.__release = () => { window.requestAnimationFrame = raf; window.__held.splice(0).forEach(callback => callback(performance.now())); };
    });
    await s.page.mouse.move(box.x + box.width / 2 + 10, box.y + box.height / 2 + 10);
    await sleep(100);
    check("moves: held for the next frame", s.sent("screen.input").filter(f => f.data.t === "m").length, 0);
    await s.send("screen.monitor", { monitor: 0, width: 1280, height: 720, monitorWidth: 1280, monitorHeight: 720, monitors: ONE });
    await s.page.evaluate(() => window.__release());
    await sleep(150);
    const late = s.sent("screen.input").filter(f => f.data.t === "m").pop();
    check("moves: the size it was computed for, not the one when it goes out", late && [late.data.w, late.data.h, late.data.x > 800], [1600, 900, true]);
    await s.context.close();
  }

  // ---- the viewer at its own PC -----------------------------------------------------------------------------------------------
  {
    const s = await open();
    check("before: input goes out", (await s.useInput()) > 0, true);
    await s.send("screen.self", { selfView: true, viewerMonitor: 0, monitor: 0 });
    check("self: the note is shown", await s.page.locator("#self-view").isVisible(), true);
    check("self: its words", (await s.page.locator("#self-view-text").textContent()).trim(), SELF);
    check("self: the button", (await s.page.locator("#self-control").textContent()).trim(), "Trotzdem steuern");
    check("self: no input goes out", await s.useInput(), 0);
    check("self: the page flag", await s.page.evaluate(() => window.__screen.selfLocked), true);
    // It stays so when the machine loses the window for a moment (another tab in front).
    await s.send("screen.self", { selfView: false, viewerMonitor: -1, monitor: 0 });
    check("self: still locked when the window is not seen for a moment", await s.useInput(), 0);
    // "Auto" does not go out either.
    await s.page.selectOption("#resolution", "auto");
    s.got.length = 0;
    await s.page.setViewportSize({ width: 1000, height: 700 });
    await sleep(1100);
    check("self: no fit goes out on a resize", s.sent("screen.config").length, 0);

    await s.page.click("#self-control");
    await sleep(150);
    check("control anyway: the note is gone", await s.page.locator("#self-view").isVisible(), false);
    check("control anyway: input goes out", (await s.useInput()) > 0, true);
    await s.send("screen.self", { selfView: true, viewerMonitor: 0, monitor: 0 });
    check("control anyway: a later report does not lock again", (await s.useInput()) > 0, true);
    await s.context.close();
  }
  {
    // English, two monitors, nobody chose one, the viewer on the one shown: the other one is shown.
    const s = await open({ lang: "en", ready: { monitors: TWO } });
    s.got.length = 0;
    await s.send("screen.self", { selfView: true, viewerMonitor: 0, monitor: 0 });
    const moved = s.sent("screen.config").find(f => typeof f.data.monitor === "number");
    check("self, two monitors: another one is shown", moved && moved.data.monitor, 1);
    check("self, English", (await s.page.locator("#self-control").textContent()).trim(), "Control anyway");
    check("self: that is not stored as a choice", await s.page.evaluate(server => localStorage.getItem("matgate.screen.monitor.v2." + server), SERVER), null);

    // The socket is opened anew (a new helper, the line dropped): the monitor shown instead of the viewer's own goes with it.
    const sockets = s.sockets.length;
    s.sockets[s.sockets.length - 1].close();
    for (let i = 0; i < 40 && s.sockets.length === sockets; i++) { await sleep(100); }
    await sleep(300);
    check("self, opened anew: the other monitor goes with the socket", s.query().get("monitor"), "1");
    // A machine that opens the primary one all the same (and the viewer is on it): away again.
    s.got.length = 0;
    await s.send("screen.monitor", { monitor: 0, width: 1600, height: 900, monitorWidth: 1600, monitorHeight: 900, selfView: true, monitors: TWO });
    check("self, opened anew on the viewer's monitor: away again", s.sent("screen.config").filter(f => typeof f.data.monitor === "number").map(f => f.data.monitor), [1]);
    await s.context.close();
  }
  {
    // screen.self before screen.ready (the machine looks at once, the server passes it on before its answer): the list is not known yet - the page moves when it is.
    const s = await open({ ready: { monitors: TWO }, before: [["screen.self", { selfView: true, viewerMonitor: 0, monitor: 0 }]] });
    check("self before ready: locked", await s.page.evaluate(() => window.__screen.selfLocked), true);
    check("self before ready: another monitor once the list is known", s.sent("screen.config").filter(f => typeof f.data.monitor === "number").map(f => f.data.monitor), [1]);
    check("self before ready: the viewer's monitor is kept", await s.page.evaluate(() => window.__screen.viewerMonitor), 0);
    await s.context.close();
  }
  {
    // The person chose the monitor: it stays.
    const s = await open({ ready: { monitors: TWO }, stored: { ["matgate.screen.monitor.v2." + SERVER]: "0" } });
    check("a chosen monitor goes with the socket", s.query().get("monitor"), "0");
    s.got.length = 0;
    await s.send("screen.self", { selfView: true, viewerMonitor: 0, monitor: 0 });
    check("self, monitor chosen: it stays", s.sent("screen.config").some(f => typeof f.data.monitor === "number"), false);
    await s.context.close();
  }

  // ---- monitors -------------------------------------------------------------------------------------------------------------------
  {
    // An older machine opened the first monitor a graphics card lists, which is not the primary one: the page asks for the primary.
    const s = await open({ ready: { monitor: 0, monitors: [{ ...TWO[1], index: 0, primary: false }, { ...TWO[0], index: 1, primary: true }] } });
    check("not the primary one opened: the primary one is asked for", s.sent("screen.config").some(f => f.data.monitor === 1), true);
    await s.context.close();
  }
  {
    const s = await open({ ready: { monitors: TWO } });
    check("two monitors: the picker shows", await s.page.locator("#monitor").isVisible(), true);
    check("two monitors: the next button shows", await s.page.locator("#monitor-next").isVisible(), true);
    check("the primary is named", await s.page.evaluate(() => document.getElementById("monitor").options[0].textContent), "1: 1600×900 · Hauptbildschirm");
    s.got.length = 0;
    await s.page.click("#monitor-next");
    await sleep(150);
    check("next: monitor 2 is asked for", s.sent("screen.config").map(f => f.data.monitor), [1]);
    check("next: kept as the person's choice", await s.page.evaluate(server => localStorage.getItem("matgate.screen.monitor.v2." + server), SERVER), "1");

    s.got.length = 0;
    await s.page.locator("#screen").click();
    await s.page.keyboard.press("Control+Alt+Shift+ArrowRight");
    await sleep(200);
    check("Ctrl+Alt+Shift+Right: the next monitor", s.sent("screen.config").map(f => f.data.monitor), [0]);
    check("Ctrl+Alt+Shift+Right: the arrow does not reach the machine", s.sent("screen.input").some(f => f.data.t === "k" && f.data.s === 0x4d), false);

    // A monitor plugged in: the list follows.
    await s.send("screen.monitors", { monitor: 0, monitors: [...TWO, { index: 2, name: "DISPLAY3", width: 1920, height: 1080, primary: false, left: 1600, top: 0 }] });
    check("screen.monitors: the picker has three", await s.page.evaluate(() => document.getElementById("monitor").options.length), 3);
    await s.send("screen.monitors", { monitor: 0, monitors: ONE });
    check("one monitor left: the picker goes", [await s.page.locator("#monitor").isVisible(), await s.page.locator("#monitor-next").isVisible()], [false, false]);
    await s.context.close();
  }

  // ---- a remote desktop moving its pointer by itself ------------------------------------------------------------------------------
  {
    const s = await open({ kind: "display", lang: "en", text: { resolutionAuto: "Fit to window", resolutionNative: "As on the machine" } });
    await s.send("screen.pointer", { visible: true, local: true });
    await s.send("screen.pointer", { x: 800, y: 450, server: true });
    const drawn = await s.page.evaluate(() => ({
      shown: !document.getElementById("pointer").classList.contains("hidden"),
      cursor: document.getElementById("screen").style.cursor,
      at: window.__screen.serverPointer,
    }));
    check("server pointer: drawn where the session has it", drawn, { shown: true, cursor: "none", at: { x: 800, y: 450 } });
    // (The session's pointer shows: screen.pointer local, as Matgate says it with every shape - sent before the move above in a real session, see below.)
    const box = await s.page.locator("#screen").boundingBox();
    await s.page.mouse.move(box.x + 10, box.y + 10);
    await s.page.mouse.move(box.x + 20, box.y + 20);
    await sleep(150);
    check("server pointer: gone when the mouse moves", await s.page.evaluate(() => document.getElementById("pointer").classList.contains("hidden")), true);
    // Where this page put the pointer itself: nothing is drawn.
    const last = s.sent("screen.input").filter(f => f.data.t === "m").pop();
    await s.send("screen.pointer", { x: last.data.x, y: last.data.y, visible: true, server: true });
    check("server pointer: an echo of the own move is no move", await s.page.evaluate(() => document.getElementById("pointer").classList.contains("hidden")), true);

    // The session hid its pointer (a game, a 3D view) and a program moves it: it stays hidden - drawn nowhere, and not shown again when the mouse moves.
    await s.send("screen.pointer", { visible: false, local: true });
    await s.send("screen.pointer", { x: 300, y: 200, server: true });
    check("hidden server pointer: not drawn", await s.page.evaluate(() => document.getElementById("pointer").classList.contains("hidden")), true);
    await s.page.mouse.move(box.x + 60, box.y + 60);
    await sleep(150);
    check("hidden server pointer: still hidden after a move of the mouse", await s.page.evaluate(() => document.getElementById("screen").style.cursor), "none");
    await s.context.close();
  }

  await b.close();
  console.log(failures.length ? "FAILED: " + failures.join(", ") : "all ok");
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.log("ERROR: " + e.stack); process.exit(1); });
