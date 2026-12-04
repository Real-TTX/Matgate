// Matgate on MatOS: the platform contract (GET /api, /api/health, /api/state, the pictures of the launchers) and the three focused
// views a home screen opens as apps of their own - /view/ssh (SSH), /view/rdp (Remote Desktop), /view/vnc (VNC) - and the Terminal
// (/view/terminal, the stack's MATGATE_TERMINAL_HOST). One click connects: ?quick=1 opens the quick connect of the view's kind with the
// cursor in the host (SSH without a user: the terminal asks), and the Terminal opens its shell by itself, once. Checked on the
// pages themselves: each lists only its kind (its own rows, not the API) and nothing is lost on the start page; it has no header of the
// gateway but a menu of its own (the theme, the whole of Matgate, signing out); it keeps its tabs apart from the start page's; it opens
// real sessions - SSH, RDP and VNC (connections of this script to the stack's ssh and desktop containers, removed at the end) - with the keys going to the session, not to the list; ?new=1 offers a new connection of its kind; a phone shows the list first
// and a session under a visible tab row; in a frame of another origin (the window of MatOS) the view works and the whole of Matgate
// keeps its header; MAT_FRAME_ANCESTORS names that origin but leaves websites under host names of their own alone.
// tests/matos-identity.js covers the sign-in through MatIdentity as MatOS binds it.
//
//   node matos-views.js
//
// Against another Matgate: MATGATE_TEST_BASE, MATGATE_TEST_USER, MATGATE_TEST_PASSWORD, MATGATE_TEST_API_KEY (the stack's
// MAT_API_KEY), MATGATE_TEST_SSH (the name of an SSH connection to open instead of the script's own), MATGATE_TEST_DESKTOP
// ("" leaves out the RDP and VNC sessions, for a Matgate without the stack's desktop), MATGATE_TEST_TERMINAL ("" for a Matgate
// without MATGATE_TERMINAL_HOST; else the user of its machine, with MATGATE_TEST_TERMINAL_PASSWORD), MATGATE_TEST_PLAIN_BASE (a
// Matgate without MATGATE_TERMINAL_HOST: the stack's matgate-plain, "" leaves it out).
const { chromium } = require("playwright-core");
const http = require("http");

const BASE = process.env.MATGATE_TEST_BASE || "http://127.0.0.1:18091";
const USER = process.env.MATGATE_TEST_USER || "admin";
const PASSWORD = process.env.MATGATE_TEST_PASSWORD || "test-only-pw";
const API_KEY = process.env.MATGATE_TEST_API_KEY || "test-only-key";
// The SSH connection to open: this script's own (to the stack's ssh container), or one named here.
const SSH = process.env.MATGATE_TEST_SSH || "Views-SSH";
const DESKTOP = process.env.MATGATE_TEST_DESKTOP ?? "desktop";
// The Terminal: the stack's MATGATE_TERMINAL_HOST is its ssh container, with this login.
const TERMINAL_USER = process.env.MATGATE_TEST_TERMINAL ?? "demo";
const TERMINAL_PASSWORD = process.env.MATGATE_TEST_TERMINAL_PASSWORD || "demo-only-pw";
// The same Matgate without MATGATE_TERMINAL_HOST (the stack's matgate-plain).
const PLAIN_BASE = process.env.MATGATE_TEST_PLAIN_BASE ?? "http://127.0.0.1:18092";
// The other origin that frames Matgate here, like MatOS's window (the stack names it in MAT_FRAME_ANCESTORS). Not 18096: sso.js has it.
const SHELL_PORT = 18098;
// A host name of the stack's websites (MATGATE_WEBSITE_HOST *.mg.localhost): twenty letters of a-z and 2-7.
const SITE_HOST = "abcdefghijklmnopqrst.mg.localhost";
const MINE = /^Views-(SSH|RDP|VNC)$/;
// A user of this script without any right of its own (removed again).
const PLAIN_USER = "ViewsPlain";
const PLAIN_PASSWORD = "views-plain-test-only-pw";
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

const visibleTabs = page => page.evaluate(() => [...document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add)")]
  .filter(tab => { const box = tab.getBoundingClientRect(); return box.width > 0 && box.height > 0 && getComputedStyle(tab).visibility !== "hidden"; })
  .map(tab => (tab.querySelector(".session-tab-title") || tab).textContent.trim()));
