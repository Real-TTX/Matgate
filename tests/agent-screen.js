// The agent's screen: the machine's desktop as H.264 video in the browser, with mouse, keyboard, touch,
// sound and a clipboard that works both ways. The real agent runs on this machine, bound to 127.0.0.1,
// in test mode (MATGATE_AGENT_SCREEN_TEST=1): it shows a generated picture on two "monitors" instead of
// the real desktop, plays a test tone instead of the machine's sound, and reports every input and every
// clipboard change back instead of doing it - a test must not move anyone's mouse or overwrite anyone's
// clipboard. What it checks is the whole way: agent -> Matgate (Docker) -> browser (WebCodecs) and back.
// The screen runs in a helper process of the agent, as it does for a LocalSystem service (MATGATE_AGENT_SCREEN_HOST=1;
// SCREEN_DIRECT=1 keeps it in the agent's own process instead).
const { chromium } = require("playwright-core");
const { spawn, execFileSync } = require("child_process");
const fs = require("fs");
const os = require("os");
const path = require("path");
const BASE = "http://127.0.0.1:18091";
const NAME = "Test-Bildschirm";
const TOKEN = "test-screen-token-" + Date.now();
const PORT = 17489;
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};

const AGENT_EXE = path.join(__dirname, "..", "agent", "Matgate.Agent", "bin", "Debug", "net10.0-windows", "matgate-agent.exe");
const work = fs.mkdtempSync(path.join(os.tmpdir(), "matgate-screen-test-"));
fs.writeFileSync(path.join(work, "matgate-agent.json"), JSON.stringify({
  Port: PORT, ListenAddress: "127.0.0.1", Token: TOKEN, Name: NAME, Roots: [], Terminals: [],
}, null, 2));

