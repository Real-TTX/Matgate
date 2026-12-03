// Matgate on MatOS: the platform contract (GET /api, /api/health, /api/state, the pictures of the launchers) and the three focused
// views a home screen opens as apps of their own - /view/ssh (Terminal), /view/rdp (Remote Desktop), /view/vnc (VNC). Checked:
// each lists only its kind, has no header of the gateway, keeps its tabs apart from the start page's, opens a real session, offers a
// new connection of its kind (?new=1), shows the list first on a phone and a session with its tab row, and works in a frame of another
// origin (the window of MatOS) - where the whole of Matgate keeps its header.
//
//   node matos-views.js
//
// Against another Matgate: MATGATE_TEST_BASE, MATGATE_TEST_USER, MATGATE_TEST_PASSWORD, MATGATE_TEST_API_KEY (the stack's
// MAT_API_KEY), MATGATE_TEST_SSH (the name of an SSH connection to open; the stack's seeded one by default).
const { chromium } = require("playwright-core");
const http = require("http");

const BASE = process.env.MATGATE_TEST_BASE || "http://127.0.0.1:18091";
const USER = process.env.MATGATE_TEST_USER || "admin";
const PASSWORD = process.env.MATGATE_TEST_PASSWORD || "test-only-pw";
const API_KEY = process.env.MATGATE_TEST_API_KEY || "test-only-key";
const SSH = process.env.MATGATE_TEST_SSH || "Linux-Testhost";
// The other origin that frames Matgate here, like MatOS's window (the stack names it in MAT_FRAME_ANCESTORS).
const SHELL_PORT = 18096;
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};

async function signIn(page, path) {
  await page.goto(BASE + "/login?local=1&returnUrl=" + encodeURIComponent(path), { waitUntil: "domcontentloaded" });
  await page.fill("input[name=\"username\"]", USER);
  await page.fill("input[name=\"password\"]", PASSWORD);
  await Promise.all([page.waitForNavigation(), page.click(".login-submit")]);
  await sleep(1500);
}

const sessionTabs = page => page.evaluate(() => [...document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add)")]
  .map(tab => (tab.querySelector(".session-tab-title") || tab).textContent.trim()));

