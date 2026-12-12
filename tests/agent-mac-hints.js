// What the screen page says when a Mac has not allowed the agent yet - in its own words (German or English, as
// the user's settings say), not in the agent's English sentence: without "Accessibility" the picture comes, but mouse and keys do not (a notice
// that can be put away); without "Screen & System Audio Recording" nothing comes (a notice with the way to
// the permission). The real agent runs on this machine in test mode, told to answer as such a Mac would
// (MATGATE_AGENT_SCREEN_TEST_INPUT, MATGATE_AGENT_SCREEN_TEST_FAIL).
const { chromium } = require("playwright-core");
const { spawn, execFileSync } = require("child_process");
const fs = require("fs");
const os = require("os");
const path = require("path");
const BASE = "http://127.0.0.1:18091";
const NAME = "Test-Mac-Hinweise";
const TOKEN = "test-mac-token-" + Date.now();
const PORT = 17491;
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};

const AGENT_EXE = path.join(__dirname, "..", "agent", "Matgate.Agent", "bin", "Debug", "net10.0-windows", "matgate-agent.exe");
const work = fs.mkdtempSync(path.join(os.tmpdir(), "matgate-mac-hints-"));
fs.writeFileSync(path.join(work, "matgate-agent.json"), JSON.stringify({
  Port: PORT, ListenAddress: "127.0.0.1", Token: TOKEN, Name: NAME, Roots: [], Terminals: [],
}, null, 2));

let agent;
const startAgent = async extra => {
  if (agent) {
    agent.kill();
    await sleep(1500);
  }

  agent = spawn(AGENT_EXE, ["--config", path.join(work, "matgate-agent.json")], {
    stdio: ["ignore", "pipe", "pipe"],
    env: { ...process.env, MATGATE_AGENT_SCREEN_TEST: "1", MATGATE_AGENT_SCREEN_HOST: "1", ...extra },
  });
  let log = "";
  agent.stdout.on("data", d => { log += d; });
  agent.stderr.on("data", d => { log += d; });
  for (let i = 0; i < 40 && !/listening on/.test(log); i++) { await sleep(250); }
  return /listening on:\s+127\.0\.0\.1:17491/.test(log);
};