const closeTabs = async page => {
  await page.evaluate(() => document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add) .session-tab-close").forEach(close => close.click()));
  await sleep(600);
  const confirm = page.locator("#confirm-dialog:not(.hidden) button[type=submit]");
  if (await confirm.count()) { await confirm.first().click(); await sleep(600); }
};
// The protocol of every row the side panel shows (by the start page's list of every connection), and how many.
const rowKinds = page => page.evaluate(async () => {
  const text = await (await fetch("/", { credentials: "same-origin" })).text();
  const all = new Map(JSON.parse(text.match(/const availableServers = (\[.*?\]);/s)[1]).map(server => [server.id, server.protocol]));
  return [...document.querySelectorAll("#server-manager [data-manager-server]")].filter(row => row.offsetParent).map(row => all.get(row.dataset.managerServer) || "?");
});
// The answer to a request with another host name, as a browser sends it to a website's own host.
const headersFor = (host, path) => new Promise((resolve, reject) => {
  const url = new URL(BASE);
  http.get({ host: url.hostname, port: url.port, path, headers: { Host: host + ":" + url.port } }, response => { response.resume(); resolve(response.headers); }).on("error", reject);
});

(async () => {
  // ---- The contract, without signing in.
  const api = await (await fetch(BASE + "/api", { headers: { "Accept-Language": "en" } })).json();
  check("GET /api names Matgate on contract 2", [api.contract, api.app && api.app.id], [2, "matgate"]);
  const launchers = (api.contributes && api.contributes.launchers) || [];
  check("its launchers: Matgate, the Terminal and the three views, each one click from a connection", launchers.map(l => [l.id, l.url, l.label]),
    [["matgate", "/", "Matgate"], ...(TERMINAL_USER ? [["terminal", "/view/terminal", "Terminal"]] : []),
      ["ssh", "/view/ssh?quick=1", "SSH"], ["rdp", "/view/rdp?quick=1", "Remote Desktop"], ["vnc", "/view/vnc?quick=1", "VNC"]]);
  const quick = (api.contributes && api.contributes.quickActions) || [];
  check("every quick action belongs to a launcher and opens a page anyone may open", quick.every(q => launchers.some(l => l.id === q.launcher) && !/^\/admin/.test(q.url || "")), true);
  check("the menu of each view: its saved connections, a new one, all of Matgate", ["ssh", "rdp", "vnc"].map(kind => quick.filter(q => q.launcher === kind).map(q => q.url)),
    ["ssh", "rdp", "vnc"].map(kind => ["/view/" + kind, "/view/" + kind + "?new=1", "/"]));
  check("the menu of Matgate connects quickly", quick.filter(q => q.launcher === "matgate").map(q => q.url),
    [...(TERMINAL_USER ? ["/view/terminal"] : []), "/view/ssh?quick=1", "/view/rdp?quick=1", "/view/vnc?quick=1"]);
  check("the address of the Terminal's machine is not in the description", JSON.stringify(api).includes("2222"), false);
  if (PLAIN_BASE) {
    // A Matgate without MATGATE_TERMINAL_HOST: no Terminal anywhere, and no view of it - but its picture, which says nothing.
    const plainApi = await (await fetch(PLAIN_BASE + "/api", { headers: { "Accept-Language": "en" } })).json();
    check("without MATGATE_TERMINAL_HOST: no Terminal among the launchers and the menus",
      [plainApi.contributes.launchers.map(l => l.id), plainApi.contributes.quickActions.some(q => q.launcher === "terminal" || /terminal/.test(q.url || ""))],
      [["matgate", "ssh", "rdp", "vnc"], false]);
    check("and its picture is there all the same", (await fetch(PLAIN_BASE + "/launcher/terminal.svg")).status, 200);
  }
  const health = await fetch(BASE + "/api/health");
  check("GET /api/health answers without a sign-in", [health.status === 200 || health.status === 503, (await health.json()).app], [true, "matgate"]);
  check("GET /api/state needs the key", (await fetch(BASE + "/api/state")).status, 401);
  const state = await fetch(BASE + "/api/state", { headers: { "X-Api-Key": API_KEY } });
  check("and answers the numbers with it", state.status === 200 && typeof (await state.json()).values.sshConnections.value, "number");
  for (const kind of ["terminal", "ssh", "rdp", "vnc"]) {
    const picture = await fetch(BASE + "/launcher/" + kind + ".svg");
    check("the picture of " + kind + " without a sign-in", [picture.status, (picture.headers.get("content-type") || "").split(";")[0]], [200, "image/svg+xml"]);
  }
  check("no picture for an unknown view", (await fetch(BASE + "/launcher/telnet.svg")).status, 404);

  // ---- MAT_FRAME_ANCESTORS: Matgate may be framed by the shell; a website under a host name of its own is framed by Matgate's page and
  // must not carry that header (its 'self' would be the site, and Matgate's page around it would be refused).
  const own = (await fetch(BASE + "/login?local=1")).headers.get("content-security-policy") || "";
  check("MAT_FRAME_ANCESTORS: the other origin may frame Matgate", own.includes(`http://127.0.0.1:${SHELL_PORT}`), true);
  const site = await headersFor(SITE_HOST, "/");
  console.log("     website host answer: " + JSON.stringify({ csp: site["content-security-policy"] || "", xfo: site["x-frame-options"] || "" }));
  check("a website under a host name of its own gets no frame-ancestors of Matgate's", /frame-ancestors/.test(site["content-security-policy"] || ""), false);

  const b = await chromium.launch({ headless: true });
  const ctx = await b.newContext({ viewport: { width: 1280, height: 800 }, locale: "en-GB" });
  const page = await ctx.newPage();
  page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
  await page.goto(BASE + "/view/ssh", { waitUntil: "domcontentloaded" });
  check("a view without a sign-in goes to the sign-in", new URL(page.url()).pathname, "/login");
  await signIn(page, "/view/ssh");
  check("and comes back to the view", new URL(page.url()).pathname, "/view/ssh");

  // ---- Connections of every kind the views show: the seeded SSH one, and an RDP and a VNC one to the stack's desktop.
  const servers = () => page.evaluate(async () => {
    const text = await (await fetch("/", { credentials: "same-origin" })).text();
    return JSON.parse(text.match(/const availableServers = (\[.*?\]);/s)[1]);
  });
  const connection = async (name, protocol, fields) => {
    const existing = (await servers()).find(s => s.name === name);
    await page.goto(BASE + (existing ? "/admin/servers/" + existing.id : "/admin/servers/new"), { waitUntil: "networkidle" });
    await page.evaluate(([n, p, f]) => {
      document.querySelector("[data-protocol-option='" + p + "']").click();
      const set = (field, value) => {
        const all = [...document.querySelectorAll("[name='" + field + "']")];
        const el = all.find(e => !e.disabled) || all[0];
        if (el) { el.value = value; el.dispatchEvent(new Event("change", { bubbles: true })); }
      };
      set("name", n);
      Object.entries(f).forEach(([field, value]) => set(field, value));
      document.querySelector("[name='name']").form.requestSubmit();
    }, [name, protocol, fields]).catch(() => { /* the submit navigated before the call returned */ });
    await sleep(1500);
    return (await servers()).find(s => s.name === name);
  };
  if (!process.env.MATGATE_TEST_SSH) {
    await connection("Views-SSH", "Ssh", { host: "ssh", port: "2222", targetUserName: "demo", targetPassword: "demo-only-pw", engine: "" });
  }
  if (DESKTOP) {
    await connection("Views-RDP", "Rdp", { host: DESKTOP, port: "3389", targetUserName: "demo", targetPassword: "demo-only-pw", keyboardLayout: "en-us-qwerty", engine: "" });
    await connection("Views-VNC", "Vnc", { host: DESKTOP, port: "5901", targetPassword: "demo-pw1", engine: "" });
  }

  // ---- Each view: the rows it shows are of its kind, and there are some; no header, but its own menu.
  const total = (await servers()).filter(s => !s.areaKind && s.protocol !== "LOCAL").length;
  for (const [kind, protocol] of [["ssh", "SSH"], ["rdp", "RDP"], ["vnc", "VNC"]]) {
    await page.goto(BASE + "/view/" + kind, { waitUntil: "domcontentloaded" });
    await sleep(1200);
    const kinds = await rowKinds(page);
    const seen = await page.evaluate(() => ({
      viewer: document.documentElement.dataset.viewer || "",
      header: getComputedStyle(document.querySelector("body > header")).display,
      list: !document.getElementById("server-manager").hidden,
      name: (document.querySelector("[data-viewer-head] strong") || {}).textContent || "",
      menu: !!document.querySelector("[data-viewer-menu] [data-theme-choice]") && !!document.querySelector("[data-viewer-menu] form[action='/logout']"),
    }));
    console.log("     " + kind + ": " + JSON.stringify(Object.assign(seen, { rows: kinds })));
    check(kind + ": the page is the view, no header, its list under its name", [seen.viewer, seen.header, seen.list, seen.name.length > 0], [kind, "none", true, true]);
    check(kind + ": its menu has the theme and signing out", seen.menu, true);
    if (kind === "ssh" || DESKTOP) {
      check(kind + ": it shows connections, all of them " + protocol, [kinds.length > 0, kinds.every(k => k === protocol)], [true, true]);
      check(kind + ": fewer than the start page has (the others are not lost, only not here)", kinds.length < total, true);
    }
    await page.screenshot({ path: "matos-views-" + kind + ".png" });
  }

  // ---- Sessions in the views: a tab of their own, the keys go to the session, back after a reload, not among the start page's tabs.
  const open = async (kind, name) => {
    await page.goto(BASE + "/view/" + kind, { waitUntil: "domcontentloaded" });
    await sleep(1200);
    await page.locator("#server-manager [data-manager-server]", { hasText: name }).first().click();
    await sleep(4000);
  };
  await open("ssh", SSH);
  check("ssh: opening a connection makes a visible tab in the view", (await visibleTabs(page)).some(title => title.includes(SSH)), true);
  check("ssh: with the session in it", await page.evaluate(() => !!document.querySelector("#shell-page-panels iframe[src*='/ssh/'], #session-deck canvas, #session-deck .xterm")), true);
  check("ssh: the keys go to the session, not to the list's search", await page.evaluate(() => {
    const active = document.activeElement;
    return !!active && active !== document.body && !active.closest("#server-manager");
  }), true);
  await page.screenshot({ path: "matos-views-ssh-session.png" });
  await page.reload({ waitUntil: "domcontentloaded" });
  await sleep(2500);
  check("the tab is back after a reload, at the view's address", [(await visibleTabs(page)).some(title => title.includes(SSH)), new URL(page.url()).pathname], [true, "/view/ssh"]);
  await page.goto(BASE + "/", { waitUntil: "domcontentloaded" });
  await sleep(2000);
  check("the start page does not take the view's tabs", (await visibleTabs(page)).some(title => title.includes(SSH)), false);
  await page.goto(BASE + "/view/ssh", { waitUntil: "domcontentloaded" });
  await sleep(1500);
  await closeTabs(page);

  if (DESKTOP) {
    for (const [kind, name] of [["rdp", "Views-RDP"], ["vnc", "Views-VNC"]]) {
      await open(kind, name);
      const screen = page.frames().find(frame => /\/display\/.+\/screen/.test(frame.url()));
      let frames = 0;
      for (let i = 0; screen && i < 100 && frames < 1; i++) { frames = await screen.evaluate(() => (window.__screen && window.__screen.frames) || 0).catch(() => 0); await sleep(300); }
      check(kind + ": a session of the own engine in a tab of the view, with pictures", [(await visibleTabs(page)).some(title => title.includes(name)), frames > 0], [true, true]);
      await page.screenshot({ path: "matos-views-" + kind + "-session.png" });
      await closeTabs(page);
    }
  }

  // ---- ?new=1, the menu of the icon: the form of a new connection of the view's kind, as a tab of the view.
  await page.goto(BASE + "/view/rdp?new=1", { waitUntil: "domcontentloaded" });
  await sleep(2500);
  const form = await page.evaluate(() => ({
    frame: [...document.querySelectorAll("#shell-page-panels iframe")].map(frame => frame.getAttribute("src") || "").find(src => src.startsWith("/admin/servers/new")) || "",
    address: location.pathname + location.search,
  }));
  check("?new=1 opens the form of an RDP connection as a tab, and the address forgets the question", [/protocol=Rdp/.test(form.frame), form.address], [true, "/view/rdp"]);
  await closeTabs(page);

  // ---- ?quick=1, what the icons open: the quick connect of the view's kind, open, with the cursor in the host.
  const quickDialog = () => page.evaluate(() => {
    const dialog = document.querySelector("[data-home2-proto-dialog]");
    const active = document.activeElement;
    return {
      open: !!dialog && dialog.open,
      protocol: (document.querySelector("[data-home2-qc-proto-input]") || {}).value || "",
      focused: !!active && active.matches("[data-home2-qc-host]"),
      address: location.pathname + location.search,
    };
  });
  for (const kind of ["ssh", "rdp", "vnc"]) {
    await page.goto(BASE + "/view/" + kind + "?quick=1", { waitUntil: "domcontentloaded" });
    await sleep(1500);
    check(kind + ": ?quick=1 opens the quick connect of its kind, the cursor in the host, and the address forgets the question", await quickDialog(),
      { open: true, protocol: kind, focused: true, address: "/view/" + kind });
    if (kind === "ssh") { await page.screenshot({ path: "matos-views-quick-ssh.png" }); }
  }
  // Closing it leaves the view with its saved connections.
  await page.click("[data-home2-proto-close]");
  await sleep(400);
  check("closing the quick connect leaves the view with its list", await page.evaluate(() => [
    document.querySelector("[data-home2-proto-dialog]").open,
    [...document.querySelectorAll("#server-manager [data-manager-server]")].some(row => row.offsetParent),
  ]), [false, true]);
  // SSH without a user and a password: a host and Enter, and the terminal asks.
  await page.goto(BASE + "/view/ssh?quick=1", { waitUntil: "domcontentloaded" });
  await sleep(1500);
  await page.keyboard.type("ssh", { delay: 20 });
  await page.fill("[data-home2-qc-port]", "2222");
  await page.focus("[data-home2-qc-host]");
  await page.keyboard.press("Enter");
  const terminalText = async () => {
    const frame = page.frames().find(f => /\/ssh\/.+\/terminal/.test(f.url()));
    return frame ? frame.evaluate(() => document.querySelector(".xterm-rows") ? document.querySelector(".xterm-rows").textContent : "").catch(() => "") : "";
  };
  for (let i = 0; i < 40 && !/login as:/.test(await terminalText()); i++) { await sleep(300); }
  check("ssh: a host and Enter open a session, and its terminal asks \"login as:\"", [/login as:/.test(await terminalText()), (await visibleTabs(page)).some(title => title.includes("ssh"))], [true, true]);
  await closeTabs(page);

  // ---- The Terminal: a shell on "this machine" (the stack's ssh container), opened by itself, once.
  if (TERMINAL_USER) {
    await page.goto(BASE + "/view/terminal", { waitUntil: "domcontentloaded" });
    for (let i = 0; i < 40 && !/login as:/.test(await terminalText()); i++) { await sleep(300); }
    const opened = await page.evaluate(() => ({
      viewer: document.documentElement.dataset.viewer || "",
      name: (document.querySelector("[data-viewer-head] strong") || {}).textContent || "",
      frames: [...document.querySelectorAll("#shell-page-panels iframe")].map(frame => frame.getAttribute("src") || "").filter(src => /^\/ssh\//.test(src)).length,
    }));
    check("terminal: the view opens a session of its own at once, named Terminal",
      [opened.viewer, opened.name, opened.frames, await visibleTabs(page)], ["terminal", "Terminal", 1, ["Terminal"]]);
    check("terminal: its terminal asks \"login as:\"", /login as:/.test(await terminalText()), true);
    await page.keyboard.type(TERMINAL_USER, { delay: 20 });
    await page.keyboard.press("Enter");
    for (let i = 0; i < 20 && !/password:/.test(await terminalText()); i++) { await sleep(300); }
    await page.keyboard.type(TERMINAL_PASSWORD, { delay: 20 });
    await page.keyboard.press("Enter");
    for (let i = 0; i < 40 && !/\$/.test(await terminalText()); i++) { await sleep(300); }
    await page.keyboard.type("echo terminal-$((40+2))", { delay: 20 });
    await page.keyboard.press("Enter");
    for (let i = 0; i < 20 && !/terminal-42/.test(await terminalText()); i++) { await sleep(300); }
    check("terminal: signed in, a shell answers", /terminal-42/.test(await terminalText()), true);
    await page.screenshot({ path: "matos-views-terminal.png" });
    await page.reload({ waitUntil: "domcontentloaded" });
    await sleep(3000);
    check("terminal: after a reload its tab is back, and no second one", await visibleTabs(page), ["Terminal"]);
    // The SSH view keeps its own tabs: the Terminal is not among them.
    await page.goto(BASE + "/view/ssh", { waitUntil: "domcontentloaded" });
    await sleep(1500);
    check("the SSH view does not take the Terminal's tab", (await visibleTabs(page)).includes("Terminal"), false);
    await page.goto(BASE + "/view/terminal", { waitUntil: "domcontentloaded" });
    await sleep(1500);
    await closeTabs(page);
    await page.click("[data-viewer-terminal]");
    await sleep(2000);
    check("terminal: closed, Open terminal opens it again", await visibleTabs(page), ["Terminal"]);
    await closeTabs(page);
  }

  // ---- ?new=1 for someone who may not add connections: a note over whatever is in front, and no form.
  const removeUser = async name => {
    await page.goto(BASE + "/admin/users", { waitUntil: "networkidle" });
    await page.evaluate(async who => {
      const row = Array.from(document.querySelectorAll("tr")).find(r => ((r.querySelector("td") || {}).innerText || "").trim() === who);
      const form = row && row.querySelector("form[action*='/delete']");
      if (form) { await fetch(form.getAttribute("action"), { method: "POST", body: new FormData(form), credentials: "same-origin", redirect: "manual" }); }
    }, name);
  };
  await removeUser(PLAIN_USER);
  await page.goto(BASE + "/admin/users/new", { waitUntil: "networkidle" });
  await page.fill("input[name=\"username\"]", PLAIN_USER);
  await page.fill("input[name=\"password\"]", PLAIN_PASSWORD);
  await Promise.all([
    page.waitForNavigation({ waitUntil: "load", timeout: 20000 }),
    page.evaluate(() => { window.setTimeout(() => document.querySelector("input[name='username']").form.requestSubmit(), 0); }),
  ]);
  const plainContext = await b.newContext({ viewport: { width: 1280, height: 800 }, locale: "en-GB" });
  const plain = await plainContext.newPage();
  await plain.goto(BASE + "/login?local=1&returnUrl=" + encodeURIComponent("/view/ssh?new=1"), { waitUntil: "domcontentloaded" });
  await plain.fill("input[name=\"username\"]", PLAIN_USER);
  await plain.fill("input[name=\"password\"]", PLAIN_PASSWORD);
  await Promise.all([plain.waitForNavigation(), plain.click(".login-submit")]);
  await sleep(2000);
  const told = await plain.evaluate(() => {
    const toast = document.querySelector("[data-viewer-notice='no-create']");
    const box = toast ? toast.getBoundingClientRect() : null;
    return {
      shown: !!box && box.width > 0 && box.height > 0 && box.top >= 0 && box.bottom <= window.innerHeight,
      form: [...document.querySelectorAll("#shell-page-panels iframe")].some(frame => (frame.getAttribute("src") || "").startsWith("/admin/servers/new")),
    };
  });
  check("?new=1 without the right: a note in sight, and no form", [told.shown, told.form], [true, false]);
  await plain.screenshot({ path: "matos-views-no-create.png" });
  // ?quick=1 without the right to connect quickly: the view as it is. The Terminal says why it does not open.
  await plain.goto(BASE + "/view/ssh?quick=1", { waitUntil: "domcontentloaded" });
  await sleep(1500);
  check("?quick=1 without the right: the view, no dialog", await plain.evaluate(() => [
    !!document.querySelector("[data-home2-proto-dialog]") && document.querySelector("[data-home2-proto-dialog]").open,
    document.documentElement.dataset.viewer,
  ]), [false, "ssh"]);
  if (TERMINAL_USER) {
    await plain.goto(BASE + "/view/terminal", { waitUntil: "domcontentloaded" });
    await sleep(2000);
    const refused = await plain.evaluate(() => {
      const toast = document.querySelector("[data-viewer-notice='no-terminal']");
      const box = toast ? toast.getBoundingClientRect() : null;
      return {
        shown: !!box && box.width > 0 && box.height > 0 && box.top >= 0 && box.bottom <= window.innerHeight,
        sessions: [...document.querySelectorAll("#shell-page-panels iframe")].some(frame => /^\/ssh\//.test(frame.getAttribute("src") || "")),
        button: !!document.querySelector("[data-viewer-terminal]"),
      };
    });
    check("the Terminal without the right: a note in sight, no session, no button", [refused.shown, refused.sessions, refused.button], [true, false, false]);
    await plain.screenshot({ path: "matos-views-no-terminal.png" });
    // The page does not even carry the connection to the machine.
    check("the Terminal without the right: no connection to the machine on the page",
      await plain.evaluate(async () => /"terminalServer":null/.test(await (await fetch("/view/terminal", { credentials: "same-origin" })).text())), true);
  }
  await plainContext.close();
  await removeUser(PLAIN_USER);

  // ---- On a phone: the list first; a session fills the screen under its tab row, which can be seen and leads back.
  const phone = await b.newContext({ viewport: { width: 390, height: 844 }, locale: "en-GB", isMobile: true, hasTouch: true });
  const small = await phone.newPage();
  small.on("pageerror", e => { console.log("JS ERROR (phone): " + e.message); failures.push("JS error (phone)"); });
  await signIn(small, "/view/ssh");
  const list = await small.evaluate(() => ({
    header: getComputedStyle(document.querySelector("body > header")).display,
    kinds: [...document.querySelectorAll(".home2 [data-server-id]")].filter(card => card.offsetParent).length,
    menu: (() => { const box = document.querySelector("[data-viewer-menu] > summary").getBoundingClientRect(); return box.width > 0 && box.height > 0; })(),
  }));
  check("phone: the list is the page, and the view's menu can be reached", [list.header, list.kinds > 0, list.menu], ["none", true, true]);
  await small.screenshot({ path: "matos-views-phone.png" });
  const tapped = await small.evaluate(name => {
    const button = [...document.querySelectorAll(".home2 [data-server-id]")]
      .find(candidate => candidate.offsetParent && (candidate.closest("article, li, [class*='card']") || candidate.parentElement).textContent.includes(name));
    if (button) { button.click(); }
    return !!button;
  }, SSH);
  check("phone: the SSH connection is on the list", tapped, true);
  if (tapped) {
    await sleep(3500);
    check("phone: a session keeps a visible tab row with its tab, the way back to the list", (await visibleTabs(small)).some(title => title.includes(SSH)), true);
    await small.screenshot({ path: "matos-views-phone-session.png" });
    await closeTabs(small);
  }
  await phone.close();

  // ---- In the window of another app (another origin, like MatOS): the view works there, keys included, and the whole of Matgate keeps
  // its header.
  const shell = http.createServer((request, response) => {
    const path = request.url === "/full" ? "/" : "/view/ssh";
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
    check("framed " + path + ": Matgate is a whole page there, with its header as it should be", inside && [inside.shell, inside.embedded, inside.header], [true, "0", header]);
    if (frame && path === "/view") {
      await frame.locator("#server-manager [data-manager-server]", { hasText: SSH }).first().click();
      await sleep(4000);
      check("framed: a session opens in the view, and the keys go to it, not to the list", await frame.evaluate(() => {
        const active = document.activeElement;
        return [document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add)").length > 0, !!active && active !== document.body && !active.closest("#server-manager")];
      }), [true, true]);
      await page.screenshot({ path: "matos-views-framed-view.png" });
      await frame.evaluate(() => document.querySelectorAll("#session-tabs .session-tab:not(.session-tab--add) .session-tab-close").forEach(close => close.click()));
      await sleep(800);
    }
  }
  shell.close();

  // ---- What this script made goes again.
  await page.goto(BASE + "/", { waitUntil: "domcontentloaded" });
  await page.evaluate(async source => {
    const mine = new RegExp(source);
    const doc = new DOMParser().parseFromString(await (await fetch("/admin?tab=servers", { credentials: "same-origin" })).text(), "text/html");
    for (const row of doc.querySelectorAll("tr")) {
      const form = row.querySelector("form[action$='/delete']");
      if (form && mine.test(((row.querySelector("td") || {}).textContent || "").trim())) {
        await fetch(form.getAttribute("action"), { method: "POST", body: new FormData(form), credentials: "same-origin", redirect: "manual" });
      }
    }
  }, MINE.source);

  await b.close();
  console.log(failures.length ? "\nFAILED: " + failures.join(", ") : "\nALL OK");
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.log("ABORTED " + e.message); process.exit(2); });