let agent;
(async () => {
  execFileSync("dotnet", ["build", path.join(__dirname, "..", "agent", "Matgate.Agent", "Matgate.Agent.csproj"), "-nologo", "-v", "q"], { stdio: "inherit" });
  agent = spawn(AGENT_EXE, ["--config", path.join(work, "matgate-agent.json")], {
    stdio: ["ignore", "pipe", "pipe"],
    env: { ...process.env, MATGATE_AGENT_SCREEN_TEST: "1", MATGATE_AGENT_SCREEN_HOST: process.env.SCREEN_DIRECT === "1" ? "0" : "1" },
  });
  let agentLog = "";
  agent.stdout.on("data", d => { agentLog += d; });
  agent.stderr.on("data", d => { agentLog += d; });
  for (let i = 0; i < 40 && !/listening on/.test(agentLog); i++) { await sleep(250); }
  check("the agent starts on loopback", /listening on:\s+127\.0\.0\.1:17489/.test(agentLog), true);
  if (!/listening on/.test(agentLog)) { console.log("agent output: " + agentLog.slice(-2000)); }

  let b; try { b = await chromium.launch({ headless: true, args: ["--autoplay-policy=no-user-gesture-required"] }); }
  catch { b = await chromium.launch({ headless: true }); }
  // A screen of its own (by default a headless browser's screen is its viewport): the page tells a window the person resized from a screen that changed.
  const context = await b.newContext({ viewport: { width: 1400, height: 900 }, screen: { width: 2560, height: 1440 }, permissions: ["clipboard-read", "clipboard-write"] });
  const page = await context.newPage();
  page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
  await page.goto(BASE + "/login", { waitUntil: "networkidle" });
  await page.fill("input[name=\"username\"]", "admin");
  await page.fill("input[name=\"password\"]", "test-only-pw");
  await Promise.all([page.waitForURL(u => !/login/.test(u.toString()), { timeout: 20000 }), page.click(".login-submit")]);
  await sleep(1200);

  const servers = () => page.evaluate(async () => {
    const text = await (await fetch("/", { credentials: "same-origin" })).text();
    return JSON.parse(text.match(/const availableServers = (\[.*?\]);/s)[1]);
  });
  const existing = (await servers()).find(s => s.name === NAME);
  await page.goto(BASE + (existing ? "/admin/servers/" + existing.id : "/admin/servers/new"), { waitUntil: "networkidle" });
  await sleep(500);
  await page.evaluate(([name, secret, port]) => {
    const set = (field, value) => {
      const el = [...document.querySelectorAll("[name='" + field + "']")].find(e => !e.disabled) || document.querySelector("[name='" + field + "']");
      el.value = value;
      el.dispatchEvent(new Event("change", { bubbles: true }));
    };
    document.querySelector("[data-protocol-option='Agent']").click();
    set("name", name);
    set("host", "host.docker.internal");
    set("port", String(port));
    set("targetPassword", secret);
    document.querySelector("[name='name']").form.requestSubmit();
  }, [NAME, TOKEN, PORT]);
  await sleep(2000);
  const server = (await servers()).find(s => s.name === NAME);
  check("the connection is saved", !!server, true);

  // --- The overview offers the screen.
  const status = await page.evaluate(async id => (await fetch("/api/agent/" + id + "/status", { credentials: "same-origin" })).json(), server.id);
  check("the agent offers its screen", (status.plugins || []).filter(p => p.kind === "screen").map(p => p.title), ["Bildschirm"]);
  await page.goto(BASE + "/?open=" + server.id, { waitUntil: "networkidle" });
  await sleep(3000);
  check("the overview shows a Bildschirm tile", await page.evaluate(() => !!document.querySelector(".connection-panel:not(.hidden) .agent-home [data-agent-screen]")), true);
  if (await page.evaluate(() => !!document.querySelector(".connection-panel:not(.hidden) .agent-home [data-agent-screen]"))) {
    await page.locator(".connection-panel:not(.hidden) .agent-home [data-agent-screen]").click();
    await sleep(2500);
    const tabFrame = page.frames().find(f => /\/agent\/.+\/screen/.test(f.url()));
    check("which opens the screen in a tab of its own", !!tabFrame, true);
    const allowed = await page.evaluate(() => [...document.querySelectorAll(".shell-page-panel iframe")].map(f => f.allow).find(a => /clipboard-write/.test(a)) || "");
    check("the tab may use the clipboard, full screen and sound", /clipboard-read/.test(allowed) && /fullscreen/.test(allowed) && /autoplay/.test(allowed), true);
    if (tabFrame) {
      for (let i = 0; i < 20 && (await tabFrame.evaluate(() => window.__screen.frames)) < 3; i++) { await sleep(300); }
      check("and shows the picture there", (await tabFrame.evaluate(() => window.__screen.frames)) >= 3, true);
      // In the shell the page has no bar of its own: Matgate's session toolbar steers it, as for RDP.
      check("inside the shell the page shows no bar of its own", await tabFrame.evaluate(() => getComputedStyle(document.querySelector(".bar")).display), "none");
      for (let i = 0; i < 20 && !(await page.evaluate(() => !!document.querySelector("#connection-tab-actions [data-action='resolution']"))); i++) { await sleep(300); }
      const actions = await page.evaluate(() => [...document.querySelectorAll("#connection-tab-actions [data-action]")].map(b => b.dataset.action));
      await page.screenshot({ path: path.join(work, "screen-shell.png") });
      check("the session toolbar carries the screen's actions", ["agent-overview", "fullscreen", "resolution", "sound", "clipboard", "disconnect"].every(a => actions.includes(a)) ? true : actions, true);
      await page.evaluate(() => { const b = document.querySelector("#connection-tab-actions [data-action='resolution']"); b ? b.click() : document.querySelector("[data-action='more'], .tab-action-overflow-trigger")?.click(); });
      await sleep(400);
      const firstChoices = await page.evaluate(() => [...document.querySelectorAll(".resolution-option")].filter(b => b.offsetParent).map(b => b.textContent));
      check("its resolution button opens the resolution dialog: fit to window with a scale first, no list of sizes in the way",
        [/An Fenster anpassen|Fit to window/.test(firstChoices[0] || ""), firstChoices.includes("1920 × 1080"), await page.evaluate(() => [...document.querySelectorAll(".resolution-scale-preset")].filter(b => b.offsetParent).length)], [true, false, 6]);
      // The fastest response (fewer colours) is one of Matgate's own engine for RDP and VNC - not an agent's.
      check("its picture quality: three cards in one row, without the fastest response", await page.evaluate(() => {
        const row = document.querySelector("#resolution-extra .resolution-seg--cards");
        return row ? [row.children.length, new Set([...row.children].map(i => Math.round(i.getBoundingClientRect().top))).size, /Fastest|Schnellste/.test(row.textContent)] : null;
      }), [3, 1, false]);
      // The machine's modes are behind a button.
      await page.evaluate(() => document.querySelector("[data-fixed-sizes]").click());
      await sleep(200);
      const dialog = await page.evaluate(() => [...document.querySelectorAll(".resolution-option")].filter(b => b.offsetParent).map(b => b.textContent));
      check("and the machine's modes behind a button", dialog.includes("An Fenster anpassen") || dialog.includes("Fit to window") ? dialog.includes("1920 × 1080") : dialog, true);
      // An agent's PC keeps its resolution by default ("An Fenster anpassen" only scales the picture); changing it is a choice of its own.
      check("an agent's PC starts as it is", await tabFrame.evaluate(() => window.MatgateScreen.state().resolution), "native");
      await page.evaluate(() => [...document.querySelectorAll(".resolution-option")].find(b => /Auflösung des PCs anpassen|Adapt the PC's resolution/.test(b.textContent))?.click());
      await sleep(600);
      check("and a choice there reaches the page", await tabFrame.evaluate(() => window.MatgateScreen.state().resolution), "auto");
      await tabFrame.evaluate(() => window.MatgateScreen.setResolution("native"));
      const soundBefore = await tabFrame.evaluate(() => window.MatgateScreen.state().sound);
      await page.evaluate(() => document.querySelector("#connection-tab-actions [data-action='sound']")?.click());
      await sleep(800);
      check("the sound button switches the page's sound", await tabFrame.evaluate(() => window.MatgateScreen.state().sound), !soundBefore);
    }
  }

  // --- The screen page on its own (as the tab shows it): picture first. At the machine's own resolution for now;
  // fitting it to the window comes further down.
  await context.addInitScript(id => localStorage.setItem("matgate.screen.resolution.v2." + id, "native"), server.id);
  const view = await context.newPage();
  view.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
  await view.goto(BASE + "/agent/" + server.id + "/screen", { waitUntil: "domcontentloaded" });
  for (let i = 0; i < 30 && (await view.evaluate(() => window.__screen.frames)) < 5; i++) { await sleep(300); }
  check("a second window takes the screen over and the first is told so", await page.evaluate(() => {
    const frame = [...document.querySelectorAll(".shell-page-panel iframe")].find(f => /\/screen/.test(f.src));
    return frame ? frame.contentDocument.getElementById("notice-text").textContent : "";
  }).then(t => /anderes Fenster|Another window/.test(t)), true);
  check("pictures arrive and are decoded", (await view.evaluate(() => window.__screen.frames)) >= 5, true);
  const picture = () => view.evaluate(() => {
    const canvas = document.getElementById("screen");
    const pixels = canvas.getContext("2d").getImageData(0, 0, canvas.width, canvas.height).data;
    let bright = 0;
    for (let i = 0; i < pixels.length; i += 4 * 97) { if (pixels[i] + pixels[i + 1] + pixels[i + 2] > 120) { bright++; } }
    return { width: canvas.width, height: canvas.height, content: bright > 50 };
  });
  check("in the monitor's size, with the generated picture on it", await picture(), { width: 1280, height: 720, content: true });
  const count = await view.evaluate(() => window.__screen.frames);
  await sleep(1500);
  check("and keep coming while the picture moves", (await view.evaluate(() => window.__screen.frames)) - count >= 5, true);
  check("the notice is gone once the picture is there", await view.evaluate(() => document.getElementById("notice").classList.contains("hidden")), true);
  check("the machine's cursor shape becomes the page's cursor", await view.evaluate(() => /^url\("?blob:/.test(document.getElementById("screen").style.cursor)), true);

  // --- The machine's windows: a list to switch by (what Alt+Tab is on the machine), and one window as the
  // whole picture. The test agent has three: an editor at 100,80 (640x400), a terminal at 300,200 (501x301)
  // and a minimised calculator (320x480 at 0,0 once it is back).
  for (let i = 0; i < 20 && !(await view.evaluate(() => window.MatgateScreen.state().canWindows)); i++) { await sleep(200); }
  check("the agent knows its windows", await view.evaluate(() => window.MatgateScreen.state().canWindows), true);
  const windowDebug = () => view.evaluate(() => window.__screen.debug.splice(0));
  const windowRows = () => view.evaluate(() => [...document.querySelectorAll("#windows-list .windows-row")].map(row => ({
    id: row.dataset.id, title: row.querySelector(".windows-name").textContent, note: row.querySelector(".windows-note").textContent, on: row.classList.contains("on"),
  })));
  const pickWindow = async id => {
    if (await view.evaluate(() => document.getElementById("windows").classList.contains("hidden"))) { await view.evaluate(() => window.MatgateScreen.toggleWindows()); await sleep(500); }
    await view.evaluate(i => document.querySelector("#windows-list .windows-row[data-id='" + i + "']").click(), id);
  };
  const pictureIs = async (width, height) => {
    for (let i = 0; i < 40; i++) {
      const size = await view.evaluate(() => [document.getElementById("screen").width, document.getElementById("screen").height]);
      if (size[0] === width && size[1] === height) { return size; }
      await sleep(250);
    }
    return view.evaluate(() => [document.getElementById("screen").width, document.getElementById("screen").height]);
  };
  await view.evaluate(() => window.MatgateScreen.toggleWindows());
  for (let i = 0; i < 20 && (await windowRows()).length < 4; i++) { await sleep(200); }
  let rows = await windowRows();
  check("the list: the whole screen first, then the windows", rows.map(row => row.title).slice(1), ["notes.txt - Editor", "Terminal", "Rechner"]);
  check("with the program, which one is in front and which is minimised", [rows[0].on, /notepad/.test(rows[1].note) && /front|vorn/.test(rows[1].note), /minimi/.test(rows[3].note)], [true, true, true]);
  await windowDebug();
  await pickWindow("102");
  await sleep(700);
  check("picking a window brings it to the front, and the list closes", [(await windowDebug()).filter(line => /^window/.test(line)), await view.evaluate(() => document.getElementById("windows").classList.contains("hidden"))], [["window 102 front"], true]);
  check("the picture stays the whole screen", await pictureIs(1280, 720), [1280, 720]);
  // "Only the chosen window": the window in front becomes the whole picture - with even sides.
  await view.evaluate(() => window.MatgateScreen.toggleWindows());
  await sleep(500);
  await view.evaluate(() => document.getElementById("windows-only").click());
  check("one window only: the picture is that window", await pictureIs(500, 300), [500, 300]);
  check("and the page says which", await view.evaluate(() => window.MatgateScreen.state().windowOnly), "102");
  await view.evaluate(() => window.MatgateScreen.toggleWindows());
  await sleep(300);
  await windowDebug();
  const cropBox = await view.locator("#screen").boundingBox();
  await view.mouse.move(cropBox.x + cropBox.width * 10.5 / 500, cropBox.y + cropBox.height * 20.5 / 300);
  await sleep(500);
  const cropMove = ((await windowDebug()).filter(line => /^move /.test(line)).pop() || "").replace("move ", "").split(",").map(Number);
  check("the mouse moves inside that window (it starts at 300,200)", Math.abs(cropMove[0] - 310) <= 1 && Math.abs(cropMove[1] - 220) <= 1 ? true : cropMove, true);
  await pickWindow("101");
  check("another window: the picture follows", await pictureIs(640, 400), [640, 400]);
  await pickWindow("103");
  check("a minimised window comes back and is shown", await pictureIs(320, 480), [320, 480]);
  await view.evaluate(() => window.MatgateScreen.toggleWindows());
  await sleep(500);
  rows = await windowRows();
  check("the list marks the window that is the picture", rows.filter(row => row.on).map(row => row.id), ["103"]);
  await view.screenshot({ path: path.join(work, "screen-windows.png") });
  await pickWindow("0");
  check("\"the whole screen\" is the whole screen again", await pictureIs(1280, 720), [1280, 720]);
  check("and no window is the picture", await view.evaluate(() => window.MatgateScreen.state().windowOnly), "");
  await view.evaluate(() => { localStorage.setItem("matgate.screen.window.only", "0"); document.getElementById("windows-only").checked = false; });
  check("the monitor keeps its own size in the list of monitors", await view.evaluate(() => document.querySelector("#monitor option").textContent.replace(/ · .*/, "")), "1: 1280×720");

  // --- Two monitors: a choice, and switching shows the other one. The primary one says so.
  check("two monitors: the choice is offered", await view.evaluate(() => [...document.querySelectorAll("#monitor option")].map(o => o.textContent.replace(/ · .*/, ""))), ["1: 1280×720", "2: 800×600"]);
  check("the primary one is named", await view.evaluate(() => / · (Hauptbildschirm|main)$/.test(document.querySelector("#monitor option").textContent)), true);
  await view.selectOption("#monitor", "1");
  for (let i = 0; i < 20 && (await picture()).width !== 800; i++) { await sleep(300); }
  check("choosing the second shows the second", (await picture()).width + "x" + (await picture()).height, "800x600");

  const debug = () => view.evaluate(() => window.__screen.debug.splice(0));
  await debug();
  // --- Mouse: a click in the middle lands in the middle of that monitor (it starts at x=1280).
  const box = await view.locator("#screen").boundingBox();
  await view.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
  await sleep(600);
  let reported = await debug();
  const move = reported.find(line => /^move /.test(line)) || "";
  const [mx, my] = move.replace("move ", "").split(",").map(Number);
  check("a click moves the machine's mouse to the same spot", Math.abs(mx - 1680) <= 2 && Math.abs(my - 300) <= 2, true);
  check("and clicks there", reported.filter(line => /^button/.test(line)), ["button 0 down", "button 0 up"]);
  await view.mouse.click(box.x + 10, box.y + 10, { button: "right" });
  await sleep(400);
  check("the right button is the right button", (await debug()).filter(line => /^button/.test(line)), ["button 2 down", "button 2 up"]);
  await view.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await view.mouse.wheel(0, 100);
  await sleep(400);
  check("one wheel notch scrolls one notch", (await debug()).filter(line => /^wheel/.test(line)), ["wheel -120,0"]);

  // --- Keyboard: as key positions, so the machine's layout applies.
  await view.keyboard.press("a");
  await view.keyboard.press("ArrowLeft");
  await view.keyboard.press("Shift+Digit7");
  await sleep(400);
  check("keys go as scan codes (A, arrow left extended, Shift+7)", (await debug()).filter(line => /^key/.test(line)),
    ["key 1e down", "key 1e up", "key 4be down", "key 4be up", "key 2a down", "key 08 down", "key 08 up", "key 2a up"]);
  await view.keyboard.down("Control");
  await sleep(150);
  await view.evaluate(() => window.dispatchEvent(new Event("blur")));
  await sleep(400);
  await view.keyboard.up("Control");
  check("leaving the page lets go of a held key (no stuck Ctrl)", (await debug()).filter(line => /^key/.test(line)), ["key 1d down", "key 1d up"]);

  // --- Clipboard, this device -> machine: Ctrl+V with text puts it on the machine's clipboard and pastes it there.
  const pasteEvent = (kind, value) => view.evaluate(([k, v]) => {
    const dt = new DataTransfer();
    if (k === "text") { dt.setData("text/plain", v); }
    else { v.forEach(([name, size]) => dt.items.add(new File([new Uint8Array(size).fill(65)], name, { type: "application/octet-stream" }))); }
    document.getElementById("sink").dispatchEvent(new ClipboardEvent("paste", { clipboardData: dt, bubbles: true, cancelable: true }));
  }, [kind, value]);
  // Text on this device's clipboard, then Ctrl+V: the browser's own paste event carries it.
  await view.evaluate(() => navigator.clipboard.writeText("Hallo vom Browser ä€"));
  await view.keyboard.press("Control+v");
  await sleep(1200);
  reported = await debug();
  check("text pasted here lands on the machine's clipboard", reported.filter(line => /^clipboard/.test(line)), ["clipboard text Hallo vom Browser ä€"]);
  check("and is pasted there once with Ctrl+V", reported.filter(line => /^key 2f/.test(line)), ["key 2f down", "key 2f up"]);
  check("Ctrl itself goes down and up again", reported.filter(line => /^key 1d/.test(line)).length % 2 === 0 && reported.includes("key 1d down"), true);
  // The test clipboard hands it back as if a program on the machine had copied it: machine -> this device.
  check("text copied on the machine lands on this device's clipboard", await view.evaluate(() => window.__screen.clipboard.slice(-1)[0]), "Hallo vom Browser ä€");
  check("really on the clipboard", await view.evaluate(() => navigator.clipboard.readText()), "Hallo vom Browser ä€");

  // --- Copied on the machine and pasted there again: the machine's clipboard keeps what it has (files, formatting,
  // a large table) - only Ctrl+V goes, even where this device's clipboard could not take it.
  await debug();
  await view.keyboard.press("Control+v");
  await sleep(900);
  reported = await debug();
  check("Ctrl+V after copying on the machine does not overwrite its clipboard", reported.filter(line => /^clipboard/.test(line)), []);
  check("it is pasted there with Ctrl+V alone", reported.filter(line => /^key 2f/.test(line)), ["key 2f down", "key 2f up"]);
  // Something else copied on this device since (here without the page losing the focus, as with the
  // clipboard history): that is what is pasted.
  await view.evaluate(() => navigator.clipboard.writeText("Anders vom Geraet"));
  await view.keyboard.press("Control+v");
  await sleep(1200);
  check("something copied here since is pasted, focus or not", (await debug()).filter(line => /^clipboard/.test(line)), ["clipboard text Anders vom Geraet"]);
  for (let i = 0; i < 20 && (await view.evaluate(() => window.__screen.clipboard.slice(-1)[0])) !== "Anders vom Geraet"; i++) { await sleep(200); }
  // Away from the page and back, with something else on this device's clipboard: that is pasted.
  await view.evaluate(() => window.dispatchEvent(new Event("blur")));
  await view.evaluate(() => navigator.clipboard.writeText("Neu vom Geraet"));
  await view.keyboard.press("Control+v");
  await sleep(1200);
  check("after leaving the page, what this device copied is pasted", (await debug()).filter(line => /^clipboard/.test(line)), ["clipboard text Neu vom Geraet"]);
  // Away and back with the machine's text still here: Ctrl+V alone again.
  for (let i = 0; i < 20 && (await view.evaluate(() => window.__screen.clipboard.slice(-1)[0])) !== "Neu vom Geraet"; i++) { await sleep(200); }
  await view.evaluate(() => window.dispatchEvent(new Event("blur")));
  await view.keyboard.press("Control+v");
  await sleep(900);
  check("the machine's own text is not sent back to it", (await debug()).filter(line => /^clipboard/.test(line)), []);

  // --- Ctrl+V with nothing on this device's clipboard: the key press goes on as it is.
  await view.evaluate(() => navigator.clipboard.writeText(""));
  await debug();
  await view.keyboard.press("Control+v");
  await sleep(700);
  check("Ctrl+V without a paste event goes on as a key press", (await debug()).filter(line => /^key/.test(line)), ["key 1d down", "key 2f down", "key 2f up", "key 1d up"]);

  // --- Files: pasted here, they become files on the machine's clipboard (CF_HDROP), pasted where the machine is.
  // Files cannot be put on a clipboard from a test: the paste event is made by hand, as the browser would send it.
  await view.evaluate(() => document.getElementById("sink").focus());
  // Files on this device's clipboard were copied somewhere else: the page has lost the focus in between.
  await view.evaluate(() => window.dispatchEvent(new Event("blur")));
  await pasteEvent("files", [["Bericht.txt", 5], ["Gross.bin", 600000]]);
  for (let i = 0; i < 40 && !(await view.evaluate(() => window.__screen.debug.some(l => /^clipboard files/.test(l)))); i++) { await sleep(300); }
  reported = await debug();
  check("pasted files arrive whole on the machine and go on its clipboard", reported.find(line => /^clipboard files/.test(line)), "clipboard files Bericht.txt:5|Gross.bin:600000");
  check("and are pasted there", reported.filter(line => /^key 2f/.test(line)), ["key 2f down", "key 2f up"]);
  // Back again: files copied on the machine are offered for download (a browser cannot put files on a clipboard).
  await sleep(800);
  // Nothing opens and nothing comes down by itself: a button in the bar has them.
  check("files copied on the machine open no window by themselves", await view.evaluate(() => document.getElementById("toast").classList.contains("hidden")), true);
  check("a button in the bar says how many there are", await view.evaluate(() => { const b = document.getElementById("clip-files"); return [b.classList.contains("hidden"), b.textContent]; }), [false, "2"]);
  check("the shell can list them too", await view.evaluate(() => window.MatgateScreen.remoteFiles().map(f => f.name)), ["Bericht.txt", "Gross.bin"]);
  await view.click("#clip-files");
  const offered = await view.evaluate(() => [...document.querySelectorAll("#toast [data-download]")].map(a => ({ name: a.getAttribute("download"), href: a.getAttribute("href") })));
  check("files copied on the machine are offered for download", offered.map(o => o.name), ["Bericht.txt", "Gross.bin"]);
  if (offered.length === 2) {
    const sizes = await view.evaluate(async list => Promise.all(list.map(async o => {
      const response = await fetch(o.href, { credentials: "same-origin" });
      const bytes = new Uint8Array(await response.arrayBuffer());
      return [response.status, bytes.length, bytes.every(b => b === 65), response.headers.get("content-disposition") || ""];
    })), offered);
    check("and download complete, in pieces from the machine", sizes.map(s => s.slice(0, 3)), [[200, 5, true], [200, 600000, true]]);
    check("under their own names", /Bericht\.txt/.test(sizes[0][3]), true);
    const forged = await view.evaluate(async href => (await fetch(href.replace(/token=[^&]+/, "token=falsch"), { credentials: "same-origin" })).status, offered[0].href);
    check("but not with a made-up token", forged, 404);
  }

  // --- Sound: on by default, it starts with the first click into the page (browsers want one).
  const packets = () => view.evaluate(() => window.__screen.audio);
  check("sound is on after the first click", await view.evaluate(() => document.getElementById("sound").classList.contains("on")), true);
  let before = await packets();
  await sleep(1000);
  check("and the test tone plays", (await packets()) - before >= 20, true);
  await view.click("#sound");
  await sleep(500);
  before = await packets();
  await sleep(800);
  check("the speaker button switches it off", [await view.evaluate(() => document.getElementById("sound").classList.contains("on")), (await packets()) - before], [false, 0]);
  await view.click("#sound");
  await sleep(1000);
  before = await packets();
  await sleep(800);
  check("and on again", (await packets()) - before >= 20, true);

  // --- Statistics: pictures per second and the way there and back, in the bar.
  const stats = await view.evaluate(() => window.__screen.stats || {});
  check("the bar shows pictures per second and the round trip", [stats.fps > 0, typeof stats.rtt === "number", stats.fpsLimit, /\d+ (B\/s|fps)/.test(await view.evaluate(() => document.getElementById("stats").textContent))], [true, true, 60, true]);
  check("and which encoder works", /^(hardware: .+|software)$/.test(stats.encoder || ""), true);

  // --- Resolution, as RDP does it: "fit to window" sets the machine's monitor to the largest mode that fits.
  const resolutionPicture = async (want, label) => {
    for (let i = 0; i < 25 && JSON.stringify(await picture().then(p => [p.width, p.height])) !== JSON.stringify(want); i++) { await sleep(300); }
    check(label, await picture().then(p => [p.width, p.height]), want);
  };
  check("the monitor's modes are offered", await view.evaluate(() => [...document.querySelectorAll("#resolution option")].map(o => o.value)),
    ["native", "auto", "1920x1080", "1600x900", "1280x1024", "1280x720", "1024x768", "800x600"]);
  await debug();
  await view.selectOption("#resolution", "auto");
  await resolutionPicture([1280, 720], "adapt the PC's resolution: 1400x864 takes 1280x720 on the second monitor");
  check("the monitor really changed", (await debug()).filter(l => /^display/.test(l)), ["display TEST2 1280x720"]);
  // Right after the PC's resolution changed, a change of the picture area is taken for its consequence, not for the person's: the window is resized a moment later.
  await sleep(3200);
  await view.setViewportSize({ width: 1000, height: 700 });
  await resolutionPicture([800, 600], "a smaller window: the monitor goes back to 800x600");
  check("its own mode again", (await debug()).filter(l => /^display/.test(l)), ["display TEST2 restored"]);
  await sleep(3200);
  await view.setViewportSize({ width: 1400, height: 900 });
  await resolutionPicture([1280, 720], "and grows with the window");
  await view.selectOption("#resolution", "1600x900");
  await resolutionPicture([1600, 900], "a mode of one's own");
  check("the choice is kept for this machine", await view.evaluate(id => localStorage.getItem("matgate.screen.resolution.v2." + id), server.id), "1600x900");
  await debug();
  await view.selectOption("#resolution", "native");
  await resolutionPicture([800, 600], "as on the machine: its own mode");
  check("put back", (await debug()).filter(l => /^display/.test(l)), ["display TEST2 restored"]);
  await view.selectOption("#resolution", "auto");
  await resolutionPicture([1280, 720], "fit to window once more");

  // --- Full screen: the picture takes the whole screen, the bar waits above it.
  await view.click("#fullscreen");
  await sleep(1200);
  const full = await view.evaluate(() => ({ full: !!document.fullscreenElement, fs: document.body.classList.contains("fs"), handle: getComputedStyle(document.getElementById("handle")).display !== "none" }));
  check("full screen: page in full screen, bar tucked away, a handle to bring it", full, { full: true, fs: true, handle: true });
  await sleep(1200);
  check("the bar goes up after a moment", await view.evaluate(() => document.querySelector(".bar").classList.contains("show")), false);
  await view.mouse.move(700, 1);
  await sleep(600);
  check("and comes down at the top edge", await view.evaluate(() => document.querySelector(".bar").classList.contains("show")), true);
  await view.evaluate(() => document.exitFullscreen());
  await sleep(800);
  check("leaving full screen brings the bar back", await view.evaluate(() => document.body.classList.contains("fs")), false);

  // --- Ctrl+Alt+Del: from the bar (and from a phone's key bar).
  await debug();
  await view.click("#cad");
  await sleep(500);
  check("Ctrl+Alt+Del reaches the machine", (await debug()).filter(l => l === "sas"), ["sas"]);

  // --- Touch: a tap is a click, a long press the right button, two fingers scroll.
  const phone = await b.newContext({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });
  const tapPage = await phone.newPage();
  await tapPage.goto(BASE + "/login", { waitUntil: "networkidle" });
  await tapPage.fill("input[name=\"username\"]", "admin");
  await tapPage.fill("input[name=\"password\"]", "test-only-pw");
  await Promise.all([tapPage.waitForURL(u => !/login/.test(u.toString()), { timeout: 20000 }), tapPage.click(".login-submit")]);
  await tapPage.goto(BASE + "/agent/" + server.id + "/screen", { waitUntil: "domcontentloaded" });
  for (let i = 0; i < 30 && (await tapPage.evaluate(() => window.__screen.frames)) < 3; i++) { await sleep(300); }
  check("on a phone the picture arrives too", (await tapPage.evaluate(() => window.__screen.frames)) >= 3, true);
  // The window on the computer lost the screen to the phone: its monitor got its own mode back first.
  check("taking over puts the last viewer's resolution back", await tapPage.evaluate(() => [...document.querySelectorAll("#monitor option")].map(o => o.textContent)).then(list => list[1]), "2: 800×600");
  check("with the key bar and the keyboard button", await tapPage.evaluate(() => [getComputedStyle(document.getElementById("keys")).display !== "none", !document.getElementById("keyboard").classList.contains("hidden")]), [true, true]);
  const touchDebug = () => tapPage.evaluate(() => window.__screen.debug.splice(0));
  await touchDebug();

  // --- The key bar (Account -> Key bar; here the default). A shortcut's letter goes as text, and with Ctrl
  // held the agent presses the key that letter sits on - a character alone would be no shortcut.
  const bar = id => tapPage.evaluate(i => document.querySelector("#keys [data-id='" + i + "']").click(), id);
  const typeOnPhone = text => tapPage.evaluate(t => {
    const sink = document.getElementById("sink");
    sink.focus();
    sink.setRangeText(t, sink.value.length, sink.value.length, "end");
    sink.dispatchEvent(new InputEvent("input", { inputType: "insertText", data: t, bubbles: true }));
  }, text);
  const inputs = async () => (await touchDebug()).filter(l => /^(key|text|shortcut|sas)/.test(l));
  await bar("ctrl-c");
  await sleep(400);
  check("key bar: Ctrl+C is Ctrl held and the key of the letter", await inputs(), ["key 1d down", "shortcut c", "key 1d up"]);
  await bar("ctrl");
  await sleep(200);
  check("key bar: a sticky Ctrl goes down and stays", [await inputs(), await tapPage.evaluate(() => document.querySelector("#keys [data-id='ctrl']").classList.contains("on"))], [["key 1d down"], true]);
  await typeOnPhone("z");
  await sleep(400);
  check("key bar: the letter typed next is a shortcut, then Ctrl lets go", [await inputs(), await tapPage.evaluate(() => document.querySelector("#keys [data-id='ctrl']").classList.contains("on"))], [["shortcut z", "key 1d up"], false]);
  await typeOnPhone("z");
  await sleep(400);
  check("key bar: without Ctrl the same letter is text again", await inputs(), ["text z"]);
  await bar("left");
  await sleep(300);
  check("key bar: an arrow is its key", await inputs(), ["key 4be down", "key 4be up"]);
  await bar("win");
  await sleep(300);
  check("key bar: the Windows key is tapped", await inputs(), ["key 5be down", "key 5be up"]);
  await bar("ctrl-alt-delete");
  await sleep(400);
  check("key bar: Ctrl+Alt+Del goes to Windows itself", await inputs(), ["sas"]);
  await tapPage.evaluate(() => document.getElementById("sink").blur());
  await touchDebug();

  const touchBox = await tapPage.locator("#screen").boundingBox();
  const touch = (type, points) => tapPage.evaluate(([t, list]) => {
    const stage = document.getElementById("stage");
    list.forEach(([id, x, y]) => stage.dispatchEvent(new PointerEvent(t, { pointerId: id, pointerType: "touch", clientX: x, clientY: y, bubbles: true, cancelable: true, isPrimary: id === 1 })));
  }, [type, points]);
  const cx = touchBox.x + touchBox.width / 2;
  const cy = touchBox.y + touchBox.height / 2;
  await touch("pointerdown", [[1, cx, cy]]);
  await sleep(80);
  await touch("pointerup", [[1, cx, cy]]);
  await sleep(800);
  check("a tap is a left click", (await touchDebug()).filter(l => /^button/.test(l)), ["button 0 down", "button 0 up"]);
  await touch("pointerdown", [[1, cx, cy]]);
  await sleep(350);
  // Held still: a ring fills until the right click comes - under the finger, or on the phone's touchpad at the
  // cursor, where the click goes.
  check("while held, a ring fills where the click will go", await tapPage.evaluate(() => {
    const ring = document.querySelector(".hold-ring");
    const box = ring ? ring.getBoundingClientRect() : null;
    const stage = document.getElementById("stage").getBoundingClientRect();
    const x = box ? box.left + box.width / 2 : -1;
    const y = box ? box.top + box.height / 2 : -1;
    return [!!ring && ring.classList.contains("show"), x >= stage.left && x <= stage.right && y >= stage.top && y <= stage.bottom];
  }), [true, true]);
  await sleep(450);
  await touch("pointerup", [[1, cx, cy]]);
  await sleep(400);
  check("a long press is the right button", (await touchDebug()).filter(l => /^button/.test(l)), ["button 2 down", "button 2 up"]);
  check("and the ring is gone again", await tapPage.evaluate(() => document.querySelector(".hold-ring").classList.contains("show")), false);
  await touch("pointerdown", [[1, cx - 30, cy], [2, cx + 30, cy]]);
  for (let step = 1; step <= 5; step++) { await touch("pointermove", [[1, cx - 30, cy - step * 12], [2, cx + 30, cy - step * 12]]); await sleep(30); }
  await touch("pointerup", [[1, cx - 30, cy - 60], [2, cx + 30, cy - 60]]);
  await sleep(500);
  const wheel = (await touchDebug()).filter(l => /^wheel/.test(l));
  check("two fingers moving up scroll", wheel.length > 0 && wheel.every(l => /^wheel -\d+,0$/.test(l)) ? true : wheel, true);
  await touch("pointerdown", [[1, cx - 20, cy], [2, cx + 20, cy]]);
  for (let step = 1; step <= 6; step++) { await touch("pointermove", [[1, cx - 20 - step * 20, cy], [2, cx + 20 + step * 20, cy]]); await sleep(30); }
  await touch("pointerup", [[1, cx - 140, cy], [2, cx + 140, cy]]);
  await sleep(300);
  const transform = await tapPage.evaluate(() => document.getElementById("frame").style.transform);
  check("pinching zooms in", /scale\((?!1\))/.test(transform) ? true : transform, true);

  // --- The touchpad (the phone's default, as for RDP): the screen is one large trackpad.
  check("a phone starts in touchpad mode", await tapPage.evaluate(() => window.MatgateScreen.state().pointerMode), "touchpad");
  await tapPage.evaluate(() => { document.getElementById("frame").style.transform = ""; });
  await tapPage.reload({ waitUntil: "domcontentloaded" });
  for (let i = 0; i < 30 && (await tapPage.evaluate(() => window.__screen.frames)) < 3; i++) { await sleep(300); }
  await touchDebug();
  const padBox = await tapPage.locator("#screen").boundingBox();
  const px = padBox.x + padBox.width / 2;
  const py = padBox.y + padBox.height / 2;
  const lastMove = lines => (lines.filter(l => /^move /.test(l)).pop() || "move -1,-1").replace("move ", "").split(",").map(Number);
  // A swipe moves the cursor on from where it is - without clicking.
  for (let step = 0; step <= 6; step++) { await touch(step === 0 ? "pointerdown" : "pointermove", [[1, px + step * 10, py]]); await sleep(30); }
  await touch("pointerup", [[1, px + 60, py]]);
  await sleep(500);
  const swiped = await touchDebug();
  const [ex, ey] = lastMove(swiped);
  check("a swipe moves the cursor, without clicking", [ex > 0, swiped.some(l => /^button/.test(l))], [true, false]);
  check("and the page shows the cursor there", await tapPage.evaluate(() => !document.getElementById("pointer").classList.contains("hidden")), true);
  // A tap clicks where the cursor is, not where the finger touches (here: the far left edge).
  await touch("pointerdown", [[1, padBox.x + 3, padBox.y + padBox.height - 3]]);
  await sleep(60);
  await touch("pointerup", [[1, padBox.x + 3, padBox.y + padBox.height - 3]]);
  await sleep(500);
  const tapped = await touchDebug();
  check("a tap clicks at the cursor", [lastMove(tapped), tapped.filter(l => /^button/.test(l))], [[ex, ey], ["button 0 down", "button 0 up"]]);
  await touch("pointerdown", [[1, px - 30, py], [2, px + 30, py]]);
  await sleep(60);
  await touch("pointerup", [[1, px - 30, py], [2, px + 30, py]]);
  await sleep(500);
  const twoTap = await touchDebug();
  check("two fingers tapped: the right button, at the cursor", [twoTap.filter(l => /^button/.test(l)), (twoTap.filter(l => /^move /.test(l)).pop() || "").replace("move ", "").split(",").map(Number)[0] === ex],
    [["button 2 down", "button 2 up"], true]);
  // Direct touch, as the toolbar's pointer button switches it: a tap clicks where the finger is.
  await tapPage.evaluate(() => window.MatgateScreen.setPointerMode("direct"));
  await touch("pointerdown", [[1, padBox.x + 5, padBox.y + 5]]);
  await sleep(60);
  await touch("pointerup", [[1, padBox.x + 5, padBox.y + 5]]);
  await sleep(500);
  const direct = await touchDebug();
  const [dx, dy] = (direct.filter(l => /^move /.test(l)).pop() || "move 9999,9999").replace("move ", "").split(",").map(Number);
  check("direct touch clicks where the finger is", [dx < 40 && dy < 40, direct.filter(l => /^button/.test(l))], [true, ["button 0 down", "button 0 up"]]);
  // Tap, then touch again and hold: the left button stays down (to select), holding still is no right click;
  // moving drags, lifting lets go.
  // tapMs: how long each tap rests; offset: how far from the tap the finger touches again. The ring for a right
  // click never shows meanwhile.
  const holdAfterTap = async (x, y, taps, tapMs = 60, offset = 0) => {
    await sleep(900);
    await touchDebug();
    for (let i = 0; i < taps; i++) {
      await touch("pointerdown", [[1, x, y]]);
      await sleep(tapMs);
      await touch("pointerup", [[1, x, y]]);
      await sleep(120);
    }
    await touch("pointerdown", [[1, x + offset, y]]);
    let ring = false;
    for (let i = 0; i < 9; i++) { await sleep(100); ring = ring || await tapPage.evaluate(() => document.querySelector(".hold-ring").classList.contains("show")); }
    x += offset;
    const held = (await touchDebug()).filter(l => /^button/.test(l));
    if (ring) { held.push("ring"); }
    for (let step = 1; step <= 4; step++) { await touch("pointermove", [[1, x + step * 12, y]]); await sleep(30); }
    await touch("pointerup", [[1, x + 48, y]]);
    await sleep(400);
    const after = await touchDebug();
    return [held, after.some(l => /^move /.test(l)), after.filter(l => /^button/.test(l))];
  };
  const tapsThen = taps => [...Array(taps)].flatMap(() => ["button 0 down", "button 0 up"]);
  check("direct: tap, then hold - the left button stays down, no right click", await holdAfterTap(px, py, 1), [[...tapsThen(1), "button 0 down"], true, ["button 0 up"]]);
  await tapPage.evaluate(() => window.MatgateScreen.setPointerMode("touchpad"));
  check("touchpad: tap, then hold - the same, at the cursor", await holdAfterTap(px, py, 1), [[...tapsThen(1), "button 0 down"], true, ["button 0 up"]]);
  check("touchpad: tap, tap, then hold - the same", await holdAfterTap(px, py, 2), [[...tapsThen(2), "button 0 down"], true, ["button 0 up"]]);
  check("touchpad: a slow tap (350 ms), then hold - the same, no ring", await holdAfterTap(px, py, 1, 350), [[...tapsThen(1), "button 0 down"], true, ["button 0 up"]]);
  check("touchpad: touching again elsewhere on the pad - the same", await holdAfterTap(px, py, 2, 60, 120), [[...tapsThen(2), "button 0 down"], true, ["button 0 up"]]);
  await tapPage.evaluate(() => window.MatgateScreen.setPointerMode("direct"));
  check("direct: a slow tap, then hold - the same, no ring", await holdAfterTap(px, py, 1, 350), [[...tapsThen(1), "button 0 down"], true, ["button 0 up"]]);
  check("direct: tap, tap, then hold a little off - the same", await holdAfterTap(px, py, 2, 60, 40), [[...tapsThen(2), "button 0 down"], true, ["button 0 up"]]);
  // Holding still with nothing tapped before: still the right click, with its ring.
  await sleep(900);
  await touchDebug();
  await touch("pointerdown", [[1, px, py]]);
  let plainRing = false;
  for (let i = 0; i < 9; i++) { await sleep(100); plainRing = plainRing || await tapPage.evaluate(() => document.querySelector(".hold-ring").classList.contains("show")); }
  await touch("pointerup", [[1, px, py]]);
  await sleep(300);
  check("holding still without a tap before: the ring and the right click", [plainRing, (await touchDebug()).filter(l => /^button/.test(l))], [true, ["button 2 down", "button 2 up"]]);
  // What happened by accident: a slow tap (a good 200 ms) showed the ring coming, and a swipe soon after a tap (to move the
  // cursor on, 400 ms later) held the left button and dragged.
  await tapPage.evaluate(() => window.MatgateScreen.setPointerMode("touchpad"));
  await sleep(900);
  await touchDebug();
  await touch("pointerdown", [[1, px, py]]);
  await sleep(220);
  const slowRing = await tapPage.evaluate(() => document.querySelector(".hold-ring").classList.contains("show"));
  await touch("pointerup", [[1, px, py]]);
  await sleep(400);
  for (let step = 0; step <= 6; step++) { await touch(step === 0 ? "pointerdown" : "pointermove", [[1, px + step * 10, py]]); await sleep(30); }
  await touch("pointerup", [[1, px + 60, py]]);
  await sleep(400);
  const accidental = await touchDebug();
  check("a slow tap shows no ring, a swipe after it only moves", [slowRing, accidental.filter(l => /^button/.test(l)), accidental.some(l => /^move /.test(l))],
    [false, ["button 0 down", "button 0 up"], true]);
  await tapPage.evaluate(() => window.MatgateScreen.setPointerMode("direct"));
  await tapPage.screenshot({ path: path.join(work, "screen-phone.png") });
  await view.screenshot({ path: path.join(work, "screen-desktop.png") });
  console.log("screenshots in " + work);

  await b.close();
  agent.kill();
  if (failures.length) { console.log("failed: " + JSON.stringify(failures)); }
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.error("ABORTED " + e.stack); if (agent) { agent.kill(); } process.exit(1); });
