// A remote desktop that keeps its own size (0.59.0) - a Mac's screen sharing, many VNC servers: it never takes the
// size of the window. Matgate used to encode its whole picture all the same - 3440 x 1440 from the user's Mac mini,
// every pixel through the H.264 encoder, most of them thrown away by the browser - and offered sizes and a scale
// that did nothing. Now the picture is made as small as the window shows it (its device pixels, zoom included), the
// pointer still lands in the desktop's own pixels, "As on the machine" keeps every pixel, and the display dialog
// says why there are no sizes to choose.
//
// The "Mac" is the toy VNC server at 3440 x 1440: like Apple's server it knows no ExtendedDesktopSize.
const { chromium } = require("playwright-core");
const { spawn } = require("child_process");
const BASE = "http://127.0.0.1:18091";
const TOY = "http://127.0.0.1:5912";
const NAME = "Toy-Mac";
const REMOTE = [3440, 1440];
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};
const near = (a, b, tolerance) => Math.abs(a - b) <= tolerance;
// The remote desktop fitted into a box, as Matgate sizes it: the same shape, even sizes.
const fitted = (width, height) => {
  const factor = Math.min(1, width / REMOTE[0], height / REMOTE[1]);
  return [Math.round(REMOTE[0] * factor) & ~1, Math.round(REMOTE[1] * factor) & ~1];
};

async function toyIsUp() {
  try { return (await fetch(TOY + "/log")).ok; } catch { return false; }
}

