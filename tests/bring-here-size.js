// "Bring it here" (0.58.2): a session that ran on a phone, taken on a computer, takes the computer's window size at
// once - and back on the phone the phone's. Matgate put the new viewer's size into the session as an int, which the
// JSON reader skipped: the picture stayed at the size of the device it came from.
const { chromium } = require("playwright-core");
const BASE = "http://127.0.0.1:18091";
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};

(async () => {
  const b = await chromium.launch({ headless: true });
  try {
    const login = async ctx => {
      const page = await ctx.newPage();
      page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
      await page.goto(BASE + "/login", { waitUntil: "networkidle" });
      await page.fill("input[name='username']", "admin");
      await page.fill("input[name='password']", "test-only-pw");
      await Promise.all([page.waitForURL(u => !/login/.test(u.toString()), { timeout: 20000 }), page.click(".login-submit")]);
      return page;
    };
    const desk = await login(await b.newContext({ viewport: { width: 1400, height: 900 } }));
    const servers = async () => {
      const text = await (await desk.request.get(BASE + "/")).text();
      return JSON.parse(text.match(/const availableServers = (\[.*?\]);/s)[1]);
    };
    // The RDP connection of display.js, made here when it is not there.
    let rdp = (await servers()).find(s => s.name === "Test-RDP");
    if (!rdp) {
      await desk.goto(BASE + "/admin/servers/new", { waitUntil: "networkidle" });
      await sleep(400);
      await desk.evaluate(() => {
        document.querySelector("[data-protocol-option='Rdp']").click();
        const set = (field, value) => {
          const all = [...document.querySelectorAll("[name='" + field + "']")];
          const el = all.find(e => !e.disabled) || all[0];
          el.value = value;
          el.dispatchEvent(new Event("change", { bubbles: true }));
        };
        Object.entries({ name: "Test-RDP", host: "desktop", port: "3389", targetUserName: "demo", targetPassword: "demo-only-pw", keyboardLayout: "en-us-qwerty", engine: "" }).forEach(([f, v]) => set(f, v));
        document.querySelector("[name='name']").form.requestSubmit();
      }).catch(() => {});
      await sleep(1500);
      rdp = (await servers()).find(s => s.name === "Test-RDP");
    }

    const frameOf = page => page.frames().find(f => /\/display\/.+\/screen/.test(f.url()));
    // The picture's size next to the size the page asks for (even, as the engine makes it).
    const look = page => frameOf(page).evaluate(() => {
      const fit = window.MatgateScreen.state().fit;
      const canvas = document.querySelector("canvas");
      return { got: [canvas.width, canvas.height], want: [fit.fitWidth & ~1, fit.fitHeight & ~1] };
    }).catch(() => null);
    const settles = async page => {
      let seen = null;
      for (let i = 0; i < 30; i++) {
        await sleep(500);
        seen = await look(page);
        if (seen && seen.got[0] === seen.want[0] && seen.got[1] === seen.want[1]) { break; }
      }
      return seen;
    };
    const bringHere = async page => {
      for (let i = 0; i < 40; i++) {
        await sleep(500);
        const asked = frameOf(page) && await frameOf(page).evaluate(() => !document.getElementById("notice").classList.contains("hidden") && document.querySelectorAll("#notice button").length > 1).catch(() => false);
        if (asked) { break; }
      }
      await frameOf(page).evaluate(() => document.querySelector("#notice button").click());
    };

    // --- On the phone first.
    const phoneCtx = await b.newContext({ viewport: { width: 390, height: 700 }, isMobile: true, hasTouch: true });
    const phone = await login(phoneCtx);
    await phone.goto(BASE + "/?open=" + rdp.id, { waitUntil: "networkidle" });
    for (let i = 0; i < 60 && !frameOf(phone); i++) { await sleep(300); }
    const onPhone = await settles(phone);
    check("on the phone: the phone's size, upright", [onPhone.got[0] === onPhone.want[0], onPhone.got[1] > onPhone.got[0]], [true, true]);

    // --- Brought to the computer: the computer's size.
    await desk.goto(BASE + "/?open=" + rdp.id, { waitUntil: "networkidle" });
    await bringHere(desk);
    const onDesk = await settles(desk);
    check("brought to the computer, it takes the computer's window size", [onDesk.got, onDesk.got[0] > onDesk.got[1]], [onDesk.want, true]);
    check("it is the same session", await frameOf(desk).evaluate(() => window.__screen.attached), true);

    // --- And back on the phone: the phone's again.
    await sleep(1000);
    await frameOf(phone).evaluate(() => document.querySelector("#notice button").click());
    const back = await settles(phone);
    check("taken back on the phone, the phone's size again", back.got, back.want);

    await phone.evaluate(() => { const a = document.querySelector("#connection-tab-actions [data-action='disconnect']"); if (a) { a.click(); } }).catch(() => {});
    await sleep(800);
  }
  finally {
    await b.close();
  }
  console.log(failures.length ? "\n" + failures.length + " FAILED: " + failures.join(", ") : "\nall passed");
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.error("ABORTED " + e.stack); process.exit(1); });
