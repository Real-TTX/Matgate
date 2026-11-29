// Files from a phone into an RDP session of Matgate's own engine, as with Guacamole: the session toolbar has "Send
// files to the session" (on a phone behind "..."), the device's picker opens, and what is picked lands on the
// machine's clipboard as real files and is pasted there. A VNC session cannot take files and has no such button.
// Files picked while the connection was gone (the picker puts a phone's page in the background) go in once it is back.
const { chromium } = require("playwright-core");
const { execFileSync } = require("child_process");
const BASE = "http://127.0.0.1:18091";
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};
// A command on the test desktop (xrdp's session is display :10).
const onDesktop = command => {
  try {
    return execFileSync("docker", ["exec", "-u", "demo", "-e", "DISPLAY=:10", "matgate-tests-desktop-1", "sh", "-c", command], { encoding: "utf8" }).trim();
  } catch (e) { return "ERROR " + String(e.stderr || e.message).trim().split("\n").pop(); }
};
const remoteFiles = () => onDesktop("timeout 3 xclip -o -selection clipboard -t text/uri-list")
  .split(/\r?\n/).filter(l => /^file:/.test(l)).map(l => decodeURIComponent(l.replace(/^file:\/\//, "")));

(async () => {
  const b = await chromium.launch({ headless: true });
  const ctx = await b.newContext({ viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true });
  await ctx.addInitScript(() => { try { localStorage.setItem("matgate.view.mode.v1", "minimal"); } catch (e) {} });
  // The page's connections, to drop them as a phone does with a page it put away.
  await ctx.addInitScript(() => {
    const Original = window.WebSocket;
    window.WebSocket = class extends Original {
      constructor(...args) {
        super(...args);
        (window.__sockets = window.__sockets || []).push(this);
      }
    };
  });
  const page = await ctx.newPage();
  page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
  await page.goto(BASE + "/login", { waitUntil: "networkidle" });
  await page.fill("input[name=\"username\"]", "admin");
  await page.fill("input[name=\"password\"]", "test-only-pw");
  await Promise.all([page.waitForURL(u => !/\/login/.test(u.toString())).catch(() => {}), page.click(".login-submit")]);
  await sleep(1200);

  const servers = () => page.evaluate(async () => {
    const text = await (await fetch("/", { credentials: "same-origin" })).text();
    return JSON.parse(text.match(/const availableServers = (\[.*?\]);/s)[1]);
  });
  const ensure = async (name, protocol, fields) => {
    if (!(await servers()).find(s => s.name === name)) {
      await page.goto(BASE + "/admin/servers/new", { waitUntil: "networkidle" });
      await sleep(400);
      await page.evaluate(([n, p, f]) => {
        document.querySelector("[data-protocol-option='" + p + "']").click();
        const set = (field, value) => {
          const all = [...document.querySelectorAll("[name='" + field + "']")];
          const el = all.find(e => !e.disabled) || all[0];
          el.value = value;
          el.dispatchEvent(new Event("change", { bubbles: true }));
        };
        set("name", n);
        Object.entries(f).forEach(([field, value]) => set(field, value));
        document.querySelector("[name='name']").form.requestSubmit();
      }, [name, protocol, fields]).catch(() => { /* the submit navigated before the call returned */ });
      await sleep(1500);
    }
  };
  const rdpName = "Test-RDP-Hochladen";
  const vncName = "Test-VNC-Hochladen";
  await ensure(rdpName, "Rdp", { host: "desktop", port: "3389", targetUserName: "demo", targetPassword: "demo-only-pw", keyboardLayout: "en-us-qwerty", engine: "" });
  await ensure(vncName, "Vnc", { host: "desktop", port: "5901", targetPassword: "demo-pw1", engine: "" });
  const all = await servers();
  const rdp = all.find(s => s.name === rdpName);
  const vnc = all.find(s => s.name === vncName);
  check("connections there", [!!rdp, !!vnc], [true, true]);
  onDesktop("pkill xclip; true");

  // By the connection: a tab opened before is still there beside it.
  const screenFrame = id => page.frames().find(f => f.url().includes("/display/" + id + "/screen"));
  const waitReady = async id => {
    for (let i = 0; i < 40; i++) {
      await sleep(500);
      const frame = screenFrame(id);
      if (frame && await frame.evaluate(() => window.__screen && window.__screen.frames > 0).catch(() => false)) { return frame; }
    }
    return screenFrame(id);
  };
  // On the phone most actions are behind "...".
  const openMore = async () => {
    const shown = await page.evaluate(() => { const b = document.querySelector("[data-action='upload']"); return !!b && b.getBoundingClientRect().height > 0; });
    const more = page.locator(".tab-action-more-trigger").first();
    if (!shown && await more.count()) {
      await more.tap();
      await sleep(400);
    }
  };
  const uploadButton = async () => {
    await openMore();
    const there = await page.evaluate(() => { const b = document.querySelector("[data-action='upload']"); return !!b && b.getBoundingClientRect().height > 0; });
    await page.evaluate(() => document.querySelectorAll(".tab-action-overflow-panel").forEach(p => { p.style.display = "none"; }));
    return there;
  };
  // A tap on the button opens the device's picker (here: Playwright's chooser) - and picks these files.
  const sendFiles = async files => {
    await openMore();
    const [chooser] = await Promise.all([page.waitForEvent("filechooser", { timeout: 5000 }), page.locator("[data-action='upload']").tap()]);
    await chooser.setFiles(files);
  };

  // --- VNC: cannot take files, no button.
  await page.goto(BASE + "/?open=" + vnc.id, { waitUntil: "networkidle" });
  await waitReady(vnc.id);
  await sleep(800);
  check("VNC: no button to send files", await uploadButton(), false);

  // --- RDP: the button, the picker, the files on the machine.
  await page.goto(BASE + "/?open=" + rdp.id, { waitUntil: "networkidle" });
  const frame = await waitReady(rdp.id);
  await sleep(1500);
  check("RDP: the toolbar sends files to the session again", await uploadButton(), true);
  await sendFiles([
    { name: "vom-telefon.txt", mimeType: "text/plain", buffer: Buffer.from("Hallo aus dem Telefon\n") },
    { name: "foto.jpg", mimeType: "image/jpeg", buffer: Buffer.alloc(300 * 1024, 7) },
  ]);
  let paths = [];
  for (let i = 0; i < 20 && paths.length < 2; i++) { await sleep(700); paths = remoteFiles(); }
  check("the picked files are files on the machine's clipboard", paths.map(p => p.split("/").pop()).sort(), ["foto.jpg", "vom-telefon.txt"]);
  check("and the session reads them whole", paths.map(p => onDesktop("wc -c < '" + p + "'")).sort(), ["22", "307200"]);

  // --- Picked while the connection was gone: kept, and sent once it is back.
  onDesktop("pkill xclip; true");
  // The connection goes, as when a phone puts the page away for the picker - and in that moment the files come.
  const [waiting, status] = await frame.evaluate(() => {
    (window.__sockets || []).forEach(socket => socket.close());
    const kept = window.MatgateScreen.pasteFiles([new File(["spaeter\n"], "danach.txt", { type: "text/plain" })]);
    const notice = document.getElementById("notice");
    return [kept, notice.classList.contains("hidden") ? "" : notice.textContent];
  });
  check("without a connection the files wait, and the page says so", [waiting, /sobald sie wieder steht|once it is back/.test(status)], [true, true]);
  paths = [];
  for (let i = 0; i < 40 && !paths.length; i++) { await sleep(700); paths = remoteFiles(); }
  check("back again, they go in by themselves", paths.map(p => p.split("/").pop()), ["danach.txt"]);

  await page.evaluate(async names => {
    const doc = new DOMParser().parseFromString(await (await fetch("/admin?tab=servers", { credentials: "same-origin" })).text(), "text/html");
    for (const row of doc.querySelectorAll("tr")) {
      const cell = ((row.querySelector("td") || {}).textContent || "").trim();
      const form = row.querySelector("form[action$='/delete']");
      if (form && names.includes(cell)) {
        await fetch(form.getAttribute("action"), { method: "POST", body: new FormData(form), credentials: "same-origin", redirect: "manual" });
      }
    }
  }, [rdpName, vncName]);

  await b.close();
  console.log("failed: " + JSON.stringify(failures));
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.error("ABORTED " + e.stack); process.exit(1); });
