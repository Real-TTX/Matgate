// Step 11 B, the viewer's side: while the customer is asked about permanent access (desk.permanent asked, granted
// or registered) the host drops all input of the viewer, and the browser page says so ("Eingaben pausiert, bis der
// Kunde antwortet.") and sends no mouse or keyboard input - without changing the mode (view/control). With done,
// declined, timeout, failed, cancelled, refused, or the end of the session it is over, and the mode counts again.
//
// Needs no Matgate and no agent: the page is taken from Matgate/Agent/AgentScreenPage.cs, served by Playwright under
// a made-up loopback address (WebCodecs need a secure context), and its socket is played by the test (page.routeWebSocket). So it runs anywhere:
//   node tests/desk-input-paused.js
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
const words = endpoint.match(/permPaused = de \? "([^"]+)" : "([^"]+)"/);
const GERMAN = "Eingaben pausiert, bis der Kunde antwortet.";
const ENGLISH = "Input paused until the customer answers.";
check("the text exists in both languages", words && [words[1], words[2]], [GERMAN, ENGLISH]);

const encodeAttr = value => value.replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;");
const SERVER = "aaaaaaaa-0000-4000-8000-000000000001";
const pageHtml = text => html
  .replace("__TOUCHGUARD__", "").replace("__LANG__", text ? "de" : "en").replace("__TITLE__", "Test")
  .replace("__SERVER__", SERVER).replace("__KIND__", "agent").replace("__BASE__", "/api/agent/" + SERVER)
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

(async () => {
  let b;
  try { b = await chromium.launch({ headless: true }); }
  catch (e) { console.log("no browser: " + e.message); process.exit(2); }

  // One page: what the "server" sends is told by `permanent`, what the page sent comes in `got`.
  const open = async (mode, text) => {
    const context = await b.newContext({ viewport: { width: 1200, height: 800 } });
    const page = await context.newPage();
    page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
    if (process.env.DEBUG_PAGE) { page.on("console", m => console.log("console: " + m.text())); page.on("requestfailed", r => console.log("failed: " + r.url())); page.on("request", r => console.log("req: " + r.url())); }
    const state = { got: [], sockets: [] };
    await page.route("http://127.0.0.1:18199/**", route => {
      const url = route.request().url();
      if (/\/open-sessions/.test(url)) { return route.fulfill({ json: { sessions: [] } }); }
      if (/\/screen(\?|$)/.test(url)) { return route.fulfill({ contentType: "text/html; charset=utf-8", body: pageHtml(text) }); }
      return route.fulfill({ status: 404, body: "" });
    });
    await page.routeWebSocket(/screen-socket/, ws => {
      state.sockets.push(ws);
      ws.onMessage(message => { state.got.push(readFrame(Buffer.isBuffer(message) ? message : Buffer.from(message))); });
      ws.send(frame("desk.mode", { mode, reason: "start" }));
      ws.send(frame("screen.ready", { width: 1600, height: 900, monitor: 0, monitors: [{ index: 0, width: 1600, height: 900 }], audio: false }));
    });
    await page.goto("http://127.0.0.1:18199/agent/" + SERVER + "/screen?mode=" + mode, { waitUntil: "load" });
    for (let i = 0; i < 40 && !state.sockets.length; i++) { await sleep(100); }
    await sleep(300);
    state.page = page;
    state.context = context;
    state.permanent = async (permanentState, reason) => {
      state.sockets[state.sockets.length - 1].send(frame("desk.permanent", { state: permanentState, reason: reason || "", deskId: "" }));
      await sleep(150);
    };
    // Mouse and keyboard on the picture; what of it reached the "server" as input.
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
    state.shown = async () => ({
      visible: await page.locator("#desk-paused").isVisible(),
      text: (await page.locator("#desk-paused").textContent()).trim(),
      mode: await page.evaluate(() => window.__screen.deskMode),
      cursor: await page.evaluate(() => getComputedStyle(document.getElementById("screen")).cursor),
    });
    return state;
  };

  // ---- control mode, English page ------------------------------------------------------------------------------------
  {
    const s = await open("control", null);
    check("control: before an offer the page says nothing", (await s.shown()).visible, false);
    check("control: before an offer input goes out", (await s.useInput()) > 0, true);

    await s.permanent("asked");
    let shown = await s.shown();
    check("asked: the note is shown", shown.visible, true);
    check("asked: in English", shown.text, ENGLISH);
    check("asked: the mode stays control", shown.mode, "control");
    check("asked: the pointer says it is locked", shown.cursor, "not-allowed");
    check("asked: no input is sent", await s.useInput(), 0);
    check("asked: the page flag", await s.page.evaluate(() => window.__screen.inputPaused), true);

    await s.permanent("granted");
    check("granted: still paused", (await s.shown()).visible, true);
    check("granted: no input is sent", await s.useInput(), 0);
    await s.permanent("registered");
    check("registered: still paused", (await s.shown()).visible, true);
    check("registered: no input is sent", await s.useInput(), 0);

    await s.permanent("done");
    shown = await s.shown();
    check("done: the note is gone", shown.visible, false);
    check("done: the mode is still control", shown.mode, "control");
    check("done: the pointer is not locked", shown.cursor !== "not-allowed", true);
    check("done: input goes out again", (await s.useInput()) > 0, true);
    await s.context.close();
  }

  // ---- every end of an offer lifts the pause; the viewer stays in view mode throughout --------------------------------
  for (const [end, reason] of [["declined", ""], ["timeout", ""], ["failed", "cancelled"], ["failed", "install_failed"], ["refused", "pending"]]) {
    const s = await open("view", null);
    await s.permanent("asked");
    let shown = await s.shown();
    check(end + "/" + reason + ": asked in view mode shows the note", [shown.visible, shown.mode], [true, "view"]);
    // The viewer asks for control meanwhile: that is no input, it goes on.
    s.got.length = 0;
    await s.page.evaluate(() => document.getElementById("desk-request").click());
    await sleep(200);
    check(end + "/" + reason + ": a request for control is still sent", s.got.some(f => f.op === "desk.requestControl"), true);
    await s.permanent(end, reason);
    shown = await s.shown();
    check(end + "/" + reason + ": the note is gone", shown.visible, false);
    check(end + "/" + reason + ": the mode is still view", shown.mode, "view");
    await s.context.close();
  }

  // ---- a new offer pauses again; the end of the session lifts it too; a lost connection does not keep it ---------------
  {
    const s = await open("control", null);
    await s.permanent("asked");
    await s.permanent("declined");
    check("second offer: free after the first was declined", (await s.useInput()) > 0, true);
    await s.permanent("asked");
    check("second offer: paused again", [(await s.shown()).visible, await s.useInput()], [true, 0]);
    s.sockets[s.sockets.length - 1].send(frame("screen.ended", { reason: "closed" }));
    await sleep(300);
    check("session end: the note is gone", (await s.shown()).visible, false);
    await s.context.close();
  }
  {
    const s = await open("control", null);
    await s.permanent("asked");
    check("connection lost: paused before", (await s.shown()).visible, true);
    s.sockets[s.sockets.length - 1].close();
    for (let i = 0; i < 20 && s.sockets.length < 2; i++) { await sleep(200); }
    await sleep(300);
    check("connection lost: the page connected again", s.sockets.length >= 2, true);
    check("connection lost: the note does not outlive the socket", (await s.shown()).visible, false);
    await s.context.close();
  }

  // ---- full screen: the note sits below the bar that comes down, never over it ------------------------------------------
  {
    const s = await open("control", null);
    await s.permanent("asked");
    const geometry = () => s.page.evaluate(() => {
      const note = document.getElementById("desk-paused").getBoundingClientRect();
      const bar = document.querySelector(".bar").getBoundingClientRect();
      return { noteTop: note.top, barBottom: bar.bottom };
    });
    await s.page.evaluate(() => { document.body.classList.add("fs"); document.querySelector(".bar").classList.add("show"); });
    await sleep(500);
    let g = await geometry();
    check("full screen with the bar down: the note is below the bar", g.noteTop >= g.barBottom, true);
    await s.page.evaluate(() => document.querySelector(".bar").classList.remove("show"));
    await sleep(500);
    g = await geometry();
    check("full screen with the bar away: the note is at the top again", g.noteTop < 20, true);
    await s.context.close();
  }

  // ---- German page -------------------------------------------------------------------------------------------------
  {
    const s = await open("control", { permPaused: GERMAN });
    await s.permanent("asked");
    const shown = await s.shown();
    check("German: the note", [shown.visible, shown.text], [true, GERMAN]);
    await s.context.close();
  }

  await b.close();
  console.log(failures.length ? "FAILED: " + failures.join(", ") : "all ok");
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.log("ERROR: " + e.stack); process.exit(1); });