(async () => {
  let toy = null;
  if (!(await toyIsUp())) {
    toy = spawn(process.execPath, [__dirname + "/toy-vnc.js"], {
      stdio: "ignore",
      env: { ...process.env, TOY_VNC_WIDTH: String(REMOTE[0]), TOY_VNC_HEIGHT: String(REMOTE[1]), TOY_VNC_PORT: "5911", TOY_VNC_LOG_PORT: "5912" },
    });
    for (let i = 0; i < 40 && !(await toyIsUp()); i++) { await sleep(150); }
  }
  const b = await chromium.launch({ headless: true });
  const login = async context => {
    const page = await context.newPage();
    page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
    await page.goto(BASE + "/login", { waitUntil: "networkidle" });
    await page.fill("input[name='username']", "admin");
    await page.fill("input[name='password']", "test-only-pw");
    await Promise.all([page.waitForURL(u => !/login/.test(u.toString()), { timeout: 20000 }), page.click(".login-submit")]);
    await sleep(800);
    return page;
  };
  const desk = await b.newContext({ viewport: { width: 1300, height: 860 } });
  const page = await login(desk);
  const servers = () => page.evaluate(async () => {
    const text = await (await fetch("/", { credentials: "same-origin" })).text();
    return JSON.parse(text.match(/const availableServers = (\[.*?\]);/s)[1]);
  });
  const removeConnection = () => page.evaluate(async name => {
    const doc = new DOMParser().parseFromString(await (await fetch("/admin?tab=servers", { credentials: "same-origin" })).text(), "text/html");
    for (const row of doc.querySelectorAll("tr")) {
      const cell = ((row.querySelector("td") || {}).textContent || "").trim();
      const form = row.querySelector("form[action$='/delete']");
      if (form && cell === name) {
        await fetch(form.getAttribute("action"), { method: "POST", body: new FormData(form), credentials: "same-origin", redirect: "manual" });
      }
    }
  }, NAME);

  try {
    let mac = (await servers()).find(s => s.name === NAME);
    if (!mac) {
      await page.goto(BASE + "/admin/servers/new", { waitUntil: "networkidle" });
      await sleep(400);
      await page.evaluate(name => {
        document.querySelector("[data-protocol-option='Vnc']").click();
        const set = (field, value) => {
          const all = [...document.querySelectorAll("[name='" + field + "']")];
          const el = all.find(e => !e.disabled) || all[0];
          el.value = value;
          el.dispatchEvent(new Event("change", { bubbles: true }));
        };
        Object.entries({ name, host: "host.docker.internal", port: "5911", engine: "" }).forEach(([f, v]) => set(f, v));
        document.querySelector("[name='name']").form.requestSubmit();
      }, NAME).catch(() => { /* the submit navigated before the call returned */ });
      await sleep(1500);
      mac = (await servers()).find(s => s.name === NAME);
    }
    check("the connection to the 'Mac' uses Matgate's own engine", mac && mac.engine, "matgate");

    const picture = view => view.evaluate(() => [document.getElementById("screen").width, document.getElementById("screen").height]);
    const pictureIs = async (view, size, tolerance = 4) => {
      let got = [0, 0];
      for (let i = 0; i < 60; i++) {
        got = await picture(view);
        if (near(got[0], size[0], tolerance) && near(got[1], size[1], tolerance)) { return true; }
        await sleep(300);
      }
      return got;
    };
    const started = async view => { for (let i = 0; i < 200 && (await view.evaluate(() => window.__screen ? window.__screen.frames : 0)) < 1; i++) { await sleep(300); } };
    const stageOf = view => view.evaluate(() => { const r = document.getElementById("stage").getBoundingClientRect(); return [r.width, r.height]; });

    // ============================================================================================ a computer
    const view = await desk.newPage();
    view.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
    await view.goto(BASE + "/display/" + mac.id + "/screen", { waitUntil: "domcontentloaded" });
    await started(view);
    check("pictures of the 'Mac' arrive", (await view.evaluate(() => window.__screen.frames)) >= 1, true);
    let resizable = null;
    for (let i = 0; i < 30 && resizable !== false; i++) { resizable = await view.evaluate(() => window.MatgateScreen.state().resizable); await sleep(200); }
    check("the page knows that this machine keeps its own size", resizable, false);
    let stage = await stageOf(view);
    check("the picture is as small as the window shows it, not 3440 x 1440", await pictureIs(view, fitted(stage[0], stage[1])), true);

    // The pointer goes where it is clicked - in the desktop's own pixels, not in the picture's.
    await fetch(TOY + "/clear", { method: "POST" });
    const box = await view.locator("#screen").boundingBox();
    await view.mouse.click(box.x + box.width * 0.75, box.y + box.height * 0.25);
    await sleep(600);
    const pointers = (await (await fetch(TOY + "/log")).json()).log.filter(e => e.type === "pointer");
    const last = pointers[pointers.length - 1] || { x: -1, y: -1 };
    check("a click lands where it was made, in the desktop's pixels", near(last.x, REMOTE[0] * 0.75, 12) && near(last.y, REMOTE[1] * 0.25, 12) ? "there" : [last.x, last.y], "there");

    // A larger window: a larger picture.
    await view.setViewportSize({ width: 1800, height: 1000 });
    await sleep(1500);
    stage = await stageOf(view);
    check("a larger window gets a larger picture", await pictureIs(view, fitted(stage[0], stage[1])), true);

    // "As on the machine": every pixel.
    await view.evaluate(() => window.MatgateScreen.setResolution("native"));
    check("'As on the machine' sends every pixel", await pictureIs(view, REMOTE, 0), true);
    await view.evaluate(() => window.MatgateScreen.setResolution("auto"));
    check("and 'Fit to window' makes it small again", await pictureIs(view, fitted(stage[0], stage[1])), true);
    await view.close();

    // ============================================================================================ a phone
    // Three device pixels for every CSS pixel: the picture has as many as the screen shows - and twice as many
    // once two fingers have zoomed in.
    const phoneContext = await b.newContext({ viewport: { width: 390, height: 700 }, deviceScaleFactor: 3, isMobile: true, hasTouch: true });
    const phone = await login(phoneContext);
    await phone.goto(BASE + "/display/" + mac.id + "/screen", { waitUntil: "domcontentloaded" });
    await started(phone);
    const phoneStage = await stageOf(phone);
    check("on a phone the picture has the screen's device pixels", await pictureIs(phone, fitted(phoneStage[0] * 3, phoneStage[1] * 3), 6), true);
    const cdp = await phoneContext.newCDPSession(phone);
    const cx = Math.round(phoneStage[0] / 2);
    const cy = Math.round(phoneStage[1] / 2);
    const fingers = spread => [{ x: cx - spread, y: cy, id: 0 }, { x: cx + spread, y: cy, id: 1 }];
    await cdp.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: fingers(40) });
    await sleep(80);
    for (let spread = 44; spread <= 80; spread += 4) {
      await cdp.send("Input.dispatchTouchEvent", { type: "touchMove", touchPoints: fingers(spread) });
      await sleep(30);
    }
    await cdp.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    await sleep(1200);
    check("zoomed in twice, the picture comes twice as large", await pictureIs(phone, fitted(phoneStage[0] * 6, phoneStage[1] * 6), 24), true);
    await phoneContext.close();

    // ============================================================================================ the dialog
    await page.goto(BASE + "/?open=" + mac.id, { waitUntil: "networkidle" });
    let frame = null;
    for (let i = 0; i < 100; i++) {
      frame = page.frames().find(f => /\/display\/.+\/screen/.test(f.url()));
      if (frame && (await frame.evaluate(() => window.MatgateScreen && window.MatgateScreen.state().resizable === false).catch(() => false))) { break; }
      await sleep(300);
    }
    for (let i = 0; i < 30 && !(await page.$("#connection-tab-actions [data-action='resolution']")); i++) { await sleep(300); }
    await page.click("#connection-tab-actions [data-action='resolution']");
    await sleep(500);
    check("the display dialog offers no sizes the machine cannot have, and no scale", await page.evaluate(() => ({
      open: !document.getElementById("resolution-dialog").classList.contains("hidden"),
      choices: document.querySelector("#resolution-options .resolution-seg").children.length,
      fixed: !!document.querySelector("#resolution-options [data-fixed-sizes]"),
      slider: !!document.querySelector("#resolution-dialog .resolution-scale-slider"),
    })), { open: true, choices: 2, fixed: false, slider: false });
    check("and says why", await page.evaluate(() => /Mac/.test((document.querySelector("#resolution-options [data-not-resizable]") || {}).textContent || "")), true);
    await page.click("#resolution-dialog [data-dialog-x]");
  }
  finally {
    await removeConnection().catch(() => {});
    await b.close();
    if (toy) { try { toy.kill(); } catch { /* already gone */ } }
  }

  console.log(failures.length ? "\n" + failures.length + " FAILED: " + failures.join(", ") : "\nALL PASSED");
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });
