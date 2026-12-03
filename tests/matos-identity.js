// Matgate bound to MatIdentity the way MatOS binds it (the MATIDENTITY_* variables, not Administration -> Sign-in), end to end against a
// real MatIdentity built from the checkout next to Matgate's (or MATIDENTITY_SOURCE). Checked:
//   - a view opened without a session goes through the sign-in straight on to MatIdentity and back into the view;
//   - MatIdentity's role "admin" makes the person an administrator of Matgate;
//   - Administration -> Sign-in shows MatIdentity as set from outside, not to be changed;
//   - ?local=1 still shows the password form; an unreachable MatIdentity comes back as the sign-in page with a word;
//   - a new language and theme keep the session one from MatIdentity (capped, ended by it);
//   - MatIdentity's "sign out everywhere" reaches Matgate (back-channel logout): a live SSH terminal closes at once, and the session
//     ends at its next request;
//   - signing out in Matgate ends the session at MatIdentity too (end-session): MatIdentity ends that one session (by sid), a second
//     browser of the same person keeps its terminal and session, and the next view asks for the password again;
//   - a token of MatIdentity (client credentials) is taken on /api/state, as GET /api says;
//   - a logout token that is not MatIdentity's is refused.
// It starts its own containers (MatIdentity, a Matgate, a network) and removes them again.
//
//   docker compose -f docker-compose.yml build matgate     (the image under test: matgate-tests-matgate, or MATGATE_TEST_IMAGE)
//   node matos-identity.js
const { chromium } = require("playwright-core");
const { execFileSync } = require("child_process");
const path = require("path");
const fs = require("fs");

const GATE = "http://127.0.0.1:18093";
const IDP = "http://127.0.0.1:18094";
const NETWORK = "matgate-identity-test";
const IDP_CONTAINER = "matgate-identity-idp";
const GATE_CONTAINER = "matgate-identity-gate";
// A machine to open a terminal on (the image the test stack uses for its own).
const SSH_CONTAINER = "matgate-identity-ssh";
const IDP_KEY = "identity-test-only-key";
const GATE_KEY = "identity-test-only-api-key";
const IMAGE = process.env.MATGATE_TEST_IMAGE || "matgate-tests-matgate";
const sleep = ms => new Promise(r => setTimeout(r, ms));
const failures = [];
const check = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  console.log((ok ? "ok   " : "FAIL ") + name + "  got=" + JSON.stringify(got) + (ok ? "" : " want=" + JSON.stringify(want)));
  if (!ok) failures.push(name);
};
const docker = args => execFileSync("docker", args, { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] });
const removeAll = (always = false) => {
  // MATGATE_TEST_KEEP=1 leaves them for a look after the run; the next run removes them first.
  if (!always && process.env.MATGATE_TEST_KEEP) { console.log("     kept: " + [GATE_CONTAINER, IDP_CONTAINER, SSH_CONTAINER].join(", ")); return; }
  for (const name of [GATE_CONTAINER, IDP_CONTAINER, SSH_CONTAINER]) { try { docker(["rm", "-f", name]); } catch { /* not there */ } }
  try { docker(["network", "rm", NETWORK]); } catch { /* not there */ }
};
const waitFor = async (url, what) => {
  for (let i = 0; i < 160; i++) {
    try { if ((await fetch(url)).ok) { return; } } catch { /* starting */ }
    await sleep(500);
  }
  throw new Error(what + " did not start");
};
const idp = async (method, url, body) => {
  const response = await fetch(IDP + url, {
    method,
    headers: { "X-Api-Key": IDP_KEY, "Content-Type": url.startsWith("/scim") ? "application/scim+json" : "application/json" },
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await response.text();
  if (!response.ok) { throw new Error(method + " " + url + " -> " + response.status + " " + text); }
  return text ? JSON.parse(text) : null;
};
// The MatIdentity checkout: MATIDENTITY_SOURCE, else a folder MatIdentity beside one of the folders above this one.
const source = () => {
  if (process.env.MATIDENTITY_SOURCE) { return process.env.MATIDENTITY_SOURCE; }
  for (let dir = path.resolve(__dirname, ".."); dir !== path.dirname(dir); dir = path.dirname(dir)) {
    const candidate = path.join(path.dirname(dir), "MatIdentity");
    if (fs.existsSync(path.join(candidate, "Dockerfile"))) { return candidate; }
  }
  return null;
};

(async () => {
  const matIdentity = source();
  if (!matIdentity) {
    console.log("skipped: no MatIdentity checkout (MATIDENTITY_SOURCE)");
    return;
  }

  console.log("building MatIdentity from " + matIdentity + " ...");
  execFileSync("docker", ["build", "-q", "-t", "matgate-test-matidentity", matIdentity], { stdio: ["ignore", "ignore", "inherit"] });
  removeAll(true);
  docker(["network", "create", NETWORK]);
  docker(["run", "-d", "--name", SSH_CONTAINER, "--network", NETWORK, "-e", "USER_NAME=demo", "-e", "USER_PASSWORD=demo-only-pw",
    "-e", "PASSWORD_ACCESS=true", "lscr.io/linuxserver/openssh-server:latest"]);
  docker(["run", "-d", "--name", IDP_CONTAINER, "--network", NETWORK, "-p", "127.0.0.1:18094:2300",
    "-e", "ASPNETCORE_ENVIRONMENT=Development", "-e", "MAT_API_KEY=" + IDP_KEY, "-e", "MatIdentity__Issuer=" + IDP + "/",
    "matgate-test-matidentity"]);
  await waitFor(IDP + "/.well-known/openid-configuration", "MatIdentity");

  // ---- Matgate as MatOS registers it: its addresses, its back-channel logout on the internal address, its roles decided by MatIdentity.
  const app = await idp("PUT", "/api/v1/clients/matgate", {
    displayName: "Matgate", homeUrl: GATE + "/", redirectUris: [GATE + "/signin-oidc"], postLogoutRedirectUris: [GATE + "/signout-callback-oidc"],
    backchannelLogoutUri: "http://" + GATE_CONTAINER + ":8080/signout-backchannel", allowSignIn: true, allowMachine: true,
    renewSecret: true, openToEveryone: true, roleMode: "matidentity",
    roles: [{ key: "admin", label: "Administrator" }, { key: "user", label: "User" }],
  });
  check("MatIdentity has Matgate as an app with a secret", !!app.clientSecret, true);

  docker(["run", "-d", "--name", GATE_CONTAINER, "--network", NETWORK, "-p", "127.0.0.1:18093:8080",
    "-e", "MATGATE_ADMIN_USER=root", "-e", "MATGATE_ADMIN_PASSWORD=identity-test-only-pw", "-e", "MATGATE_GUACAMOLE=off",
    "-e", "MATGATE_AGENT_UPDATE_URL=http://127.0.0.1:9/", "-e", "MAT_API_KEY=" + GATE_KEY,
    "-e", "MATIDENTITY_AUTHORITY=" + IDP + "/", "-e", "MATIDENTITY_CLIENT_ID=matgate", "-e", "MATIDENTITY_CLIENT_SECRET=" + app.clientSecret,
    "-e", "MATIDENTITY_INTERNAL_URL=http://" + IDP_CONTAINER + ":2300",
    IMAGE]);
  await waitFor(GATE + "/api/health", "Matgate");

  const b = await chromium.launch({ headless: true });
  try {
    const ctx = await b.newContext({ viewport: { width: 1280, height: 800 }, locale: "en-GB" });
    const page = await ctx.newPage();
    page.on("pageerror", e => { console.log("JS ERROR: " + e.message); failures.push("JS error"); });
    const signInAtIdentity = async (on = page) => {
      await on.fill("input[name='Input.Username']", "admin@example.com");
      await on.fill("input[name='Input.Password']", "Start12345");
      await Promise.all([on.waitForURL(u => u.toString().startsWith(GATE), { timeout: 30000 }), on.click("form button[type='submit']:not([data-passkey-signin])")]);
      await on.waitForLoadState("networkidle");
    };

    // ---- the way in from a launcher of MatOS
    await page.goto(GATE + "/view/ssh", { waitUntil: "domcontentloaded" });
    await page.waitForURL(u => u.toString().startsWith(IDP), { timeout: 20000 });
    check("a view without a session goes straight on to MatIdentity", page.url().startsWith(IDP), true);
    await signInAtIdentity();
    check("and comes back into the view", new URL(page.url()).pathname, "/view/ssh");
    check("signed in: the view is there", await page.evaluate(() => document.documentElement.dataset.viewer), "ssh");
    const admin = await page.evaluate(async () => (await fetch("/admin", { credentials: "same-origin", redirect: "manual" })).status);
    check("MatIdentity's role admin makes an administrator of Matgate", admin, 200);
    await page.goto(GATE + "/admin?tab=sso", { waitUntil: "networkidle" });
    check("Administration -> Sign-in shows MatIdentity as set from outside", await page.evaluate(() => [
      !!document.querySelector("[data-sso-card='matIdentity'] [data-sso-fixed]"),
      document.querySelector("[name='matIdentityAuthority']").disabled,
    ]), [true, true]);

    // ---- the way in with a password stays, in another browser
    const other = await (await b.newContext()).newPage();
    await other.goto(GATE + "/login?local=1", { waitUntil: "domcontentloaded" });
    check("?local=1 shows the password form", await other.evaluate(() => !!document.querySelector("input[name='password']")), true);
    await other.goto(GATE + "/login?signedOut=1", { waitUntil: "domcontentloaded" });
    check("after signing out the sign-in page stays", new URL(other.url()).pathname, "/login");

    // ---- a token of MatIdentity on /api/state (GET /api names MatIdentity as a way in)
    const api = await (await fetch(GATE + "/api")).json();
    check("GET /api names MatIdentity", (api.auth && api.auth.identity || "").startsWith(IDP), true);
    // The way MatOS calls an app: a client of its own that may call Matgate, asking for the scope app:matgate (audience: matgate).
    const caller = await idp("PUT", "/api/v1/clients/matgate-caller", { displayName: "Caller", allowSignIn: false, allowMachine: true, renewSecret: true, callTargets: ["matgate"] });
    const token = await (await fetch(IDP + "/connect/token", {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: new URLSearchParams({ grant_type: "client_credentials", client_id: "matgate-caller", client_secret: caller.clientSecret, scope: "app:matgate" }),
    })).json();
    if (token.access_token) {
      const claims = JSON.parse(Buffer.from(token.access_token.split(".")[1], "base64url").toString());
      console.log("     token: " + JSON.stringify({ aud: claims.aud, sub: claims.sub, client_id: claims.client_id, iss: claims.iss }));
      check("a token of MatIdentity is taken on /api/state", (await fetch(GATE + "/api/state", { headers: { Authorization: "Bearer " + token.access_token } })).status, 200);
    }
    else {
      console.log("     no client-credentials token from MatIdentity: " + JSON.stringify(token));
    }
    check("a made-up bearer token is not", (await fetch(GATE + "/api/state", { headers: { Authorization: "Bearer abc.def.ghi" } })).status, 401);

    // ---- a forged logout token is refused; MatIdentity's own one ends the session
    const forged = await fetch(GATE + "/signout-backchannel", {
      method: "POST", headers: { "Content-Type": "application/x-www-form-urlencoded" }, body: "logout_token=eyJhbGciOiJub25lIn0.eyJzdWIiOiJ4In0.",
    });
    check("a logout token that is not MatIdentity's is refused", forged.status, 400);
    const people = await idp("GET", "/scim/v2/Users?filter=" + encodeURIComponent('userName eq "admin@example.com"'));
    const person = (people.Resources || [])[0];

    // ---- the cookie issued anew (another language, another theme) is still the session from MatIdentity: capped, and ended by it
    const cookieEnds = async () => {
      const cookie = (await ctx.cookies(GATE)).find(c => c.name === "Matgate.Auth");
      return cookie ? cookie.expires - Date.now() / 1000 : null;
    };
    await page.goto(GATE + "/language/en?returnUrl=" + encodeURIComponent("/view/ssh"), { waitUntil: "networkidle" });
    await page.click("[data-viewer-menu] > summary");
    const themeSaved = page.waitForResponse(r => new URL(r.url()).pathname === "/account" && r.request().method() === "POST");
    await page.click("[data-viewer-menu] [data-theme-choice='dark']");
    check("the theme is saved from the view's menu", (await themeSaved).status(), 204);
    const left = await cookieEnds();
    check("after a new language and theme the session still ends within twelve hours", left !== null && left > 0 && left <= 12 * 3600 + 60, true);

    // ---- a live session: an SSH terminal (the own engine) to a machine on the test's network
    await page.goto(GATE + "/admin/servers/new", { waitUntil: "networkidle" });
    await page.evaluate(() => {
      document.querySelector("[data-protocol-option='Ssh']").click();
      const set = (field, value) => { const el = [...document.querySelectorAll("[name='" + field + "']")].find(e => !e.disabled); if (el) { el.value = value; el.dispatchEvent(new Event("change", { bubbles: true })); } };
      set("name", "Identity-SSH"); set("host", "matgate-identity-ssh"); set("port", "2222"); set("targetUserName", "demo"); set("targetPassword", "demo-only-pw"); set("engine", "");
      document.querySelector("[name='name']").form.requestSubmit();
    }).catch(() => { });
    await sleep(1500);
    const sockets = [];
    page.on("websocket", socket => { if (/terminal-socket/.test(socket.url())) { sockets.push(socket); socket.on("close", () => { socket.closedAt = Date.now(); }); } });
    await page.goto(GATE + "/view/ssh", { waitUntil: "networkidle" });
    check("before: the session holds", new URL(page.url()).pathname, "/view/ssh");
    await page.locator("#server-manager [data-manager-server]", { hasText: "Identity-SSH" }).first().click();
    for (let i = 0; i < 40 && !sockets.length; i++) { await sleep(250); }
    await sleep(1500);
    check("an SSH terminal is open in the view", sockets.length > 0 && !sockets[0].closedAt, true);

    await idp("POST", "/api/v1/people/" + encodeURIComponent(person.id) + "/actions/signOut");
    for (let i = 0; i < 40 && sockets.length && !sockets[0].closedAt; i++) { await sleep(250); }
    check("MatIdentity's sign-out everywhere closes the live terminal at once, not at the next request", !!(sockets[0] && sockets[0].closedAt), true);
    await page.goto(GATE + "/view/ssh", { waitUntil: "domcontentloaded" });
    await page.waitForURL(u => !u.toString().startsWith(GATE + "/view/"), { timeout: 20000 }).catch(() => { });
    check("MatIdentity's sign-out everywhere ends the Matgate session (back-channel)", page.url().startsWith(GATE + "/view/"), false);

    // ---- in again, then out in Matgate: the session at MatIdentity ends as well
    if (page.url().startsWith(IDP)) {
      await signInAtIdentity();
    }
    check("signed in again", new URL(page.url()).pathname, "/view/ssh");
    // The same person in a second browser: another session at MatIdentity (another sid), with a terminal of its own.
    const second = await (await b.newContext({ viewport: { width: 1280, height: 800 }, locale: "en-GB" })).newPage();
    const secondSockets = [];
    second.on("websocket", socket => { if (/terminal-socket/.test(socket.url())) { secondSockets.push(socket); socket.on("close", () => { socket.closedAt = Date.now(); }); } });
    await second.goto(GATE + "/view/ssh", { waitUntil: "domcontentloaded" });
    await second.waitForURL(u => u.toString().startsWith(IDP), { timeout: 20000 });
    await signInAtIdentity(second);
    await second.locator("#server-manager [data-manager-server]", { hasText: "Identity-SSH" }).first().click();
    for (let i = 0; i < 40 && !secondSockets.length; i++) { await sleep(250); }
    await sleep(1000);
    check("a second browser of the same person has a terminal open", secondSockets.length > 0 && !secondSockets[0].closedAt, true);

    // Another language first: the sign-out must still reach MatIdentity with the session's ID token.
    await page.goto(GATE + "/language/de?returnUrl=" + encodeURIComponent("/view/ssh"), { waitUntil: "networkidle" });
    await page.click("[data-viewer-menu] > summary");
    await Promise.all([
      page.waitForURL(u => u.toString().startsWith(GATE + "/login"), { timeout: 30000 }),
      page.click("[data-viewer-menu] .account-menu-logout button"),
    ]);
    check("signing out lands on the sign-in page, not straight back in", new URL(page.url()).searchParams.get("signedOut"), "1");
    // MatIdentity ends that one session (by its sid) and tells Matgate: the second browser's session and terminal are another's.
    await sleep(3000);
    const gateLog = execFileSync("docker", ["logs", GATE_CONTAINER], { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] });
    check("MatIdentity told Matgate that one session ended (back-channel logout by sid)", /ended the sessions of \S+ \(sid [A-Za-z0-9_-]+\)/.test(gateLog), true);
    check("the other browser's terminal stays open (only the ended session's things end)", !!(secondSockets[0] && !secondSockets[0].closedAt), true);
    await second.goto(GATE + "/view/ssh", { waitUntil: "domcontentloaded" });
    check("and its session holds", new URL(second.url()).pathname, "/view/ssh");
    await page.goto(GATE + "/view/rdp", { waitUntil: "domcontentloaded" });
    await page.waitForURL(u => u.toString().startsWith(IDP), { timeout: 20000 }).catch(() => { });
    check("the next view asks MatIdentity for the password again (end-session)",
      page.url().startsWith(IDP) && await page.locator("input[name='Input.Password']").count() > 0, true);

    // ---- MatIdentity gone: the sign-in page with its password form and a word, not an error
    // Matgate keeps MatIdentity's discovery a while: a fresh start finds it gone.
    docker(["stop", IDP_CONTAINER]);
    docker(["restart", GATE_CONTAINER]);
    await waitFor(GATE + "/api/health", "Matgate again");
    const down = await (await b.newContext()).newPage();
    await down.goto(GATE + "/view/vnc", { waitUntil: "domcontentloaded" });
    await sleep(1500);
    check("MatIdentity unreachable: the sign-in page says so and offers the password",
      await down.evaluate(() => [new URLSearchParams(location.search).get("sso"), !!document.querySelector("input[name='password']")]), ["unreachable", true]);
  }
  finally {
    await b.close();
    removeAll();
  }

  console.log(failures.length ? "\nFAILED: " + failures.join(", ") : "\nALL OK");
  process.exit(failures.length ? 1 : 0);
})().catch(e => { console.log("ABORTED " + e.stack); removeAll(); process.exit(2); });