(async () => {
  // ---- The contract, without signing in.
  const api = await (await fetch(BASE + "/api", { headers: { "Accept-Language": "en" } })).json();
  check("GET /api names Matgate on contract 2", [api.contract, api.app && api.app.id], [2, "matgate"]);
  const launchers = (api.contributes && api.contributes.launchers) || [];
  check("its launchers: Matgate and the three views", launchers.map(l => [l.id, l.url]),
    [["matgate", "/"], ["ssh", "/view/ssh"], ["rdp", "/view/rdp"], ["vnc", "/view/vnc"]]);
  check("each launcher has a picture and an accent", launchers.every(l => l.icon && /^#[0-9a-f]{6}$/i.test(l.accent || "")), true);
  check("every quick action belongs to a launcher",
    (api.contributes.quickActions || []).every(q => launchers.some(l => l.id === q.launcher)), true);
  check("a new connection from the menu of each view", ["ssh", "rdp", "vnc"].map(kind =>
    (api.contributes.quickActions || []).some(q => q.launcher === kind && q.url === "/view/" + kind + "?new=1")), [true, true, true]);
  check("it signs in through MatIdentity when bound", (api.consumes || []).map(c => c.capability), ["identity.oidc"]);

  const health = await fetch(BASE + "/api/health");
  const healthBody = await health.json();
  check("GET /api/health answers without a sign-in", [health.status === 200 || health.status === 503, healthBody.app], [true, "matgate"]);
  check("GET /api/state needs the key", (await fetch(BASE + "/api/state")).status, 401);
  const state = await fetch(BASE + "/api/state", { headers: { "X-Api-Key": API_KEY } });
  const stateBody = state.status === 200 ? await state.json() : {};
  check("and answers the numbers with it", typeof (stateBody.values && stateBody.values.sshConnections && stateBody.values.sshConnections.value), "number");

  for (const kind of ["ssh", "rdp", "vnc"]) {
    const picture = await fetch(BASE + "/launcher/" + kind + ".svg");
    check("the picture of " + kind + " without a sign-in", [picture.status, (picture.headers.get("content-type") || "").split(";")[0]], [200, "image/svg+xml"]);
  }
  check("no picture for an unknown view", (await fetch(BASE + "/launcher/telnet.svg")).status, 404);

  const b = await chromium.launch({ headless: true });
  const ctx = await b.newContext({ viewport: { width: 1280, height: 800 }, locale: "en-GB" });
  const page = await ctx.newPage();
  page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
  await page.goto(BASE + "/view/ssh", { waitUntil: "domcontentloaded" });
  check("a view without a sign-in goes to the sign-in", new URL(page.url()).pathname, "/login");
  await signIn(page, "/view/ssh");
  check("and comes back to the view", new URL(page.url()).pathname, "/view/ssh");

  // ---- Each view: its kind only, no header, its list beside the sessions.
  for (const [kind, protocol] of [["ssh", "SSH"], ["rdp", "RDP"], ["vnc", "VNC"]]) {
    await page.goto(BASE + "/view/" + kind, { waitUntil: "domcontentloaded" });
    await sleep(1200);
    const seen = await page.evaluate(async view => {
      const panel = await (await fetch("/api/connections/panel?view=" + view, { credentials: "same-origin" })).json();
      return {
        viewer: document.documentElement.dataset.viewer || "",
        header: getComputedStyle(document.querySelector("body > header")).display,
        list: !document.getElementById("server-manager").hidden,
        name: (document.querySelector("[data-viewer-head] strong") || {}).textContent || "",
        protocols: [...new Set(panel.servers.map(server => server.protocol))],
        rows: [...document.querySelectorAll("#server-manager [data-manager-server]")].length,
        servers: panel.servers.length,
      };
    }, kind);
    console.log("     " + kind + ": " + JSON.stringify(seen));
    check(kind + ": the page is the view", seen.viewer, kind);
    check(kind + ": no header of the gateway", seen.header, "none");
    check(kind + ": its list beside the sessions, under its name", [seen.list, seen.name.length > 0], [true, true]);
    check(kind + ": only " + protocol + " connections", seen.protocols.every(p => p === protocol), true);
    await page.screenshot({ path: "matos-views-" + kind + ".png" });
  }
  const everything = await page.evaluate(async () => (await (await fetch("/api/connections/panel", { credentials: "same-origin" })).json()).servers.length);
  const sshOnly = await page.evaluate(async () => (await (await fetch("/api/connections/panel?view=ssh", { credentials: "same-origin" })).json()).servers.length);
  check("the start page's list is not narrowed", everything >= sshOnly, true);

  // ---- A real session in the Terminal: a tab of its own, back after a reload, not among the start page's tabs.
  await page.goto(BASE + "/view/ssh", { waitUntil: "domcontentloaded" });
  await sleep(1200);
  const row = page.locator("#server-manager [data-manager-server]", { hasText: SSH }).first();
  check("the SSH connection is in the Terminal's list", await row.count(), 1);
  if (await row.count()) {
    await row.click();
    await sleep(4000);
    const tabs = await sessionTabs(page);
    check("opening it makes a tab in the view", tabs.some(title => title.includes(SSH)), true);
    const terminal = await page.evaluate(() => !!document.querySelector("#shell-page-panels iframe[src*='/ssh/'], #session-deck canvas, #session-deck .xterm"));
    check("with a terminal in it", terminal, true);
    await page.screenshot({ path: "matos-views-ssh-session.png" });
    await page.reload({ waitUntil: "domcontentloaded" });
    await sleep(2500);
    check("the tab is back after a reload", (await sessionTabs(page)).some(title => title.includes(SSH)), true);
    check("the address stays the view's", new URL(page.url()).pathname, "/view/ssh");
    await page.goto(BASE + "/", { waitUntil: "domcontentloaded" });
    await sleep(2000);
    check("the start page does not take the view's tabs", (await sessionTabs(page)).some(title => title.includes(SSH)), false);
    // Leave nothing open: back into the view, close the tab.
    await page.goto(BASE + "/view/ssh", { waitUntil: "domcontentloaded" });
    await sleep(2000);
    await page.evaluate(() => document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add) .session-tab-close").forEach(close => close.click()));
    await sleep(800);
    const confirm = page.locator("#confirm-dialog:not(.hidden) button[type=submit], #confirm-dialog:not(.hidden) .primary");
    if (await confirm.count()) {
      await confirm.first().click();
    }
    await sleep(800);
  }

  // ---- ?new=1, the menu of the icon: the form of a new connection, of the view's kind, as a tab of the view.
  await page.goto(BASE + "/view/rdp?new=1", { waitUntil: "domcontentloaded" });
  await sleep(2500);
  const form = await page.evaluate(() => ({
    frame: [...document.querySelectorAll("#shell-page-panels iframe")].map(frame => frame.getAttribute("src") || "").find(src => src.startsWith("/admin/servers/new")) || "",
    address: location.pathname + location.search,
  }));
  console.log("     new: " + JSON.stringify(form));
  check("?new=1 opens the form as a tab", form.frame.length > 0, true);
  check("for a connection of the view's kind", /protocol=Rdp/.test(form.frame), true);
  check("and the address forgets the question", form.address, "/view/rdp");
  await page.evaluate(() => document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add) .session-tab-close").forEach(close => close.click()));
  await sleep(600);

  // ---- On a phone: the list first; a session fills the screen under its tab row.
  const phone = await b.newContext({ viewport: { width: 390, height: 844 }, locale: "en-GB", isMobile: true, hasTouch: true });
  const small = await phone.newPage();
  small.on("pageerror", e => { console.log("JS ERROR (phone): " + e.message); failures.push("JS error (phone)"); });
  await signIn(small, "/view/ssh");
  const list = await small.evaluate(() => ({
    sheet: document.getElementById("server-manager").hidden,
    cards: [...document.querySelectorAll(".home2 [data-server-id]")].filter(card => card.offsetParent).length,
    header: getComputedStyle(document.querySelector("body > header")).display,
  }));
  console.log("     phone: " + JSON.stringify(list));
  check("phone: the list is the page", [list.sheet, list.cards > 0, list.header], [true, true, "none"]);
  await small.screenshot({ path: "matos-views-phone.png" });
  // The card's "Connect" carries the connection; its name is on the card around it.
  const tapped = await small.evaluate(name => {
    const button = [...document.querySelectorAll(".home2 [data-server-id]")]
      .find(candidate => candidate.offsetParent && (candidate.closest("article, li, [class*='card']") || candidate.parentElement).textContent.includes(name));
    if (button) {
      button.click();
    }
    return !!button;
  }, SSH);
  check("phone: the SSH connection is on the list", tapped, true);
  if (tapped) {
    await sleep(3500);
    const open = await small.evaluate(() => ({
      row: getComputedStyle(document.querySelector(".shell-page-row")).display,
      tabs: document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add)").length,
    }));
    check("phone: a session keeps its tab row, the way back to the list", [open.row !== "none", open.tabs > 0], [true, true]);
    await small.screenshot({ path: "matos-views-phone-session.png" });
    await small.evaluate(() => document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add) .session-tab-close").forEach(close => close.click()));
    await sleep(600);
  }
  await phone.close();

  // ---- In the window of another app (another origin, like MatOS): the view, and the whole of Matgate with its header.
  const shell = http.createServer((request, response) => {
    const path = request.url === "/full" ? "/" : "/view/rdp";
    response.writeHead(200, { "Content-Type": "text/html" });
    response.end(`<!doctype html><title>shell</title><iframe src="${BASE}${path}" style="border:0;width:1100px;height:700px"></iframe>`);
  }).listen(SHELL_PORT);
  for (const [path, header] of [["/view", "none"], ["/full", "flex"]]) {
    await page.goto(`http://127.0.0.1:${SHELL_PORT}${path}`, { waitUntil: "domcontentloaded" });
    await sleep(2500);
    const frame = page.frames().find(f => f.url().startsWith(BASE));
    const inside = frame ? await frame.evaluate(() => ({
      embedded: document.documentElement.dataset.embedded,
      header: getComputedStyle(document.querySelector("body > header")).display,
      shell: !!document.getElementById("matgate-shell"),
    })) : null;
    console.log("     framed " + path + ": " + JSON.stringify(inside));
    check("framed " + path + ": Matgate is shown", !!(inside && inside.shell), true);
    check("framed " + path + ": a whole page, not a tab of Matgate's own", inside && inside.embedded, "0");
    check("framed " + path + ": its header as it should be", inside && inside.header, header);
    await page.screenshot({ path: "matos-views-framed" + path.replace("/", "-") + ".png" });
  }
  shell.close();
  const framing = (await fetch(BASE + "/login?local=1")).headers.get("content-security-policy") || "";
  check("MAT_FRAME_ANCESTORS: the other origin may frame Matgate", framing.includes(`http://127.0.0.1:${SHELL_PORT}`), true);

  await b.close();
  console.log(failures.length ? "\nFAILED: " + failures.join(", ") : "\nALL OK");
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.log("ABORTED " + e.message); process.exit(2); });