(async () => {
  execFileSync("dotnet", ["build", path.join(__dirname, "..", "agent", "Matgate.Agent", "Matgate.Agent.csproj"), "-nologo", "-v", "q"], { stdio: "inherit" });
  check("the agent starts, as a Mac without Accessibility", await startAgent({ MATGATE_AGENT_SCREEN_TEST_INPUT: "blocked" }), true);

  const b = await chromium.launch({ headless: true });
  const context = await b.newContext({ viewport: { width: 1300, height: 860 }, locale: "de-DE" });
  const page = await context.newPage();
  page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
  await page.goto(BASE + "/login", { waitUntil: "networkidle" });
  await page.fill("input[name=\"username\"]", "admin");
  await page.fill("input[name=\"password\"]", "test-only-pw");
  await Promise.all([page.waitForURL(u => !/login/.test(u.toString()), { timeout: 20000 }), page.click(".login-submit")]);
  await sleep(1000);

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
    // The connection form offers the Mac's installer with a window.
    await page.goto(BASE + "/admin/servers/new", { waitUntil: "networkidle" });
    await sleep(400);
    await page.evaluate(() => document.querySelector("[data-protocol-option='Agent']").click());
    await sleep(300);
    check("the agent form links the Mac's disk images", await page.evaluate(() => [...document.querySelectorAll(".conn-note[data-protocols='agent'] a")].map(a => a.getAttribute("href").split("/").pop())),
      ["matgate-agent.exe", "matgate-agent-osx-arm64.dmg", "matgate-agent-osx-x64.dmg"]);

    if (!(await servers()).find(s => s.name === NAME)) {
      await page.evaluate(([name, secret, port]) => {
        const set = (field, value) => {
          const el = [...document.querySelectorAll("[name='" + field + "']")].find(e => !e.disabled) || document.querySelector("[name='" + field + "']");
          el.value = value;
          el.dispatchEvent(new Event("change", { bubbles: true }));
        };
        set("name", name);
        set("host", "host.docker.internal");
        set("port", String(port));
        set("targetPassword", secret);
        document.querySelector("[name='name']").form.requestSubmit();
      }, [NAME, TOKEN, PORT]);
      await sleep(2000);
    }

    const server = (await servers()).find(s => s.name === NAME);
    check("the connection is saved", !!server, true);

    // --- Without Accessibility: the picture, and a notice that says why mouse and keys do nothing.
    const view = await context.newPage();
    view.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
    await view.goto(BASE + "/agent/" + server.id + "/screen", { waitUntil: "domcontentloaded" });
    for (let i = 0; i < 30 && (await view.evaluate(() => (window.__screen || {}).frames || 0)) < 3; i++) { await sleep(300); }
    await sleep(500);
    check("the picture comes all the same", (await view.evaluate(() => window.__screen.frames)) >= 3, true);
    const blocked = await view.evaluate(() => ({
      shown: !document.getElementById("notice").classList.contains("hidden"),
      text: document.getElementById("notice-text").textContent,
      action: document.getElementById("notice-action").textContent,
      status: document.getElementById("status").textContent,
    }));
    // The page speaks the language of the user's settings: German or English.
    check("a notice says that macOS blocks mouse and keys, and where to allow them",
      [blocked.shown, /Bedienungshilfen|Accessibility/.test(blocked.text) && /matgate-agent/.test(blocked.text), /^(Verstanden|Got it)$/.test(blocked.action)], [true, true, true]);
    check("and the status line says it too", /Maus und Tastatur|mouse and keyboard/.test(blocked.status), true);
    await view.screenshot({ path: path.join(work, "mac-no-input.png") });
    await view.click("#notice-action");
    await sleep(300);
    const framesBefore = await view.evaluate(() => window.__screen.frames);
    await sleep(1500);
    check("put away, the notice goes and the picture stays", [await view.evaluate(() => document.getElementById("notice").classList.contains("hidden")), (await view.evaluate(() => window.__screen.frames)) >= framesBefore], [true, true]);
    await view.close();

    // --- Without Screen Recording: nothing to see, and the agent's English sentence comes in German.
    check("the agent starts again, as a Mac without Screen Recording",
      await startAgent({ MATGATE_AGENT_SCREEN_TEST_FAIL: "macOS does not let the agent see the screen: allow it under System Settings > Privacy & Security > Screen Recording." }), true);
    await sleep(1500);
    const refused = await context.newPage();
    refused.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
    await refused.goto(BASE + "/agent/" + server.id + "/screen", { waitUntil: "domcontentloaded" });
    let said = "";
    for (let i = 0; i < 40 && !said; i++) {
      await sleep(300);
      said = await refused.evaluate(() => document.getElementById("notice").classList.contains("hidden") ? "" : document.getElementById("notice-text").textContent);
    }
    check("the notice is the page's own, naming the permission", /Bildschirm- & Systemaudioaufnahme|Screen & System Audio Recording/.test(said) && /matgate-agent/.test(said) && !/allow it under/.test(said), true);
    check("and offers to connect again", /^(Neu verbinden|Connect again)$/.test(await refused.evaluate(() => document.getElementById("notice-action").textContent)), true);
    await refused.screenshot({ path: path.join(work, "mac-no-screen.png") });
    await refused.close();
  } finally {
    await removeConnection();
    await b.close();
    if (agent) {
      agent.kill();
    }
  }

  console.log("screenshots in " + work);
  if (failures.length) { console.log("failed: " + JSON.stringify(failures)); }
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.error("ABORTED " + e.stack); if (agent) { agent.kill(); } process.exit(1); });
