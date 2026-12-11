using Mat.Desk.Server;
using System.Buffers.Binary;
using System.Security.Claims;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using SharpCompress.Common;
using SharpCompress.Readers;
using Matgate.Models;
using Matgate.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Matgate.Web;

public static partial class EndpointMapping
{
    private const string FaviconSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" width="256" height="256" viewBox="0 0 256 256">
          <!-- MatGate: ein Tor mit Bogen, durch den Durchgang führt ein Pfeil hinein – ein Zugang zu allem im Netz. Icon system (Matthix.Apps proposals/icon-system): main colour #0A7D57. -->
          <defs>
            <linearGradient id="tile" x1="0" y1="0" x2="0.55" y2="1">
              <stop offset="0" stop-color="#59A67A"/>
              <stop offset="1" stop-color="#0B6949"/>
            </linearGradient>
            <linearGradient id="paper" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0" stop-color="#FFFFFF"/>
              <stop offset="1" stop-color="#E5F5EC"/>
            </linearGradient>
            <filter id="lift" x="-25%" y="-25%" width="150%" height="160%">
              <feDropShadow dx="0" dy="6" stdDeviation="7" flood-color="#012719" flood-opacity="0.4"/>
            </filter>
          </defs>
          <rect x="16" y="16" width="224" height="224" rx="52" fill="url(#tile)"/>
          <rect x="44" y="196" width="168" height="12" rx="6" fill="#FFFFFF" fill-opacity="0.4"/>
          <path fill-rule="evenodd" d="M62 198V118A66 66 0 0 1 194 118V198Z M98 198V124A30 30 0 0 1 158 124V198Z" fill="url(#paper)" filter="url(#lift)"/>
          <path d="M98 198V124A30 30 0 0 1 158 124V198Z" fill="#FFFFFF" fill-opacity="0.22"/>
          <path d="M80 70A66 66 0 0 1 176 70" fill="none" stroke="#035C3F" stroke-opacity="0.22" stroke-width="8" stroke-linecap="round"/>
          <path d="M108 162H146" stroke="#FFFFFF" stroke-width="12" stroke-linecap="round"/>
          <path d="M130 144L148 162L130 180" fill="none" stroke="#FFFFFF" stroke-width="12" stroke-linecap="round" stroke-linejoin="round"/>
        </svg>
        """;

    private const string PwaManifestJson = """
        {
          "name": "Matgate",
          "short_name": "Matgate",
          "description": "Gateway for your home network",
          "id": "/",
          "start_url": "/",
          "scope": "/",
          "display": "fullscreen",
          "display_override": ["fullscreen", "standalone", "minimal-ui"],
          "orientation": "any",
          "theme_color": "#171d1a",
          "background_color": "#171d1a",
          "icons": [
            {
              "src": "/icon-192.png",
              "sizes": "192x192",
              "type": "image/png",
              "purpose": "any maskable"
            },
            {
              "src": "/icon-512.png",
              "sizes": "512x512",
              "type": "image/png",
              "purpose": "any maskable"
            }
          ]
        }
        """;

    // What the installed app shows when the gateway cannot be reached. Everything is inline -
    // a page that loads something would be the one page that must not. The colours are the
    // built-in palette, light and dark, so it looks like the app it stands in for rather than
    // like a browser error.
    //
    // The service worker answers the FAILED navigation with this page, so the address bar still
    // holds the page that was wanted: reloading goes back exactly there, no guessing needed.
    private const string OfflinePageHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex">
        <meta name="color-scheme" content="light dark">
        <!-- An empty icon on purpose: without it the browser asks for /favicon.ico, and a request
             that cannot succeed is the last thing this page needs. -->
        <link rel="icon" href="data:,">
        <title>Matgate</title>
        <style>
          :root {
            --bg: #f4f6f4; --panel: #ffffff; --text: #1f2725; --muted: #5d6763;
            --line: #dce2de; --accent: #176b5b; --accent-2: #2b5876;
            --shadow: 0 10px 24px rgb(31 39 37 / 10%);
          }
          @media (prefers-color-scheme: dark) {
            :root {
              --bg: #0f1412; --panel: #161c19; --text: #edf2ef; --muted: #a0aca6;
              --line: #2f3d37; --accent: #5bc2a8; --accent-2: #8cb8e0;
              --shadow: 0 12px 28px rgb(0 0 0 / 42%);
            }
          }
          * { box-sizing: border-box; }
          body {
            align-items: center; background: var(--bg); color: var(--text);
            display: flex; justify-content: center; margin: 0; min-height: 100vh; padding: 24px;
            font: 15px/1.55 "Segoe UI", system-ui, -apple-system, sans-serif;
          }
          .card {
            background: var(--panel); border: 1px solid var(--line); border-radius: 12px;
            box-shadow: var(--shadow); max-width: 420px; padding: 32px 28px; text-align: center; width: 100%;
          }
          .brand { align-items: center; display: inline-flex; gap: 9px; margin-bottom: 26px; }
          .brand-mark {
            align-items: center; background: var(--accent); border-radius: 8px; color: var(--panel);
            display: inline-flex; height: 28px; justify-content: center; width: 28px;
          }
          .brand-word { font-size: 15px; font-weight: 700; letter-spacing: .14em; }
          .brand-word span { color: var(--accent); }
          /* The ring beats slowly while waiting and turns while a probe is in flight - the only
             moving thing on the page, so it reads as "still trying" without saying it twice. */
          .ring {
            align-items: center; border: 2px solid var(--line); border-radius: 50%;
            color: var(--muted); display: flex; height: 76px; justify-content: center;
            margin: 0 auto 20px; position: relative; width: 76px;
          }
          .ring::after {
            border: 2px solid var(--accent); border-radius: 50%; content: ""; inset: -2px;
            opacity: 0; position: absolute;
          }
          .ring { animation: breathe 2.8s ease-in-out infinite; }
          .ring.busy::after { animation: spin 1s linear infinite; border-color: var(--accent) transparent transparent transparent; opacity: 1; }
          @keyframes breathe { 0%, 100% { border-color: var(--line); } 50% { border-color: var(--accent); } }
          @keyframes spin { to { transform: rotate(360deg); } }
          @media (prefers-reduced-motion: reduce) {
            .ring, .ring.busy::after { animation: none; }
            .ring.busy::after { opacity: 1; border-color: var(--accent); }
          }
          h1 { font-size: 21px; margin: 0 0 8px; }
          p { color: var(--muted); margin: 0 0 22px; }
          button {
            background: var(--accent); border: 1px solid var(--accent); border-radius: 8px;
            color: var(--panel); cursor: pointer; font: inherit; font-weight: 600;
            padding: 9px 20px; width: 100%;
          }
          button:hover { filter: brightness(1.08); }
          .status { color: var(--muted); font-size: 13px; margin: 14px 0 0; min-height: 1.5em; }
        </style>
        </head>
        <body>
        <main class="card">
          <span class="brand">
            <span class="brand-mark" aria-hidden="true">
              <svg width="17" height="17" viewBox="0 0 64 64" xmlns="http://www.w3.org/2000/svg"><path d="M17 48 V16 H47 V48 H40 V23 H24 V48 Z" fill="currentColor"/></svg>
            </span>
            <span class="brand-word"><span>MAT</span>GATE</span>
          </span>
          <div class="ring" id="ring" aria-hidden="true">
            <svg width="30" height="30" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round"><path d="M5 12.5a10 10 0 0 1 4-2.4"/><path d="M1.5 8.5a15 15 0 0 1 5-3.1"/><path d="M15 10.1a10 10 0 0 1 4 2.4"/><path d="M17.5 5.4a15 15 0 0 1 5 3.1"/><path d="M8.5 16.4a5 5 0 0 1 7 0"/><path d="M12 20h.01"/><path d="M3 3l18 18"/></svg>
          </div>
          <h1 id="title">No connection</h1>
          <p id="text">Matgate cannot be reached right now. Either the network is gone, or the gateway is restarting.</p>
          <button id="retry" type="button">Try again</button>
          <p class="status" id="status"></p>
        </main>
        <script>
          var de = (navigator.language || "").toLowerCase().indexOf("de") === 0;
          var words = de
            ? { title: "Keine Verbindung",
                text: "Matgate ist gerade nicht erreichbar. Entweder ist das Netz weg, oder das Gateway startet neu.",
                retry: "Erneut versuchen", checking: "Wird geprüft ...", back: "Verbindung da - lädt neu ...",
                next: function (s) { return "Nächster Versuch in " + s + " s"; } }
            : { title: "No connection",
                text: "Matgate cannot be reached right now. Either the network is gone, or the gateway is restarting.",
                retry: "Try again", checking: "Checking ...", back: "Back - reloading ...",
                next: function (s) { return "Next try in " + s + " s"; } };

          document.documentElement.lang = de ? "de" : "en";
          document.getElementById("title").textContent = words.title;
          document.getElementById("text").textContent = words.text;
          document.getElementById("retry").textContent = words.retry;
          var statusLine = document.getElementById("status");
          var ring = document.getElementById("ring");

          // Backing off instead of hammering: a gateway that is restarting does not come back
          // faster because the page asks ten times a second.
          var waits = [5, 5, 10, 20, 30];
          var attempt = 0;
          var seconds = waits[0];
          var timer = 0;

          async function probe() {
            clearInterval(timer);
            ring.classList.add("busy");
            statusLine.textContent = words.checking;
            try {
              // The manifest needs no sign-in and is tiny - the cheapest proof that the gateway
              // answers at all.
              await fetch("/manifest.webmanifest", { cache: "no-store" });
              statusLine.textContent = words.back;
              location.reload();
              return;
            }
            catch (error) {
              ring.classList.remove("busy");
              attempt = Math.min(attempt + 1, waits.length - 1);
              countdown(waits[attempt]);
            }
          }

          function countdown(from) {
            seconds = from;
            statusLine.textContent = words.next(seconds);
            clearInterval(timer);
            timer = setInterval(function () {
              seconds -= 1;
              if (seconds <= 0) { probe(); return; }
              statusLine.textContent = words.next(seconds);
            }, 1000);
          }

          document.getElementById("retry").addEventListener("click", probe);
          window.addEventListener("online", probe);
          countdown(waits[0]);
        </script>
        </body>
        </html>
        """;

    // One cache with one entry in it: the offline page. The app shell is deliberately NOT cached -
    // every HTML response carries the whole application, and serving a stale one would be worse
    // than serving nothing. The only thing this worker adds is an answer for a page load that
    // fails, so the installed app shows its own face instead of the browser's error.
    private const string ServiceWorkerJs = """
        const OFFLINE_CACHE = 'matgate-offline-v1';
        const OFFLINE_PAGE = '/offline';

        self.addEventListener('install', event => {
          event.waitUntil((async () => {
            try {
              const cache = await caches.open(OFFLINE_CACHE);
              await cache.add(new Request(OFFLINE_PAGE, { cache: 'reload' }));
            }
            catch (error) {
              // Installed while already offline: the worker still takes over, it just has no page
              // to fall back on until the next update.
            }

            await self.skipWaiting();
          })());
        });

        self.addEventListener('activate', event => {
          event.waitUntil((async () => {
            const cacheNames = await caches.keys();
            await Promise.all(cacheNames
              .filter(cacheName => cacheName !== OFFLINE_CACHE)
              .map(cacheName => caches.delete(cacheName)));
            await self.clients.claim();
          })());
        });

        self.addEventListener('fetch', event => {
          const request = event.request;
          if (request.method !== 'GET') {
            return;
          }

          const url = new URL(request.url);
          if (url.origin !== self.location.origin) {
            return;
          }

          // Only a page load gets the fallback. Everything else - the API, the tunnel, an icon -
          // passes through and is allowed to fail, because the page that asked for it is the one
          // that knows what a failure means.
          if (request.mode === 'navigate') {
            event.respondWith((async () => {
              try {
                return await fetch(request);
              }
              catch (error) {
                const cache = await caches.open(OFFLINE_CACHE);
                const page = await cache.match(OFFLINE_PAGE);
                return page || Response.error();
              }
            })());
            return;
          }

          event.respondWith(fetch(request));
        });
        """;

    private static readonly uint[] PngCrcTable = CreatePngCrcTable();
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly byte[] PwaIcon180 = CreatePwaIconPng(180);
    private static readonly byte[] PwaIcon192 = CreatePwaIconPng(192);
    private static readonly byte[] PwaIcon512 = CreatePwaIconPng(512);

    private static byte[] CreatePwaIconPng(int size)
    {
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            var ny = size <= 1 ? 0d : (double)y / (size - 1);
            for (var x = 0; x < size; x++)
            {
                var nx = size <= 1 ? 0d : (double)x / (size - 1);
                var t = Math.Clamp((nx * 0.66) + (ny * 0.34), 0d, 1d);
                var r = Lerp(0x17, 0x2b, t);
                var g = Lerp(0x6b, 0x58, t);
                var b = Lerp(0x5b, 0x76, t);
                var dx = nx - 0.42;
                var dy = ny - 0.30;
                var glow = Math.Max(0d, 1d - Math.Sqrt((dx * dx) + (dy * dy)) * 1.85) * 18d;
                SetPixel(pixels, size, x, y, ClampToByte(r + glow), ClampToByte(g + glow), ClampToByte(b + glow), 255);
            }
        }

        // Geometric gate glyph (matches the app logo): top lintel + two pillars, open bottom.
        FillRect(pixels, size, (int)(size * 0.266), (int)(size * 0.25), (int)(size * 0.734), (int)(size * 0.359), 246, 250, 248, 255);
        FillRect(pixels, size, (int)(size * 0.266), (int)(size * 0.25), (int)(size * 0.375), (int)(size * 0.75), 246, 250, 248, 255);
        FillRect(pixels, size, (int)(size * 0.625), (int)(size * 0.25), (int)(size * 0.734), (int)(size * 0.75), 246, 250, 248, 255);

        return EncodePng(size, size, pixels);
    }

    private static byte[] EncodePng(int width, int height, byte[] rgba)
    {
        var stride = width * 4;
        var raw = new byte[height * (stride + 1)];
        for (var y = 0; y < height; y++)
        {
            raw[y * (stride + 1)] = 0;
            Buffer.BlockCopy(rgba, y * stride, raw, (y * (stride + 1)) + 1, stride);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        using var png = new MemoryStream();
        png.Write(PngSignature);

        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(header.Slice(4, 4), height);
        header[8] = 8;
        header[9] = 6;
        header[10] = 0;
        header[11] = 0;
        header[12] = 0;
        WritePngChunk(png, "IHDR", header);
        WritePngChunk(png, "IDAT", compressed.ToArray());
        WritePngChunk(png, "IEND", ReadOnlySpan<byte>.Empty);
        return png.ToArray();
    }

    private static void WritePngChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lengthBytes, (uint)data.Length);
        stream.Write(lengthBytes);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        if (!data.IsEmpty)
        {
            stream.Write(data);
        }

        var crc = ComputePngCrc(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(lengthBytes, crc);
        stream.Write(lengthBytes);
    }

    private static uint ComputePngCrc(ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in typeBytes)
        {
            crc = PngCrcTable[(int)((crc ^ value) & 0xFF)] ^ (crc >> 8);
        }

        foreach (var value in data)
        {
            crc = PngCrcTable[(int)((crc ^ value) & 0xFF)] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] CreatePngCrcTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var crc = (uint)index;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 1 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }

            table[index] = crc;
        }

        return table;
    }

    private static void FillRect(byte[] pixels, int size, int left, int top, int right, int bottom, byte r, byte g, byte b, byte a)
    {
        var minX = Math.Clamp(left, 0, size);
        var minY = Math.Clamp(top, 0, size);
        var maxX = Math.Clamp(right, 0, size);
        var maxY = Math.Clamp(bottom, 0, size);

        for (var y = minY; y < maxY; y++)
        {
            for (var x = minX; x < maxX; x++)
            {
                SetPixel(pixels, size, x, y, r, g, b, a);
            }
        }
    }

    private static void SetPixel(byte[] pixels, int size, int x, int y, byte r, byte g, byte b, byte a)
    {
        var index = ((y * size) + x) * 4;
        pixels[index] = r;
        pixels[index + 1] = g;
        pixels[index + 2] = b;
        pixels[index + 3] = a;
    }

    private static byte ClampToByte(double value)
    {
        return (byte)Math.Clamp((int)Math.Round(value), 0, 255);
    }

    private static double Lerp(byte start, byte end, double t)
    {
        return start + ((end - start) * Math.Clamp(t, 0d, 1d));
    }

    public static void MapMatgateEndpoints(this WebApplication app)
    {
        MapAgentEndpoints(app);
        MapDisplayEndpoints(app);
        MapSshEndpoints(app);
        MapDatabaseEndpoints(app);
        MapCredentialEndpoints(app);
        MapGroupEndpoints(app);
        MapAccessEndpoints(app);
        MapSsoEndpoints(app);
        MapKeyBarEndpoints(app);
        MapFolderEndpoints(app);
        MapKeptSessionEndpoints(app);
        MapWebsiteSiteEndpoints(app);
        MapAppEndpoints(app);
        MapDeskEndpoints(app);
        MapViewEndpoints(app);
        // "app" and "version" let ThixGate recognise a Matgate when an account is added (docs/thixgate-plan.md).
        app.MapGet("/health", () => Results.Ok(new { status = "ok", app = "matgate", version = HtmlViews.ApplicationVersion() }));
        app.MapMethods("/favicon.svg", new[] { "GET", "HEAD" }, () => Results.Text(FaviconSvg, "image/svg+xml"));
        app.MapMethods("/favicon.ico", new[] { "GET", "HEAD" }, () => Results.Text(FaviconSvg, "image/svg+xml"));
        app.MapMethods("/pwa-icon.svg", new[] { "GET", "HEAD" }, () => Results.Text(FaviconSvg, "image/svg+xml"));
        app.MapMethods("/icon-180.png", new[] { "GET", "HEAD" }, () => Results.File(PwaIcon180, "image/png"));
        app.MapMethods("/icon-192.png", new[] { "GET", "HEAD" }, () => Results.File(PwaIcon192, "image/png"));
        app.MapMethods("/icon-512.png", new[] { "GET", "HEAD" }, () => Results.File(PwaIcon512, "image/png"));
        app.MapMethods("/apple-touch-icon.png", new[] { "GET", "HEAD" }, () => Results.File(PwaIcon180, "image/png"));
        app.MapMethods("/manifest.webmanifest", new[] { "GET", "HEAD" }, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            context.Response.Headers.Pragma = "no-cache";
            return Results.Text(PwaManifestJson, "application/manifest+json");
        });
        app.MapMethods("/sw.js", new[] { "GET", "HEAD" }, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            context.Response.Headers.Pragma = "no-cache";
            return Results.Text(ServiceWorkerJs, "application/javascript");
        });
        // Cacheable on purpose, and without a sign-in: the service worker keeps a copy of this
        // page, and there is nothing of anyone's in it.
        app.MapMethods("/offline", new[] { "GET", "HEAD" }, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Content(OfflinePageHtml, "text/html; charset=utf-8");
        });
        app.MapGet("/api/ping", () => Results.Ok(new { serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }))
            .RequireAuthorization();
        app.MapGet("/language/{language}", SetLanguage);

        app.MapGet("/login", (HttpContext context, HtmlViews views, SsoSettingsService sso) =>
        {
            var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
            if (context.User.Identity?.IsAuthenticated == true)
            {
                return Results.Redirect(returnUrl);
            }

            // MatIdentity set by a shell (MatOS): a person comes from its home screen already signed in there, so the sign-in page is
            // not in the way - straight on to MatIdentity and back (MatDesign docs/PLATFORM.md "Sign-in with MatIdentity"). The page
            // stays for the way in when it is down (?local=1), after signing out, after a failed sign-in and while an account waits to
            // be linked.
            var query = context.Request.Query;
            if (sso.MatIdentityFixed && sso.Current.Find(SsoProvider.MatIdentity) is not null
                && !query.ContainsKey("local") && !query.ContainsKey("link") && !query.ContainsKey("sso") && !query.ContainsKey("signedOut"))
            {
                return Results.Redirect("/login/sso/" + SsoProvider.MatIdentity + "?returnUrl=" + Uri.EscapeDataString(returnUrl));
            }

            return Results.Content(views.Login(context), "text/html");
        });

        app.MapPost("/login", SignInAsync).RequireRateLimiting("login");
        // The same limiter as the login: a six-digit code can be guessed in a million attempts, and
        // without a brake that is a matter of minutes.
        app.MapPost("/login/totp", SignInTotpAsync).RequireRateLimiting("login");
        app.MapPost("/logout", SignOutAsync).RequireAuthorization();

        // First-run setup wizard: only reachable while NO user exists (see the gate in Program.cs
        // and the guards in the handlers); creates the admin account interactively.
        app.MapGet("/setup", SetupAsync);
        app.MapPost("/setup", SetupSubmitAsync).RequireRateLimiting("login");

        // Cookie-only auth probe for the edge proxy's forward_auth on /guacamole* (returns 200/401,
        // never a redirect) so the Guacamole webapp is only reachable by a signed-in Matgate user.
        app.MapMethods("/internal/guac-authz", new[] { "GET", "HEAD" }, async (HttpContext context, JsonDataStore store) =>
        {
            var user = await CurrentUserAsync(context, store);
            return user is null ? Results.Unauthorized() : Results.Ok();
        });
        app.MapGet("/", HomeAsync).RequireAuthorization();
        app.MapGet("/api/connections/panel", ConnectionsPanelAsync).RequireAuthorization();
        app.MapGet("/api/browser-farm/status", BrowserFarmStatusAsync).RequireAuthorization();
        // The theme preview is computed by the server, not by the page: that way the settings screen
        // shows exactly what comes out after saving - including the correction that keeps a too-pale
        // colour readable. Writing the same arithmetic twice would mean the two versions drift apart
        // sooner or later.
        app.MapGet("/api/theme/preview", ThemePreview).RequireAuthorization();
        app.MapGet("/forbidden", ForbiddenAsync).RequireAuthorization();
        app.MapGet("/connect/{id:guid}", ConnectAsync).RequireAuthorization();
        app.MapGet("/website/{id:guid}", WebsiteAsync).RequireAuthorization();
        app.MapGet("/website/{id:guid}/bootstrap.js", WebsiteBootstrapAsync).RequireAuthorization();
        app.MapGet("/website/{id:guid}/{tabId:guid}/bootstrap.js", WebsiteBootstrapAsync).RequireAuthorization();
        app.MapMethods("/website/{id:guid}/state", new[] { "GET", "POST" }, WebsiteStateAsync).RequireAuthorization();
        app.MapMethods("/website/{id:guid}/{tabId:guid}/state", new[] { "GET", "POST" }, WebsiteStateAsync).RequireAuthorization();
        app.MapMethods("/website/{id:guid}/{tabId:guid}/go", new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD" }, WebsiteGoAsync).RequireAuthorization();
        app.MapMethods("/website/{id:guid}/proxy", new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" }, WebsiteProxyAsync).RequireAuthorization();
        app.MapMethods("/website/{id:guid}/proxy/{**path}", new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" }, WebsiteProxyAsync).RequireAuthorization();
        app.MapMethods("/website/{id:guid}/{tabId:guid}/proxy", new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" }, WebsiteProxyAsync).RequireAuthorization();
        app.MapMethods("/website/{id:guid}/{tabId:guid}/proxy/{**path}", new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" }, WebsiteProxyAsync).RequireAuthorization();
        app.MapGet("/sessions", SessionsAsync).RequireAuthorization();
        app.MapGet("/workspaces", WorkspacesAsync).RequireAuthorization();
        app.MapGet("/workspaces/new", NewWorkspaceAsync).RequireAuthorization();
        app.MapPost("/workspaces", CreateWorkspaceAsync).RequireAuthorization();
        app.MapGet("/workspaces/{id:guid}", WorkspaceDetailAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/update", UpdateWorkspaceAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/extend", WorkspaceExtendAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/expire", WorkspaceExpireAsync).RequireAuthorization();
        // A place's settings as a fragment for the dialog in the file manager. Who may see them is
        // decided by the same check as on the page.
        app.MapGet("/api/workspaces/{id:guid}/settings", WorkspaceSettingsFragmentAsync).RequireAuthorization();
        // Sharing a place: the form for it and the creation itself. Both only for places - a connection
        // to someone else's machine is not something you hand on as a link.
        app.MapGet("/api/files/{id:guid}/share-form", ShareFormFragmentAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/share", ShareAreaAsync).RequireAuthorization();
        // A new place with a folder of its own, created from the file manager. Since the workspace
        // page left the menu, this is the way to get one - sharing only ever turned an existing
        // place into a share, it never made a new one.
        app.MapPost("/api/files/places", CreatePlaceAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/delete", DeleteWorkspaceAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/upload", WorkspaceUploadAsync).RequireAuthorization();
        app.MapGet("/workspaces/{id:guid}/download", WorkspaceDownloadAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/mkdir", WorkspaceCreateDirectoryAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/create-file", WorkspaceCreateFileAsync).RequireAuthorization();
        app.MapPost("/workspaces/{id:guid}/delete-entry", WorkspaceDeleteEntryAsync).RequireAuthorization();
        app.MapGet("/workspace/{id:guid}", WorkspacePublicAsync);
        app.MapPost("/workspace/{id:guid}/unlock", WorkspaceUnlockAsync);
        app.MapPost("/workspace/{id:guid}/upload", WorkspacePublicUploadAsync);
        app.MapGet("/workspace/{id:guid}/download", WorkspacePublicDownloadAsync);
        app.MapPost("/workspace/{id:guid}/mkdir", WorkspacePublicCreateDirectoryAsync);
        app.MapPost("/workspace/{id:guid}/create-file", WorkspacePublicCreateFileAsync);
        app.MapPost("/workspace/{id:guid}/delete-entry", WorkspacePublicDeleteEntryAsync);

        app.MapGet("/w/{id:guid}", WorkspacePublicAsync);
        app.MapPost("/w/{id:guid}/unlock", WorkspaceUnlockAsync);
        app.MapPost("/w/{id:guid}/upload", WorkspacePublicUploadAsync);
        app.MapGet("/w/{id:guid}/download", WorkspacePublicDownloadAsync);
        app.MapPost("/w/{id:guid}/mkdir", WorkspacePublicCreateDirectoryAsync);
        app.MapPost("/w/{id:guid}/create-file", WorkspacePublicCreateFileAsync);
        app.MapPost("/w/{id:guid}/delete-entry", WorkspacePublicDeleteEntryAsync);
        app.MapGet("/tools", ToolsAsync).RequireAuthorization();
        app.MapGet("/account", AccountAsync).RequireAuthorization();
        app.MapGet("/about", AboutAsync).RequireAuthorization();
        app.MapPost("/account", UpdateAccountAsync).RequireAuthorization();
        app.MapPost("/account/session", UpdateSessionPreferencesAsync).RequireAuthorization();
        app.MapPost("/account/home", UpdateHomeLayoutAsync).RequireAuthorization();
        app.MapPost("/account/totp/start", TotpStartAsync).RequireAuthorization();
        app.MapPost("/account/totp/confirm", TotpConfirmAsync).RequireAuthorization();
        app.MapPost("/account/totp/disable", TotpDisableAsync).RequireAuthorization();
        app.MapPost("/account/password", ChangeOwnPasswordAsync).RequireAuthorization();
        app.MapPost("/account/favorites/{id:guid}/toggle", ToggleFavoriteServerAsync).RequireAuthorization();
        app.MapPost("/api/tools/ping", ToolsPingAsync).RequireAuthorization();
        app.MapPost("/api/tools/lookup", ToolsLookupAsync).RequireAuthorization();
        app.MapPost("/api/tools/port-check", ToolsPortCheckAsync).RequireAuthorization();
        app.MapPost("/api/tools/download", ToolsDownloadAsync).RequireAuthorization();
        app.MapPost("/api/connections/{id:guid}/launch", LaunchConnectionAsync).RequireAuthorization();
        app.MapPost("/api/quick-connect", QuickConnectAsync).RequireAuthorization();
        app.MapPost("/api/sessions/{id}/keepalive", SessionKeepaliveAsync).RequireAuthorization();
        app.MapPost("/api/sessions/{id}/close", SessionCloseAsync).RequireAuthorization();
        app.MapPost("/api/browser-sessions/{id:guid}/keepalive", BrowserSessionKeepaliveAsync).RequireAuthorization();
        app.MapPost("/api/browser-sessions/{id:guid}/close", BrowserSessionCloseAsync).RequireAuthorization();
        app.MapPost("/admin/browser/{id:guid}/release", BrowserSessionAdminReleaseAsync).RequireAuthorization();
        app.MapPost("/admin/browser/settings", BrowserSettingsAsync).RequireAuthorization();
        app.MapPost("/admin/browser/connection", BrowserConnectionAsync).RequireAuthorization();
        app.MapPost("/admin/browser/test", BrowserTestAsync).RequireAuthorization();
        app.MapGet("/files/{id:guid}/view", FileViewerAsync).RequireAuthorization();
        app.MapGet("/api/connections/{id:guid}/sftp-home", SftpHomeDirectoryAsync).RequireAuthorization();
        app.MapGet("/api/files/{id:guid}/list", ListFilesAsync).RequireAuthorization();
        app.MapGet("/api/files/{id:guid}/download", DownloadFileAsync).RequireAuthorization();
        app.MapGet("/api/files/{id:guid}/view", ViewFileAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/zip", CreateZipAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/upload", UploadFileAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/create-file", CreateFileAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/extract", ExtractArchiveAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/mkdir", CreateDirectoryAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/copy", CopyFilesAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/copy-to", CopyFilesToServerAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/move", MoveFilesAsync).RequireAuthorization();
        // Renaming - a move inside the same folder - and downloading a whole selection as one
        // archive. Both were missing: the file manager could pack files into a folder but not
        // hand several of them out, and it could move an entry but not give it another name.
        app.MapPost("/api/files/{id:guid}/rename", RenameFileAsync).RequireAuthorization();
        app.MapGet("/api/files/{id:guid}/download-selection", DownloadSelectionAsync).RequireAuthorization();
        app.MapPost("/api/files/{id:guid}/delete", DeleteFilesAsync).RequireAuthorization();
        app.MapDelete("/api/files/{id:guid}", DeleteFileAsync).RequireAuthorization();

        app.MapGet("/admin", AdminHomeAsync).RequireAuthorization();
        // The list of every user, to search and sort; the tab itself shows one user at a time.
        app.MapGet("/admin/users", () => Results.Redirect("/admin?tab=users&view=list")).RequireAuthorization();
        app.MapGet("/admin/users/new", NewUserAsync).RequireAuthorization();
        app.MapPost("/admin/users", CreateUserAsync).RequireAuthorization();
        app.MapGet("/admin/users/{id:guid}", UserDetailAsync).RequireAuthorization();
        app.MapPost("/admin/users/{id:guid}/update", UpdateUserAsync).RequireAuthorization();
        app.MapPost("/admin/users/{id:guid}/access", UpdateUserAccessAsync).RequireAuthorization();
        app.MapPost("/admin/users/{id:guid}/password", ResetUserPasswordAsync).RequireAuthorization();
        app.MapPost("/admin/users/{id:guid}/totp-reset", ResetUserTotpAsync).RequireAuthorization();
        app.MapPost("/admin/users/{id:guid}/unlink", UnlinkExternalLoginAsync).RequireAuthorization();
        app.MapPost("/admin/users/{id:guid}/delete", DeleteUserAsync).RequireAuthorization();

        app.MapGet("/admin/servers", () => Results.Redirect("/admin?tab=servers")).RequireAuthorization();
        app.MapGet("/admin/servers/new", NewServerAsync).RequireAuthorization();
        app.MapGet("/admin/servers/done", ServerFormDoneAsync).RequireAuthorization();
        app.MapPost("/admin/servers", CreateServerAsync).RequireAuthorization();
        app.MapGet("/admin/servers/{id:guid}", ServerDetailAsync).RequireAuthorization();
        app.MapPost("/admin/servers/{id:guid}", UpdateServerAsync).RequireAuthorization();
        app.MapPost("/admin/servers/{id:guid}/delete", DeleteServerAsync).RequireAuthorization();
    }

    private static async Task<IResult> SetLanguage(string language, HttpContext context, JsonDataStore store)
    {
        var selectedLanguage = NormalizeLanguage(language);
        context.Response.Cookies.Append(
            HtmlViews.LanguageCookie,
            selectedLanguage,
            new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps
            });

        var currentUser = await CurrentUserAsync(context, store);
        if (currentUser is not null)
        {
            MatgateUser? updatedUser = null;
            await store.UpdateUsersAsync(users =>
            {
                updatedUser = users.FirstOrDefault(candidate => candidate.Id == currentUser.Id);
                if (updatedUser is null)
                {
                    return;
                }

                updatedUser.PreferredLanguage = selectedLanguage;
                updatedUser.UpdatedAt = DateTimeOffset.UtcNow;
            }, context.RequestAborted);

            if (updatedUser is not null)
            {
                var csrf = context.User.FindFirstValue("csrf") ?? "";
                if (!string.IsNullOrWhiteSpace(csrf))
                {
                    var persistent = ShouldPersistAuthentication(context);
                    await ReissueCookieAsync(context, updatedUser, csrf, selectedLanguage, updatedUser.PreferredTheme, persistent);
                }
            }
        }

        var returnUrl = context.Request.Query["returnUrl"].ToString();
        if (string.IsNullOrWhiteSpace(returnUrl)
            || !returnUrl.StartsWith("/", StringComparison.Ordinal)
            || returnUrl.StartsWith("//", StringComparison.Ordinal))
        {
            returnUrl = "/";
        }

        return Results.Redirect(returnUrl);
    }

    private static async Task<IResult> SignInAsync(
        HttpContext context,
        JsonDataStore store,
        PasswordHasher hasher,
        IDataProtectionProvider protection,
        HtmlViews views)
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var userName = form["username"].ToString();
        var password = form["password"].ToString();
        // The field accepts the username OR the account's email address.
        var user = await store.FindUserByNameOrEmailAsync(userName, context.RequestAborted);

        if (user is null || !user.IsEnabled || !hasher.Verify(password, user.PasswordHash))
        {
            return Results.Content(
                views.Login(context, HtmlViews.Translate(context, "Username or password is invalid.")),
                "text/html");
        }

        var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());

        // The password is right - but nobody is signed in yet. Instead of half a session the browser
        // gets a short-lived, signed ticket for exactly this one intermediate step; it carries nothing
        // but the id, the destination and an expiry.
        if (user.TotpEnabled && !string.IsNullOrWhiteSpace(user.TotpSecret))
        {
            AppendTotpTicket(context, protection, user.Id, returnUrl);
            return Results.Content(views.TotpChallenge(context), "text/html");
        }

        return await CompleteSignInAsync(context, user, hasher, returnUrl);
    }

    // The shared ending: every sign-in runs through here, with or without a second factor. Two
    // copies of it would be two places where one day something is missing.
    private static async Task<IResult> CompleteSignInAsync(
        HttpContext context,
        MatgateUser user,
        PasswordHasher hasher,
        string returnUrl,
        SsoSignIn? sso = null)
    {
        // An account of a sign-in service waiting for this user's password (EndpointMapping.Sso): linked now.
        await LinkPendingSsoAsync(context, user, context.RequestServices.GetRequiredService<JsonDataStore>());
        var principal = BuildPrincipal(user, hasher.GenerateSecret(24), user.PreferredLanguage, user.PreferredTheme, true);
        var properties = BuildAuthProperties(true);
        if (sso is not null)
        {
            // A session from a sign-in service (SsoSessions): it says who it is there and ends when MatIdentity ends it; bound by a shell
            // (capped) it also lasts at most SsoSessions.Lifetime without sliding. Its ID token stays with it, for the sign-out at the service.
            ((ClaimsIdentity)principal.Identity!).AddClaims(context.RequestServices.GetRequiredService<SsoSessions>().ClaimsFor(sso.Provider, sso.Subject, sso.SessionId, user.Id, sso.Capped));
            if (sso.Capped)
            {
                properties.AllowRefresh = false;
                properties.ExpiresUtc = DateTimeOffset.UtcNow.Add(SsoSessions.Lifetime);
            }
            if (!string.IsNullOrEmpty(sso.IdToken))
            {
                properties.StoreTokens([new AuthenticationToken { Name = SingleSignOn.IdTokenName, Value = sso.IdToken }]);
            }
        }

        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, properties);

        AppendRememberLoginCookie(context, true);
        context.Response.Cookies.Append(
            HtmlViews.ThemeCookie,
            NormalizeTheme(user.PreferredTheme),
            new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                HttpOnly = false,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps
            });

        return Results.Redirect(returnUrl);
    }

    private const string TotpTicketCookie = "Matgate.Totp";

    private static IDataProtector TotpProtector(IDataProtectionProvider protection)
    {
        return protection.CreateProtector("Matgate.Totp.v1");
    }

    private static void AppendTotpTicket(
        HttpContext context,
        IDataProtectionProvider protection,
        Guid userId,
        string returnUrl)
    {
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var payload = TotpProtector(protection).Protect($"{userId:N}|{expiresAt}|{returnUrl}");
        context.Response.Cookies.Append(TotpTicketCookie, payload, new CookieOptions
        {
            // Only for this one step and only for this browser session: no expiry in the cookie, the expiry
            // is in the ticket itself and is verified.
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
        });
    }

    private static (Guid UserId, string ReturnUrl)? ReadTotpTicket(HttpContext context, IDataProtectionProvider protection)
    {
        var raw = context.Request.Cookies[TotpTicketCookie];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string payload;
        try
        {
            payload = TotpProtector(protection).Unprotect(raw);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Tampered with, expired key, someone else's cookie - in every case: no ticket.
            return null;
        }

        var parts = payload.Split('|', 3);
        if (parts.Length != 3
            || !Guid.TryParseExact(parts[0], "N", out var userId)
            || !long.TryParse(parts[1], out var expiresAt)
            || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiresAt)
        {
            return null;
        }

        return (userId, NormalizeReturnUrl(parts[2]));
    }

    private static void ClearTotpTicket(HttpContext context)
    {
        context.Response.Cookies.Delete(TotpTicketCookie, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
        });
    }

    // The second step: the same path for the code from the app and for a recovery code. The length
    // does not say reliably enough which one it was - so the time-based code is checked first and
    // then the list of hashes.
    private static async Task<IResult> SignInTotpAsync(
        HttpContext context,
        JsonDataStore store,
        PasswordHasher hasher,
        IDataProtectionProvider protection,
        HtmlViews views)
    {
        var ticket = ReadTotpTicket(context, protection);
        if (ticket is null)
        {
            ClearTotpTicket(context);
            return Results.Content(
                views.Login(context, HtmlViews.Translate(context, "Please sign in again.")),
                "text/html");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var entered = form["code"].ToString();

        MatgateUser? angemeldet = null;
        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == ticket.Value.UserId);
            if (current is null || !current.IsEnabled || !current.TotpEnabled)
            {
                return;
            }

            if (TotpService.Verify(current.TotpSecret, entered, current.TotpLastStep, out var step))
            {
                current.TotpLastStep = step;
                angemeldet = current;
                return;
            }

            // No valid time-based code: perhaps a recovery code. That one is valid exactly once and is
            // used up in the process.
            var fingerprint = TotpService.HashRecoveryCode(entered);
            if (entered.Length > 0 && current.TotpRecoveryHashes.Remove(fingerprint))
            {
                angemeldet = current;
            }
        }, context.RequestAborted);

        if (angemeldet is null)
        {
            return Results.Content(
                views.TotpChallenge(context, HtmlViews.Translate(context, "That code is not valid.")),
                "text/html");
        }

        ClearTotpTicket(context);
        return await CompleteSignInAsync(context, angemeldet, hasher, ticket.Value.ReturnUrl);
    }

    // Basic sanity check for email addresses (MailAddress accepts the practically valid forms).
    private static bool IsValidEmail(string email)
    {
        return email.Length is > 2 and <= 200
            && !email.Contains(' ')
            && System.Net.Mail.MailAddress.TryCreate(email, out _);
    }

    private static async Task<IResult> SetupAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        if (await store.HasUsersAsync(context.RequestAborted))
        {
            return Results.Redirect("/login");
        }

        return Results.Content(views.Setup(context), "text/html");
    }

    private static async Task<IResult> SetupSubmitAsync(
        HttpContext context,
        JsonDataStore store,
        PasswordHasher hasher,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        if (await store.HasUsersAsync(context.RequestAborted))
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var userName = PasswordHasher.NormalizeUserName(form["username"].ToString());
        var email = form["email"].ToString().Trim();
        var password = form["password"].ToString();
        var passwordConfirm = form["passwordConfirm"].ToString();

        string? error = null;
        if (!PasswordHasher.IsValidUserName(userName))
        {
            error = HtmlViews.Translate(context, "Please choose a username (3-64 characters).");
        }
        else if (!IsValidEmail(email))
        {
            error = HtmlViews.Translate(context, "Please enter a valid email address.");
        }
        else if (password.Length < 10)
        {
            error = HtmlViews.Translate(context, "The password must be at least 10 characters long.");
        }
        else if (!string.Equals(password, passwordConfirm, StringComparison.Ordinal))
        {
            error = HtmlViews.Translate(context, "The passwords do not match.");
        }

        if (error is not null)
        {
            return Results.Content(views.Setup(context, error, userName, email), "text/html");
        }

        // Atomic create: the store gate serializes updates, and the inner count check makes a
        // concurrent double-submit a no-op for the loser.
        MatgateUser? created = null;
        await store.UpdateUsersAsync(users =>
        {
            if (users.Count > 0)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            created = new MatgateUser
            {
                UserName = userName,
                Email = email,
                DisplayName = userName,
                PasswordHash = hasher.Hash(password),
                GuacamolePassword = hasher.GenerateSecret(),
                IsAdmin = true,
                CanManageServers = true,
                CanCreateServers = true,
                CanQuickConnect = true,
                FileShare = new FileSharePermissions { Global = true, Connection = true, Personal = true },
                PreferredLanguage = HtmlViews.Language(context) == "de" ? "de" : "en",
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            users.Add(created);
        }, context.RequestAborted);

        if (created is null)
        {
            return Results.Redirect("/login");
        }

        await configWriter.SynchronizeAsync(context.RequestAborted);

        // Sign the fresh admin in right away and land on the home page.
        await context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            BuildPrincipal(created, hasher.GenerateSecret(24), created.PreferredLanguage, created.PreferredTheme, true),
            BuildAuthProperties(true));
        AppendRememberLoginCookie(context, true);
        return Results.Redirect("/");
    }

    private static async Task<IResult> SignOutAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var user = await CurrentUserAsync(context, store);
        if (!ValidateCsrf(context, form))
        {
            return Results.Content(views.Message(
                context,
                user,
                HtmlViews.Translate(context, "Invalid request"),
                HtmlViews.Translate(context, "The form has expired.")), "text/html");
        }

        if (user is not null)
        {
            // Signed out: the websites this user had open under host names of their own are closed to every
            // browser that still holds their cookie.
            context.RequestServices.GetRequiredService<WebsiteSiteService>().ForgetUser(user.Id);
        }

        // A session from MatIdentity ends there too (its ID token is in the cookie, read before the cookie goes).
        var idToken = await context.GetTokenAsync(CookieAuthenticationDefaults.AuthenticationScheme, SingleSignOn.IdTokenName);
        var provider = context.User.FindFirst(SsoSessions.ProviderClaim)?.Value;
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        // ?signedOut=1: the sign-in page does not send a person who just left straight back in through MatIdentity.
        return await SignOutAtServiceAsync(context, idToken, provider) ?? Results.Redirect("/login?signedOut=1");
    }

    private static async Task<IResult> HomeAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var allServers = await store.GetServersAsync(context.RequestAborted);
        // Folders that exist on their own show in the side panel also while empty.
        context.Items[HtmlViews.FolderObjectsKey] = (await store.GetFoldersAsync(context.RequestAborted)).Where(folder => folder.VisibleTo(user)).Select(folder => folder.Name).ToList();
        var servers = allServers
            .Where(server => server.IsEnabled && CanAccessServer(user, server))
            .OrderBy(server => server.OwnerUserId is null ? 0 : 1)
            .ThenBy(server => server.FolderName)
            .ThenBy(server => server.Name)
            .ToList();

        // The gateway's own file areas belong in the same list - they open like any other connection,
        // the file manager does not care that they sit on this machine. Appended after the servers so
        // a connection's own area is derived from a set that is already filtered by access.
        var fileAreas = context.RequestServices.GetService<FileShareService>();
        if (fileAreas is not null)
        {
            servers.AddRange(fileAreas.ListAreas(
                user,
                servers.Where(server => !ServerEndpoint.IsFileProtocol(server.Protocol)).ToList(),
                await WorkspaceAreasAsync(context, user, context.RequestAborted)));
        }

        var allWorkspaces = await workspaceService.GetWorkspacesAsync(context.RequestAborted);
        var visibleWorkspaces = VisibleWorkspacesForUser(user, allWorkspaces);

        Guid? openServerId = null;
        if (Guid.TryParse(context.Request.Query["open"], out var requestedOpen)
            && servers.Any(server => server.Id == requestedOpen))
        {
            openServerId = requestedOpen;
        }

        return Results.Content(
            views.SessionsWorkspace(context, user, servers, visibleWorkspaces, openServerId,
                SessionPreferences.KeptMinutes(user.Session) > 0
                    ? context.RequestServices.GetRequiredService<ShellStateStore>().Get(user.Id)
                    : null),
            "text/html");
    }

    // How many browser slots are free right now. It is on the home page because a website "via
    // Chromium VNC" fails on exactly this when they are all taken - and that used to show only on
    // opening. Numbers only, no addresses: who sits in which slot stays with the administration. The
    // sidecar is asked here, not while the page is built, so a slow or absent farm does not hold the
    // home page up.
    // What the UI would look like with the chosen colours - light and dark in one go, so switching
    // mode does not need a second request.
    private static IResult ThemePreview(HttpContext context, ThemeService themes)
    {
        var palette = themes.Resolve(context.Request.Query["theme"].ToString());
        var accent = context.Request.Query["accent"].ToString();
        var accent2 = context.Request.Query["accent2"].ToString();
        var background = context.Request.Query["background"].ToString();

        Dictionary<string, string> Satz(bool dark) => themes
            .Values(palette, dark, accent, accent2, background)
            .Where(entry => ThemeService.Accept(entry.Key, entry.Value))
            .ToDictionary(entry => "--" + entry.Key, entry => entry.Value);

        return Results.Json(new { light = Satz(false), dark = Satz(true) });
    }

    private static async Task<IResult> BrowserFarmStatusAsync(
        HttpContext context,
        JsonDataStore store,
        BrowserFarmSessionManager farmSessions)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!farmSessions.IsConfigured)
        {
            return Results.Ok(new { configured = false });
        }

        var status = await farmSessions.GetFarmStatusAsync(context.RequestAborted);
        if (status is null)
        {
            // Configured but not reachable - which is something else than "not there".
            return Results.Ok(new { configured = true, reachable = false });
        }

        return Results.Ok(new
        {
            configured = true,
            reachable = true,
            poolSize = status.PoolSize,
            busy = status.Busy,
            free = status.Free
        });
    }

    // Live data for the New-connection panel (HTML + availableServers), so the shell can refresh it
    // after a server/workspace change without a full page reload.
    private static async Task<IResult> ConnectionsPanelAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        // A focused view (?view=ssh) gets its list narrowed the same way as its page.
        if (Matgate.Platform.Viewer.Find(context.Request.Query["view"]) is { } viewer)
        {
            return Results.Content(
                views.ConnectionsPanelPayload(context, user, await ViewerServersAsync(viewer, user, context, store), [], viewer),
                "application/json");
        }

        var allServers = await store.GetServersAsync(context.RequestAborted);
        // Folders that exist on their own show in the side panel also while empty.
        context.Items[HtmlViews.FolderObjectsKey] = (await store.GetFoldersAsync(context.RequestAborted)).Where(folder => folder.VisibleTo(user)).Select(folder => folder.Name).ToList();
        var servers = allServers
            .Where(server => server.IsEnabled && CanAccessServer(user, server))
            .OrderBy(server => server.OwnerUserId is null ? 0 : 1)
            .ThenBy(server => server.FolderName)
            .ThenBy(server => server.Name)
            .ToList();

        // The gateway's own file areas sit in the same list, so they open like any other connection -
        // the file manager does not care that they are on this machine rather than a remote host.
        var shares = context.RequestServices.GetService<FileShareService>();
        if (shares is not null)
        {
            servers.AddRange(shares.ListAreas(
                user,
                await AccessibleServersAsync(user, store, context.RequestAborted),
                await WorkspaceAreasAsync(context, user, context.RequestAborted)));
        }

        var allWorkspaces = await workspaceService.GetWorkspacesAsync(context.RequestAborted);
        var visibleWorkspaces = VisibleWorkspacesForUser(user, allWorkspaces);

        return Results.Content(
            views.ConnectionsPanelPayload(context, user, servers, visibleWorkspaces),
            "application/json");
    }

    // The workspaces the way the file manager needs them as places. Filtered by the same rule as on
    // the workspace page - two rules for the same question would be one too many.
    private static async Task<IReadOnlyList<FileShareService.WorkspaceArea>> WorkspaceAreasAsync(
        HttpContext context,
        MatgateUser user,
        CancellationToken cancellationToken)
    {
        var service = context.RequestServices.GetService<WorkspaceService>();
        if (service is null)
        {
            return [];
        }

        var visible = VisibleWorkspacesForUser(user, await service.GetWorkspacesAsync(cancellationToken));
        return
        [
            .. visible
                .Where(workspace => workspace.IsEnabled)
                .Select(workspace => new FileShareService.WorkspaceArea(
                    workspace.Id,
                    // A slash in the name would read as another level that is not there.
                    (workspace.Name ?? "").Replace('/', '-'),
                    service.GetWorkspaceFilesRoot(workspace),
                    workspace.AllowUploads)),
        ];
    }

    private static IReadOnlyList<WorkspaceDefinition> VisibleWorkspacesForUser(
        MatgateUser user,
        IReadOnlyList<WorkspaceDefinition> workspaces)
    {
        return user.IsAdmin
            ? workspaces.OrderBy(workspace => workspace.Name).ToList()
            : workspaces.Where(workspace => workspace.OwnerUserId == user.Id).OrderBy(workspace => workspace.Name).ToList();
    }

    private static async Task<IResult> ForbiddenAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await CurrentUserAsync(context, store);
        return Results.Content(
            views.Message(
                context,
                user,
                HtmlViews.Translate(context, "No access"),
                HtmlViews.Translate(context, "Your user is not allowed to perform this action.")),
            "text/html");
    }

    private static async Task<IResult> ConnectAsync(Guid id, HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        // Not only the saved connections: the gateway's own places have ids too, and the "Files"
        // entry in the menu points right here. Looking only in the server list answered that entry
        // with "No access" whenever the shell did not intercept the click - opening it in a new tab,
        // for instance.
        var server = await ResolveServerForUserAsync(id, user, context, store);
        if (server is null || !server.IsEnabled || !CanAccessServer(user, server))
        {
            return Results.Content(views.Message(
                context,
                user,
                HtmlViews.Translate(context, "No access"),
                HtmlViews.Translate(context, "This server is not shared with you.")), "text/html");
        }

        return Results.Redirect($"/?open={id}");
    }

    private static async Task<IResult> WebsiteAsync(Guid id, HttpContext context, JsonDataStore store)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var server = await store.FindServerByIdAsync(id, context.RequestAborted);
        if (server is null || !server.IsEnabled || !CanAccessServer(user, server))
        {
            return Results.Redirect("/forbidden");
        }

        return Results.Redirect($"/?open={id}");
    }

    private static async Task<IResult> WebsiteBootstrapAsync(
        Guid id,
        Guid? tabId,
        HttpContext context,
        JsonDataStore store,
        WebsiteProxyService proxy)
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Matgate.Web.EndpointMapping")
            .LogDebug("Website bootstrap requested for {ServerId}", id);
        var access = await RequireWebsiteServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        WebsiteProxyService.PreventCaching(context.Response);
        return Results.Text(proxy.BuildBootstrapScript(context, access.Server!, tabId), "application/javascript");
    }

    private static async Task<IResult> WebsiteStateAsync(
        Guid id,
        Guid? tabId,
        HttpContext context,
        JsonDataStore store,
        WebsiteProxyService proxy)
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Matgate.Web.EndpointMapping")
            .LogDebug("Website state requested for {ServerId}", id);
        var access = await RequireWebsiteServerAsync(id, context, store);
        if (access.Result is not null)
        {
            await access.Result.ExecuteAsync(context);
            return Results.Empty;
        }

        return await proxy.HandleWebsiteStateAsync(context, access.Server!, tabId, context.RequestAborted);
    }

    private static async Task<IResult> WebsiteProxyAsync(
        Guid id,
        Guid? tabId,
        string? path,
        HttpContext context,
        JsonDataStore store,
        WebsiteProxyService proxy)
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Matgate.Web.EndpointMapping")
            .LogDebug("Website proxy requested for {ServerId} path {Path}", id, path ?? "");
        var access = await RequireWebsiteServerAsync(id, context, store);
        if (access.Result is not null)
        {
            await access.Result.ExecuteAsync(context);
            return Results.Empty;
        }

        if (!proxy.HasTarget(context, access.Server!, tabId))
        {
            // A browser tab that has no page yet, or a frame Matgate no longer knows where it was sent.
            return Results.NotFound();
        }

        await proxy.HandleProxyAsync(context, access.Server!, tabId, path, context.RequestAborted);
        return Results.Empty;
    }

    // A browser tab under a path of Matgate's follows a link or a redirect to another website: the page's
    // script and the redirects Matgate passes on send the frame here, and from here it goes to that
    // website's own frame. Anywhere: 0.27.0 let a page send the tab only to machines inside the network
    // and showed a page of its own for the rest - which stopped the owner's own names (they resolve to the
    // public address) and was not what he wanted from a browser. Whoever may quick-connect may open any
    // address anyway. What it costs is known: under a path every page runs under Matgate's own address;
    // the separation that keeps a page away from Matgate is a host name of its own (MATGATE_WEBSITE_HOST).
    private static async Task<IResult> WebsiteGoAsync(
        Guid id,
        Guid tabId,
        HttpContext context,
        JsonDataStore store,
        WebsiteProxyService proxy)
    {
        var access = await RequireWebsiteServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var server = access.Server!;
        var address = WebsiteSiteService.ParseAddress(context.Request.Query["u"].ToString());
        if (!server.WebsiteBrowse || server.WebsiteRenderMode != WebsiteRenderMode.Native || address is null)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "This is not a web address.") });
        }

        WebsiteProxyService.PreventCaching(context.Response);
        var url = proxy.Browse(context, server, tabId, address);
        return HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
            ? Results.Redirect(url)
            : Results.Redirect(url, permanent: false, preserveMethod: true);
    }

    private static async Task<IResult> SessionsAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var open = context.Request.Query["open"].ToString();
        return string.IsNullOrWhiteSpace(open)
            ? Results.Redirect("/")
            : Results.Redirect($"/?open={Uri.EscapeDataString(open)}");
    }

    private static async Task<IResult> WorkspacesAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var allWorkspaces = await workspaceService.GetWorkspacesAsync(context.RequestAborted);
        var visibleWorkspaces = VisibleWorkspacesForUser(user, allWorkspaces);

        var openIdValue = context.Request.Query["open"].ToString();
        if (Guid.TryParse(openIdValue, out var openId))
        {
            var selectedWorkspace = visibleWorkspaces.FirstOrDefault(workspace => workspace.Id == openId);
            if (selectedWorkspace is not null)
            {
                return Results.Redirect($"/workspaces/{selectedWorkspace.Id}");
            }
        }

        return Results.Content(
            views.Workspaces(
                context,
                user,
                visibleWorkspaces,
                null,
                null,
                [],
                [],
                false,
                "",
                store.WorkspaceRootDirectory),
            "text/html");
    }

    private static async Task<IResult> NewWorkspaceAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        return Results.Content(
            views.WorkspaceCreate(context, user, store.WorkspaceRootDirectory),
            "text/html");
    }

    private static async Task<IResult> CreateWorkspaceAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var name = Clean(form["name"].ToString(), "");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Results.Content(views.Message(
                context,
                user,
                HtmlViews.Translate(context, "Invalid request"),
                HtmlViews.Translate(context, "A workspace needs a name.")), "text/html");
        }

        WorkspaceDefinition created = new()
        {
            Name = name,
            Description = Clean(form["description"].ToString(), ""),
            // A free-form RootPath can point the workspace (and its shared note) at any path on the
            // host, so only global admins may set it; everyone else gets the managed per-workspace
            // directory under WorkspaceRootDirectory.
            RootPath = user.IsAdmin ? Clean(form["rootPath"].ToString(), "") : "",
            // The simplified create form omits these toggles - a new workspace is enabled and allows
            // uploads + text by default; they can be restricted later in the workspace settings.
            AllowUploads = true,
            IsEnabled = true,
            PublicAccessExpiresAt = DateTimeOffset.UtcNow.AddHours(ParseWorkspaceValidityHours(form, 24)),
            OwnerUserId = user.Id
        };

        var password = form["password"].ToString();
        if (!string.IsNullOrWhiteSpace(password))
        {
            workspaceService.SetAccessPassword(created, password);
        }

        await workspaceService.UpdateWorkspacesAsync(workspaces =>
        {
            workspaces.Add(created);
        }, context.RequestAborted);

        workspaceService.GetWorkspaceRoot(created);
        await workspaceService.RecordActivityAsync(
            created,
            context,
            user,
            "Created workspace",
            "/",
            created.Description,
            "Admin",
            context.RequestAborted);
        return Results.Redirect($"/workspaces/{created.Id}");
    }

    private static async Task<IResult> WorkspaceDetailAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var workspace = access.Workspace!;
        var listing = await workspaceService.ListFilesAsync(workspace, context.Request.Query["path"].ToString(), context.RequestAborted);
        var sessions = workspaceService.GetPresenceSnapshot(workspace.Id);
        workspaceService.TouchPresence(workspace, context, user, "Admin");
        var activityEntries = await workspaceService.GetActivityAsync(workspace, 200, context.RequestAborted);

        return Results.Content(
            views.WorkspaceDetail(
                context,
                user,
                workspace,
                listing,
                sessions,
                activityEntries,
                true,
                BuildWorkspacePublicUrl(context, workspace.Id),
                store.WorkspaceRootDirectory),
            "text/html");
    }

    // Who owns this place? Only your own may be shared by anyone. Everything else - the shared
    // folder, a connection's, a running session's - does not belong to one person alone: a link to
    // it shares what others put there, without them knowing. Hence administrators only, and only
    // with a password.
    private static bool IsOwnPlace(MatgateUser user, ServerEndpoint area)
    {
        return string.Equals(area.AreaKind, "user", StringComparison.Ordinal)
            && area.Id == FileShareService.PersonalAreaId(user.Id);
    }

    private static async Task<(ServerEndpoint? Area, IResult? Result, bool Own)> RequireShareableAreaAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return (null, Results.Unauthorized(), false);
        }

        var area = await ResolveServerForUserAsync(id, user, context, store);
        if (area is null || area.Protocol != ServerProtocol.Local || !CanAccessServer(user, area))
        {
            return (null, Results.NotFound(new { error = HtmlViews.Translate(context, "This server is not shared with you.") }), false);
        }

        if (string.Equals(area.AreaKind, "workspace", StringComparison.Ordinal))
        {
            return (null, Results.BadRequest(new { error = HtmlViews.Translate(context, "This place is already shared.") }), false);
        }

        return (area, null, IsOwnPlace(user, area));
    }

    private static async Task<IResult> ShareFormFragmentAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var (area, result, own) = await RequireShareableAreaAsync(id, context, store);
        if (result is not null)
        {
            return result;
        }

        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!own && !user.IsAdmin)
        {
            return Results.Json(
                new { error = HtmlViews.Translate(context, "Only an administrator may share this place.") },
                statusCode: StatusCodes.Status403Forbidden);
        }

        return Results.Content(views.ShareCreateDialog(context, area!, passwordRequired: !own), "text/html");
    }

    private static async Task<IResult> ShareAreaAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        WorkspaceService workspaceService)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var (area, result, own) = await RequireShareableAreaAsync(id, context, store);
        if (result is not null)
        {
            return result;
        }

        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!own && !user.IsAdmin)
        {
            return Results.Json(
                new { error = HtmlViews.Translate(context, "Only an administrator may share this place.") },
                statusCode: StatusCodes.Status403Forbidden);
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var password = form["password"].ToString();
        if (!own && password.Length < 8)
        {
            // Sharing someone else's place without a password would mean: whoever has the link has it all.
            return Results.BadRequest(new
            {
                error = HtmlViews.Translate(context, "A password of at least 8 characters is required for this place."),
            });
        }

        var hours = int.TryParse(form["publicAccessHours"].ToString(), out var h) ? Math.Clamp(h, 1, 24 * 365) : 24;
        var created = new WorkspaceDefinition
        {
            Name = Clean(form["name"].ToString(), area!.Name),
            Description = Clean(form["description"].ToString(), ""),
            // The id says that it is an existing place; the path says which one.
            AreaId = area.Id,
            RootPath = area.FileRootPath ?? "",
            OwnerUserId = user.Id,
            AllowUploads = IsChecked(form, "allowUploads") && !area.IsReadOnly,
            IsEnabled = true,
        };
        workspaceService.SetPublicAccessDuration(created, TimeSpan.FromHours(hours));
        if (password.Length > 0)
        {
            workspaceService.SetAccessPassword(created, password);
        }

        await store.UpdateWorkspacesAsync(list => list.Add(created), context.RequestAborted);
        return Results.Json(new { id = created.Id.ToString() });
    }

    // A name is all it takes. Everything else - the link, a password, how long it lasts - is set
    // afterwards in the settings, because at this moment nobody knows yet what the place is for.
    // The answer carries the id of the place, not of the share: the caller is a file manager and
    // wants to show the folder it just created.
    private static async Task<IResult> CreatePlaceAsync(
        HttpContext context,
        JsonDataStore store,
        WorkspaceService workspaceService)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var name = Clean(form["name"].ToString(), "");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "A workspace needs a name.") });
        }

        var created = new WorkspaceDefinition
        {
            Name = name,
            AllowUploads = true,
            IsEnabled = true,
            PublicAccessExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
            OwnerUserId = user.Id,
        };

        await workspaceService.UpdateWorkspacesAsync(list => list.Add(created), context.RequestAborted);
        workspaceService.GetWorkspaceRoot(created);
        await workspaceService.RecordActivityAsync(
            created,
            context,
            user,
            "Created workspace",
            "/",
            "",
            "Admin",
            context.RequestAborted);

        return Results.Json(new
        {
            id = created.Id.ToString(),
            placeId = FileShareService.WorkspaceAreaId(created.Id).ToString(),
        });
    }

    private static async Task<IResult> WorkspaceSettingsFragmentAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var workspace = access.Workspace!;
        var activity = await workspaceService.GetActivityAsync(workspace, 200, context.RequestAborted);
        return Results.Content(
            views.WorkspaceSettingsDialog(context, workspace, BuildWorkspacePublicUrl(context, workspace.Id), activity),
            "text/html");
    }

    private static async Task<IResult> UpdateWorkspaceAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var name = Clean(form["name"].ToString(), "");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Results.Content(views.Message(
                context,
                user,
                HtmlViews.Translate(context, "Invalid request"),
                HtmlViews.Translate(context, "A workspace needs a name.")), "text/html");
        }

        await workspaceService.UpdateWorkspacesAsync(workspaces =>
        {
            var stored = workspaces.FirstOrDefault(workspace => workspace.Id == id);
            if (stored is null)
            {
                return;
            }

            stored.Name = name;
            stored.Description = Clean(form["description"].ToString(), "");
            // Only global admins may (re)point RootPath at an arbitrary host path; for everyone else
            // keep the existing/managed path so a non-admin can't escape the workspace directory.
            // And only if the field was sent at all: a dialog that does not even offer the root path now
            // posts to this endpoint too - without this check, saving from there would have emptied it.
            if (user.IsAdmin && form.ContainsKey("rootPath"))
            {
                stored.RootPath = Clean(form["rootPath"].ToString(), "");
            }

            stored.AllowUploads = IsChecked(form, "allowUploads");
            stored.IsEnabled = IsChecked(form, "isEnabled");

            if (IsChecked(form, "clearPassword"))
            {
                workspaceService.ClearAccessPassword(stored);
            }
            else
            {
                var password = form["password"].ToString();
                if (!string.IsNullOrWhiteSpace(password))
                {
                    workspaceService.SetAccessPassword(stored, password);
                }
            }

            stored.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        await workspaceService.RecordActivityAsync(
            access.Workspace!,
            context,
            user,
            "Updated workspace settings",
            "/",
            name,
            "Admin",
            context.RequestAborted);
        return Results.Redirect($"/workspaces/{id}");
    }

    private static async Task<IResult> WorkspaceExtendAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var hours = ParseWorkspaceValidityHours(form, 24);
        await workspaceService.UpdateWorkspacesAsync(workspaces =>
        {
            var stored = workspaces.FirstOrDefault(workspace => workspace.Id == id);
            if (stored is null)
            {
                return;
            }

            workspaceService.ExtendPublicAccess(stored, TimeSpan.FromHours(hours));
            stored.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        await workspaceService.RecordActivityAsync(
            access.Workspace!,
            context,
            user,
            "Extended public access",
            "/",
            $"+{hours:N0} hours",
            "Admin",
            context.RequestAborted);
        // Quick-actions from the workspace list pass a returnUrl so the user stays on the list.
        var rawReturn = form["returnUrl"].ToString();
        if (!string.IsNullOrWhiteSpace(rawReturn))
        {
            return Results.Redirect(EmbedAwareRedirect(context, NormalizeReturnUrl(rawReturn)));
        }
        return Results.Redirect(WorkspaceTabRedirect(context, $"/workspaces/{id}", form, "settings"));
    }


    // Public access ended now (Administration -> Workspaces): the link stops working at once; "extend" opens it
    // again from now on.
    private static async Task<IResult> WorkspaceExpireAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        await workspaceService.UpdateWorkspacesAsync(workspaces =>
        {
            if (workspaces.FirstOrDefault(workspace => workspace.Id == id) is { } stored)
            {
                stored.PublicAccessExpiresAt = DateTimeOffset.UtcNow;
                stored.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }, context.RequestAborted);
        await workspaceService.RecordActivityAsync(access.Workspace!, context, user, "Ended public access", "/", "", "Admin", context.RequestAborted);
        var rawReturn = form["returnUrl"].ToString();
        return Results.Redirect(EmbedAwareRedirect(context, string.IsNullOrWhiteSpace(rawReturn) ? $"/workspaces/{id}?tab=settings" : NormalizeReturnUrl(rawReturn)));
    }
    private static async Task<IResult> DeleteWorkspaceAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var workspace = access.Workspace!;
        var rootPath = workspaceService.GetWorkspaceRoot(workspace);
        await workspaceService.UpdateWorkspacesAsync(workspaces =>
        {
            workspaces.RemoveAll(candidate => candidate.Id == id);
        }, context.RequestAborted);

        var managedRoot = store.WorkspaceRootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? store.WorkspaceRootDirectory
            : store.WorkspaceRootDirectory + Path.DirectorySeparatorChar;
        if ((string.Equals(rootPath, store.WorkspaceRootDirectory, StringComparison.OrdinalIgnoreCase)
                || rootPath.StartsWith(managedRoot, StringComparison.OrdinalIgnoreCase))
            && Directory.Exists(rootPath))
        {
            try
            {
                Directory.Delete(rootPath, recursive: true);
            }
            catch
            {
                // Ignore filesystem cleanup errors here; metadata removal already succeeded.
            }
        }

        await workspaceService.RecordActivityAsync(
            workspace,
            context,
            user,
            "Deleted workspace",
            "/",
            rootPath,
            "Admin",
            context.RequestAborted);
        // From the administration's list: back there.
        var rawReturn = form["returnUrl"].ToString();
        if (!string.IsNullOrWhiteSpace(rawReturn))
        {
            return Results.Redirect(EmbedAwareRedirect(context, NormalizeReturnUrl(rawReturn)));
        }

        return Results.Redirect("/workspaces");
    }

    private static async Task<IResult> WorkspaceUploadAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var path = form["path"].ToString();
        foreach (var file in form.Files)
        {
            if (file.Length <= 0)
            {
                continue;
            }

            await using var stream = file.OpenReadStream();
            await workspaceService.UploadAsync(access.Workspace!, path, stream, file.FileName, context.RequestAborted);
            await workspaceService.RecordActivityAsync(
                access.Workspace!,
                context,
                user,
                "Uploaded file",
                string.IsNullOrWhiteSpace(path) || path == "/" ? $"/{file.FileName}" : $"{path.TrimEnd('/')}/{file.FileName}",
                $"{file.Length:N0} bytes",
                "Admin",
                context.RequestAborted);
        }

        return Results.Redirect(WorkspaceTabRedirect(context, $"/workspaces/{id}", form, "files"));
    }

    private static async Task<IResult> WorkspaceDownloadAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        try
        {
            var download = await workspaceService.DownloadAsync(access.Workspace!, path, context.RequestAborted);
            await workspaceService.RecordActivityAsync(
                access.Workspace!,
                context,
                user,
                "Downloaded file",
                path ?? "/",
                download.FileName,
                "Admin",
                context.RequestAborted);
            return Results.File(download.Content, download.ContentType, download.FileName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or FileNotFoundException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> WorkspaceCreateDirectoryAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var path = form["path"].ToString();
        var name = Clean(form["name"].ToString(), "");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        await workspaceService.CreateDirectoryAsync(access.Workspace!, path, name, context.RequestAborted);
        await workspaceService.RecordActivityAsync(
            access.Workspace!,
            context,
            user,
            "Created folder",
            string.IsNullOrWhiteSpace(path) || path == "/" ? $"/{name}" : $"{path.TrimEnd('/')}/{name}",
            "",
            "Admin",
            context.RequestAborted);
        return Results.Redirect(WorkspaceTabRedirect(context, $"/workspaces/{id}", form, "files"));
    }

    private static async Task<IResult> WorkspaceCreateFileAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var path = form["path"].ToString();
        var name = Clean(form["name"].ToString(), "");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        await workspaceService.CreateFileAsync(access.Workspace!, path, name, context.RequestAborted);
        await workspaceService.RecordActivityAsync(
            access.Workspace!,
            context,
            user,
            "Created file",
            string.IsNullOrWhiteSpace(path) || path == "/" ? $"/{name}" : $"{path.TrimEnd('/')}/{name}",
            "",
            "Admin",
            context.RequestAborted);
        return Results.Redirect($"/workspaces/{id}?path={Uri.EscapeDataString(path)}");
    }

    private static async Task<IResult> WorkspaceDeleteEntryAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var access = await RequireWorkspaceAdminAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var path = form["path"].ToString();
        await workspaceService.DeleteAsync(access.Workspace!, path, context.RequestAborted);
        await workspaceService.RecordActivityAsync(
            access.Workspace!,
            context,
            user,
            "Deleted entry",
            path,
            "",
            "Admin",
            context.RequestAborted);
        return Results.Redirect(WorkspaceTabRedirect(context, $"/workspaces/{id}", form, "files"));
    }

    private static async Task<IResult> WorkspacePublicAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspacePublicAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Expired)
        {
            return Results.Content(views.WorkspaceExpired(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        if (access.PasswordRequired)
        {
            return Results.Content(views.WorkspacePassword(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        var workspace = access.Workspace!;
        var listing = await workspaceService.ListFilesAsync(workspace, path, context.RequestAborted);
        workspaceService.TouchPresence(workspace, context, access.User, "Public");
        var activityEntries = await workspaceService.GetActivityAsync(workspace, 200, context.RequestAborted);
        return Results.Content(
            views.WorkspacePublic(
                context,
                workspace,
                listing,
                workspaceService.GetPresenceSnapshot(workspace.Id),
                access.PublicUrl,
                false,
                activityEntries),
            "text/html");
    }

    private static async Task<IResult> WorkspaceUnlockAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspacePublicAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Expired)
        {
            return Results.Content(views.WorkspaceExpired(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        var workspace = access.Workspace!;
        if (!workspaceService.HasAccessPassword(workspace))
        {
            return Results.Redirect($"/workspace/{id}");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var password = form["password"].ToString();
        if (!workspaceService.VerifyAccessPassword(workspace, password))
        {
            return Results.Content(
                views.WorkspacePassword(context, workspace, access.PublicUrl, HtmlViews.Translate(context, "Username or password is invalid.")),
                "text/html");
        }

        workspaceService.IssueAccessGrant(context, workspace);
        await workspaceService.RecordActivityAsync(
            workspace,
            context,
            access.User,
            "Unlocked workspace",
            "/",
            "Password accepted",
            "Public",
            context.RequestAborted);
        return Results.Redirect($"/workspace/{id}");
    }

    private static async Task<IResult> WorkspacePublicUploadAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspacePublicAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Expired)
        {
            return Results.Content(views.WorkspaceExpired(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        if (access.PasswordRequired)
        {
            return Results.Content(views.WorkspacePassword(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        var workspace = access.Workspace!;
        if (!workspace.AllowUploads)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Uploads are disabled for this workspace.") });
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var path = form["path"].ToString();
        foreach (var file in form.Files)
        {
            if (file.Length <= 0)
            {
                continue;
            }

            await using var stream = file.OpenReadStream();
            await workspaceService.UploadAsync(workspace, path, stream, file.FileName, context.RequestAborted);
            await workspaceService.RecordActivityAsync(
                workspace,
                context,
                access.User,
                "Uploaded file",
                string.IsNullOrWhiteSpace(path) || path == "/" ? $"/{file.FileName}" : $"{path.TrimEnd('/')}/{file.FileName}",
                $"{file.Length:N0} bytes",
                "Public",
                context.RequestAborted);
        }

        return Results.Redirect(WorkspaceTabRedirect(context, $"/workspace/{id}", form, "files"));
    }

    private static async Task<IResult> WorkspacePublicDownloadAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspacePublicAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Expired)
        {
            return Results.Content(views.WorkspaceExpired(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        if (access.PasswordRequired)
        {
            return Results.Redirect($"/workspace/{id}");
        }

        try
        {
            var download = await workspaceService.DownloadAsync(access.Workspace!, path, context.RequestAborted);
            await workspaceService.RecordActivityAsync(
                access.Workspace!,
                context,
                access.User,
                "Downloaded file",
                path ?? "/",
                download.FileName,
                "Public",
                context.RequestAborted);
            return Results.File(download.Content, download.ContentType, download.FileName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or FileNotFoundException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> WorkspacePublicCreateDirectoryAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspacePublicAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Expired)
        {
            return Results.Content(views.WorkspaceExpired(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        if (access.PasswordRequired)
        {
            return Results.Content(views.WorkspacePassword(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        return Results.Forbid();
    }

    private static async Task<IResult> WorkspacePublicCreateFileAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspacePublicAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Expired)
        {
            return Results.Content(views.WorkspaceExpired(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        if (access.PasswordRequired)
        {
            return Results.Content(views.WorkspacePassword(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        return Results.Forbid();
    }

    private static async Task<IResult> WorkspacePublicDeleteEntryAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService)
    {
        var access = await RequireWorkspacePublicAsync(id, context, store, workspaceService);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Expired)
        {
            return Results.Content(views.WorkspaceExpired(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        if (access.PasswordRequired)
        {
            return Results.Content(views.WorkspacePassword(context, access.Workspace!, access.PublicUrl), "text/html");
        }

        return Results.Forbid();
    }

    private static string WorkspaceTabRedirect(HttpContext context, string baseUrl, IFormCollection form, string defaultTab)
    {
        var tab = Clean(form["tab"].ToString(), "");
        if (string.IsNullOrWhiteSpace(tab))
        {
            tab = Clean(context.Request.Query["tab"].ToString(), "");
        }

        tab = tab.ToLowerInvariant();
        if (tab is not ("files" or "text" or "log" or "info" or "settings"))
        {
            tab = defaultTab;
        }

        var path = Clean(form["returnPath"].ToString(), "");
        if (string.IsNullOrWhiteSpace(path))
        {
            path = Clean(form["path"].ToString(), "");
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            path = Clean(context.Request.Query["path"].ToString(), "");
        }

        var url = $"{baseUrl}?tab={Uri.EscapeDataString(tab)}";
        if (!string.IsNullOrWhiteSpace(path))
        {
            url += $"&path={Uri.EscapeDataString(path)}";
        }

        return EmbedAwareRedirect(context, url);
    }

    private static bool WantsJsonResponse(HttpRequest request)
    {
        var requestedWith = request.Headers["X-Requested-With"].ToString();
        if (string.Equals(requestedWith, "XMLHttpRequest", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var accept = request.Headers.Accept.ToString();
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static int ParseWorkspaceValidityHours(IFormCollection form, int fallback)
    {
        if (int.TryParse(form["publicAccessHours"].ToString(), out var hours))
        {
            return Math.Clamp(hours, 1, 24 * 365 * 10);
        }

        return fallback;
    }

    // Record a connection in the user's recently-used history (most recent first, capped). No-op for
    // ephemeral/ad-hoc ids that would never resolve again.
    private static async Task RecordRecentConnectionAsync(JsonDataStore store, Guid userId, Guid serverId, CancellationToken cancellationToken)
    {
        if (await store.FindServerByIdAsync(serverId, cancellationToken) is null)
        {
            return;
        }

        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == userId);
            if (current is null)
            {
                return;
            }

            current.RecentConnections ??= [];
            current.RecentConnections.RemoveAll(entry => entry.ServerId == serverId);
            current.RecentConnections.Insert(0, new RecentConnectionEntry { ServerId = serverId, UsedAt = DateTimeOffset.UtcNow });
            if (current.RecentConnections.Count > 12)
            {
                current.RecentConnections.RemoveRange(12, current.RecentConnections.Count - 12);
            }
        }, cancellationToken);
    }

    private static async Task<IResult> LaunchConnectionAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        GuacamoleConfigWriter configWriter,
        GuacamoleLauncher launcher,
        BrowserFarmSessionManager farmSessions)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var server = await ResolveServerForUserAsync(id, user, context, store);
        if (server is null || !server.IsEnabled || !CanAccessServer(user, server))
        {
            return Results.NotFound(new { error = HtmlViews.Translate(context, "This server is not shared with you.") });
        }

        // Everything below starts a Guacamole session. An installation without Guacamole gets here only for
        // what Matgate's own engine cannot open (yet).
        if (!GuacamoleLauncher.Available)
        {
            var german = HtmlViews.Language(context) == "de";
            var reason = ServerEndpoint.IsWebsiteProtocol(server.Protocol)
                ? (german ? "Websites in einem entfernten Browser brauchen Guacamole, das hier nicht eingerichtet ist." : "Websites in a remote browser need Guacamole, which is not set up here.")
                : (german ? "Für diese Verbindung steht hier weder Matgates eigene Engine noch Guacamole zur Verfügung." : "Neither Matgate's own engine nor Guacamole is available here for this connection.");
            return Results.BadRequest(new { error = reason });
        }

        // "via Chromium/Firefox VNC" website: open the page in a browser-farm slot and hand the client
        // a VNC guac session pointed at it (instead of the native reverse-proxy tab).
        if (ServerEndpoint.IsWebsiteProtocol(server.Protocol) && server.WebsiteRenderMode != WebsiteRenderMode.Native)
        {
            if (!farmSessions.IsConfigured)
            {
                return Results.BadRequest(new { error = HtmlViews.Translate(context, "The browser service is not available.") });
            }

            // The client sends its viewport (?w=&h=) so the farm browser renders at the session's real
            // size (RDP-style auto-resolution). Bad/oversized values are clamped/ignored by the farm.
            _ = int.TryParse(context.Request.Query["w"].ToString(), out var farmWidth);
            _ = int.TryParse(context.Request.Query["h"].ToString(), out var farmHeight);
            _ = double.TryParse(context.Request.Query["scale"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var farmScale);
            var session = await farmSessions.OpenAsync(user, server, farmWidth, farmHeight, farmScale, context.RequestAborted);
            if (session is null)
            {
                return Results.BadRequest(new { error = HtmlViews.Translate(context, "No free browser session is available right now.") });
            }

            var vncEndpoint = farmSessions.BuildVncEndpoint(session, server);
            // A farm browser is a throwaway container, not one of the user's machines - it never gets
            // the persistent file areas.
            var vncLaunch = await launcher.CreateLaunchAsync(user, vncEndpoint, ephemeralServer: true, context.RequestAborted);
            if (!vncLaunch.Success || string.IsNullOrWhiteSpace(vncLaunch.Url))
            {
                await farmSessions.CloseAsync(session.Id, "launch failed", context.RequestAborted);
                return Results.BadRequest(new { error = vncLaunch.Error ?? HtmlViews.Translate(context, "The connection could not be started.") });
            }

            await RecordRecentConnectionAsync(store, user.Id, id, context.RequestAborted);
            return Results.Json(new
            {
                server = new
                {
                    id = server.Id,
                    name = server.Name,
                    protocol = "VNC",
                    target = string.IsNullOrWhiteSpace(server.WebsiteUrl) ? server.Host : server.WebsiteUrl,
                },
                encryptedData = vncLaunch.EncryptedData,
                connectionName = vncLaunch.ConnectionName,
                browserSessionId = session.Id,
            });
        }

        await configWriter.SynchronizeAsync(context.RequestAborted);

        // Quick-connect endpoints exist only in memory and point at a host the user typed in, so they
        // get no persistent file areas - only the session's own scratch folder.
        var ephemeralServer = await store.FindServerByIdAsync(id, context.RequestAborted) is null;
        var launch = await launcher.CreateLaunchAsync(user, server, ephemeralServer, context.RequestAborted);
        if (!launch.Success || string.IsNullOrWhiteSpace(launch.Url))
        {
            return Results.BadRequest(new { error = launch.Error ?? HtmlViews.Translate(context, "The connection could not be started.") });
        }

        await RecordRecentConnectionAsync(store, user.Id, id, context.RequestAborted);

        return Results.Json(new
        {
            server = new
            {
                id = server.Id,
                name = server.Name,
                protocol = server.Protocol.ToString().ToUpperInvariant(),
                target = ServerEndpoint.IsWebsiteProtocol(server.Protocol)
                    ? (string.IsNullOrWhiteSpace(server.WebsiteUrl) ? server.Host : server.WebsiteUrl)
                    : $"{server.Host}:{server.Port}"
            },
            encryptedData = launch.EncryptedData,
            connectionName = launch.ConnectionName,
            // The client reports this back while the tab is open, so the file areas prepared for this
            // session are not swept away underneath it.
            sessionId = launch.SessionId
        });
    }

    // Client heartbeat while a session tab is open, and its counterpart when the tab goes away. Both
    // are owner-scoped: without them Matgate never learns that a session ended, because the tunnel
    // runs between the browser and Guacamole and never touches the gateway.
    private static async Task<IResult> SessionKeepaliveAsync(
        string id, HttpContext context, JsonDataStore store, FileShareService fileShares)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        fileShares.Keepalive(id, user.Id);
        return Results.Ok();
    }

    private static async Task<IResult> SessionCloseAsync(
        string id, HttpContext context, JsonDataStore store, FileShareService fileShares)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        fileShares.Close(id, user.Id);
        return Results.Ok();
    }

    // Client heartbeat while a farm-website tab is open (fetch). Owner-scoped; releases nothing.
    private static async Task<IResult> BrowserSessionKeepaliveAsync(
        Guid id, HttpContext context, JsonDataStore store, BrowserFarmSessionManager farmSessions)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (farmSessions.OwnerOf(id) == user.Id)
        {
            farmSessions.Keepalive(id);
        }

        return Results.Ok();
    }

    // Client sends this on tab close (sendBeacon, so no CSRF header) - only frees the caller's own slot.
    private static async Task<IResult> BrowserSessionCloseAsync(
        Guid id, HttpContext context, JsonDataStore store, BrowserFarmSessionManager farmSessions)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (farmSessions.OwnerOf(id) == user.Id)
        {
            await farmSessions.CloseAsync(id, "closed", context.RequestAborted);
        }

        return Results.Ok();
    }

    private static async Task<IResult> BrowserSessionAdminReleaseAsync(
        Guid id, HttpContext context, JsonDataStore store, HtmlViews views, BrowserFarmSessionManager farmSessions)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        await farmSessions.ForceReleaseAsync(id, context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=browser"));
    }

    private static async Task<IResult> BrowserSettingsAsync(
        HttpContext context, JsonDataStore store, HtmlViews views, BrowserFarmSessionManager farmSessions)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        var poolSize = int.TryParse(form["poolSize"].ToString(), out var parsed) ? parsed : 0;
        await farmSessions.UpdateSettingsAsync(poolSize, form["geometry"].ToString(), context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=browser"));
    }

    // Administration -> Browser farm: where the farm is (on/off, address, host for VNC, token). Applies at once.
    private static async Task<IResult> BrowserConnectionAsync(
        HttpContext context, JsonDataStore store, HtmlViews views, BrowserFarmSessionManager farmSessions)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        var address = form["baseUrl"].ToString().Trim();
        // Switched on without a usable address would only fail at the next website: switched off instead.
        var enabled = IsChecked(form, "enabled")
            && Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        await farmSessions.UpdateConnectionAsync(enabled, address, form["vncHost"].ToString(), form["token"].ToString(), IsChecked(form, "clearToken"), context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=browser"));
    }

    // "Check the connection": asks the farm at the address in the form (not saved yet) for its status.
    private static async Task<IResult> BrowserTestAsync(
        HttpContext context, JsonDataStore store, BrowserFarmSessionManager farmSessions)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return Results.BadRequest();
        }

        var de = currentUser.PreferredLanguage == "de";
        var (status, error) = await farmSessions.TryStatusAsync(form["baseUrl"].ToString(), form["token"].ToString(), context.RequestAborted);
        if (status is null)
        {
            var message = error switch
            {
                "address" => de ? "Das ist keine Adresse (http:// oder https://)." : "That is no address (http:// or https://).",
                "timeout" => de ? "Keine Antwort - läuft die Farm, und erreicht Matgate sie unter dieser Adresse?" : "No answer - is the farm running, and does Matgate reach it at this address?",
                "HTTP 401" or "HTTP 403" => de ? "Die Farm lehnt ab: das Token stimmt nicht." : "The farm refuses: the token is wrong.",
                _ => (de ? "Nicht erreichbar: " : "Not reachable: ") + error,
            };
            return Results.Json(new { ok = false, message });
        }

        return Results.Json(new
        {
            ok = true,
            message = de
                ? $"Verbunden - {status.PoolSize} Plätze, {status.Busy} belegt, Auflösung {status.Geometry}."
                : $"Connected - {status.PoolSize} slots, {status.Busy} in use, resolution {status.Geometry}.",
        });
    }

    // Pre-fills the target folder when sending files into a live SSH session. The session's own SFTP
    // is rooted at "/", so the client needs an absolute path - and the home directory is the only
    // place it can reasonably guess. Best effort: if it cannot be determined, the caller falls back
    // to asking the user.
    private static async Task<IResult> SftpHomeDirectoryAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var server = await ResolveServerForUserAsync(id, user, context, store);
        if (server is null || !server.IsEnabled || !CanAccessServer(user, server))
        {
            return Results.NotFound(new { error = HtmlViews.Translate(context, "This server is not shared with you.") });
        }

        if (server.Protocol != ServerProtocol.Ssh)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        try
        {
            var home = await files.GetSftpHomeDirectoryAsync(server, context.RequestAborted);
            return Results.Ok(new { path = home });
        }
        catch (Exception)
        {
            // Nothing to report to the user here - they simply get an empty field to fill in.
            return Results.Ok(new { path = "" });
        }
    }

    private static async Task<IResult> ListFilesAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        try
        {
            return Results.Json(await files.ListAsync(access.Server!, path, context.RequestAborted));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or ExtractionException or NotSupportedException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> FileViewerAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files,
        HtmlViews views)
    {
        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var user = await CurrentUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var embedded = IsTruthyQuery(context.Request.Query["embedded"]) || IsTruthyQuery(context.Request.Query["dialog"]);
        try
        {
            var fileInfo = await files.GetFileInfoAsync(access.Server!, path, context.RequestAborted);
            fileInfo = fileInfo with
            {
                ContentType = await ResolveViewContentTypeAsync(access.Server!, files, path, fileInfo, context.RequestAborted),
            };
            return Results.Content(
                views.FileViewer(context, user, access.Server!, fileInfo, path ?? "/", embedded),
                "text/html");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            if (embedded)
            {
                return Results.Content(
                    views.FileViewerError(
                        context,
                        access.Server!,
                        path ?? "/",
                        HtmlViews.Translate(context, "File access failed"),
                        ex.Message),
                    "text/html");
            }

            return Results.Content(views.Message(
                context,
                user,
                HtmlViews.Translate(context, "File access failed"),
                ex.Message), "text/html");
        }
    }

    private static async Task<IResult> DownloadFileAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        try
        {
            var download = await files.DownloadAsync(access.Server!, path, context.RequestAborted);
            return Results.File(download.Content, download.ContentType, download.FileName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    // An unknown extension does not mean unknown content: .yml, .sh, .conf, .env and a dozen others
    // are plain text, and a preview that says "no preview available" for a text file is simply
    // wrong. So where the extension says nothing, the first kilobytes decide - no NUL byte and
    // valid UTF-8 means text. Only asked when the extension gave up, so a known type costs nothing.
    private const string UnknownContentType = "application/octet-stream";

    private static async Task<string> ResolveViewContentTypeAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string? path,
        FileGatewayFileInfo fileInfo,
        CancellationToken cancellationToken)
    {
        if (fileInfo.Length <= 0
            || !fileInfo.ContentType.StartsWith(UnknownContentType, StringComparison.OrdinalIgnoreCase))
        {
            return fileInfo.ContentType;
        }

        try
        {
            using var head = new MemoryStream();
            await files.CopyRangeAsync(server, path, head, 0, Math.Min(fileInfo.Length, 4096), cancellationToken);
            return LooksLikeText(head.ToArray()) ? "text/plain; charset=utf-8" : fileInfo.ContentType;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return fileInfo.ContentType;
        }
    }

    private static bool LooksLikeText(byte[] head)
    {
        if (head.Length == 0 || Array.IndexOf(head, (byte)0) >= 0)
        {
            return false;
        }

        // The sample ends wherever the kilobyte ended, possibly inside a multi-byte character. That
        // tail is cut off rather than counted as garbage - otherwise every second UTF-8 file would
        // be declared binary by an accident of where the sample stopped.
        var length = head.Length;
        while (length > 0 && (head[length - 1] & 0b1100_0000) == 0b1000_0000)
        {
            length--;
        }

        if (length > 0 && (head[length - 1] & 0b1000_0000) != 0)
        {
            length--;
        }

        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(head, 0, length);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static async Task<IResult> ViewFileAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        try
        {
            var fileInfo = await files.GetFileInfoAsync(access.Server!, path, context.RequestAborted);
            fileInfo = fileInfo with
            {
                ContentType = await ResolveViewContentTypeAsync(access.Server!, files, path, fileInfo, context.RequestAborted),
            };
            var range = ResolveByteRange(context.Request.Headers.Range.ToString(), fileInfo.Length);
            if (!range.IsSatisfiable)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers["Accept-Ranges"] = "bytes";
                context.Response.Headers["Content-Range"] = $"bytes */{fileInfo.Length}";
                return Results.Empty;
            }

            if (NeedsViewerSandbox(fileInfo.ContentType))
            {
                context.Response.Headers["Content-Security-Policy"] = "sandbox";
            }

            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Accept-Ranges"] = "bytes";
            context.Response.Headers["Content-Disposition"] = InlineContentDisposition(fileInfo.FileName);
            context.Response.ContentType = fileInfo.ContentType;
            context.Response.ContentLength = range.Length;
            context.Response.StatusCode = range.IsPartial
                ? StatusCodes.Status206PartialContent
                : StatusCodes.Status200OK;

            if (range.IsPartial)
            {
                context.Response.Headers["Content-Range"] = $"bytes {range.Start}-{range.End}/{fileInfo.Length}";
            }

            await files.CopyRangeAsync(
                access.Server!,
                path,
                context.Response.Body,
                range.Start,
                range.Length,
                context.RequestAborted);

            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (context.Response.HasStarted && ex is InvalidOperationException or IOException or InvalidDataException)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> CreateZipAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var request = await context.Request.ReadFromJsonAsync<FileZipCreateRequest>(cancellationToken: context.RequestAborted);
        var paths = CleanPathList(request?.Paths);
        if (paths.Count == 0)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "No file selected.") });
        }

        if (request is null || string.IsNullOrWhiteSpace(request.DestinationPath) || string.IsNullOrWhiteSpace(request.ArchiveName))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var destinationPath = NormalizeVirtualPathForEndpoint(request.DestinationPath);
        var archiveName = NormalizeZipArchiveFileName(request.ArchiveName);
        var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");

        try
        {
            await using (var tempWrite = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using (var archive = new ZipArchive(tempWrite, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var selectedPath in paths)
                    {
                        await AddPathToZipAsync(access.Server!, files, archive, selectedPath, FileNameFromVirtualPath(selectedPath), context.RequestAborted);
                    }
                }

                await tempWrite.FlushAsync(context.RequestAborted);
            }

            await using var tempRead = new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            await files.UploadAsync(access.Server!, destinationPath, tempRead, archiveName, context.RequestAborted);
            return Results.Ok(new { ok = true, fileName = archiveName });
        }
        catch (OperationCanceledException)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (context.Response.HasStarted && ex is InvalidOperationException or IOException or InvalidDataException)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<IResult> UploadFileAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is not null && !bodySizeFeature.IsReadOnly)
        {
            bodySizeFeature.MaxRequestBodySize = null;
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (BadHttpRequestException ex) when (ex.Message.Contains("Request body too large", StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "The uploaded file is too large.") });
        }
        var uploadedFiles = form.Files.GetFiles("file");
        if (uploadedFiles.Count == 0 || uploadedFiles.All(file => file.Length == 0))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "No file selected.") });
        }

        try
        {
            var unzip = IsTruthy(form["unzip"].ToString());
            foreach (var file in uploadedFiles.Where(file => file.Length > 0))
            {
                await using var stream = file.OpenReadStream();
                if (unzip && FileArchiveFormats.IsArchiveFileName(file.FileName))
                {
                    await ExtractArchiveUploadAsync(
                        access.Server!,
                        files,
                        form["path"].ToString(),
                        stream,
                        context.RequestAborted);
                    continue;
                }

                await files.UploadAsync(
                    access.Server!,
                    form["path"].ToString(),
                    stream,
                    file.FileName,
                    context.RequestAborted);
            }

            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> CreateFileAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var request = await context.Request.ReadFromJsonAsync<FileCreateRequest>(cancellationToken: context.RequestAborted);
        if (request is null || string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "File name is missing.") });
        }

        try
        {
            await files.CreateFileAsync(
                access.Server!,
                request.Path,
                request.Name,
                context.RequestAborted);
            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> ExtractArchiveAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var request = await context.Request.ReadFromJsonAsync<FileArchiveExtractRequest>(cancellationToken: context.RequestAborted);
        if (request is null || string.IsNullOrWhiteSpace(request.Path))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        if (!FileArchiveFormats.IsArchiveFileName(request.Path))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "This file is not a supported archive.") });
        }

        try
        {
            await ExtractArchiveFromServerAsync(
                access.Server!,
                files,
                request.Path,
                string.IsNullOrWhiteSpace(request.DestinationPath)
                    ? ParentVirtualPathForEndpoint(request.Path)
                    : request.DestinationPath,
                context.RequestAborted);

            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or ExtractionException or NotSupportedException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> CreateDirectoryAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var request = await context.Request.ReadFromJsonAsync<FileDirectoryRequest>(cancellationToken: context.RequestAborted);
        if (request is null || string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Folder name is missing.") });
        }

        try
        {
            await files.CreateDirectoryAsync(
                access.Server!,
                request.Path,
                request.Name,
                context.RequestAborted);
            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> CopyFilesAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var request = await context.Request.ReadFromJsonAsync<FileBatchTransferRequest>(cancellationToken: context.RequestAborted);
        var paths = CleanPathList(request?.Paths);
        if (paths.Count == 0 || string.IsNullOrWhiteSpace(request?.DestinationPath))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        try
        {
            foreach (var selectedPath in paths)
            {
                await CopyPathAsync(
                    access.Server!,
                    files,
                    selectedPath,
                    CombineVirtualPathForEndpoint(request.DestinationPath, FileNameFromVirtualPath(selectedPath)),
                    context.RequestAborted);
            }

            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    // Copying from one place to another - two connections, one operation. This used to be possible
    // only as a detour through a live session's send dialog: the browser downloaded every file and
    // uploaded it again. Here the stream stays on the gateway, and both sides go through the same
    // access check - otherwise you could copy out of a place that is not yours.
    private static async Task<IResult> CopyFilesToServerAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var source = await RequireFileServerAsync(id, context, store);
        if (source.Result is not null)
        {
            return source.Result;
        }

        var request = await context.Request.ReadFromJsonAsync<FileCopyToRequest>(cancellationToken: context.RequestAborted);
        var paths = CleanPathList(request?.Paths);
        if (paths.Count == 0 || request?.TargetServerId is null)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var target = await RequireFileServerAsync(request.TargetServerId.Value, context, store);
        if (target.Result is not null)
        {
            return target.Result;
        }

        // The destination has to be writable; the source is only read.
        var readOnly = ReadOnlyGuard(context, target);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var copied = 0;
        var failed = new List<string>();

        // Folders go along with everything in them; a name the destination has already gets " (2)", as
        // Explorer does. What is in the source folder is learnt from listing it - the browser only says the
        // paths. The same place into itself would never end, so that is refused.
        var targetFolder = string.IsNullOrWhiteSpace(request.TargetPath) ? "/" : request.TargetPath!;
        var sameServer = source.Server!.Id == target.Server!.Id;
        var sourceListings = new Dictionary<string, IReadOnlyList<FileGatewayEntry>>(StringComparer.Ordinal);
        var budget = 20000;
        async Task<IReadOnlyList<FileGatewayEntry>> ListedAsync(ServerEndpoint server, string folder)
        {
            var key = server.Id + ":" + folder;
            if (!sourceListings.TryGetValue(key, out var entries))
            {
                entries = (await files.ListAsync(server, folder, context.RequestAborted)).Entries;
                sourceListings[key] = entries;
            }

            return entries;
        }

        string Parent(string path)
        {
            var clean = path.TrimEnd('/');
            var cut = clean.LastIndexOf('/');
            return cut <= 0 ? "/" : clean[..cut];
        }

        string Join(string folder, string name) => folder.TrimEnd('/') + "/" + name;

        async Task<string> FreeNameAsync(string folder, string name)
        {
            var taken = (await files.ListAsync(target.Server!, folder, context.RequestAborted)).Entries
                .Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!taken.Contains(name))
            {
                return name;
            }

            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            for (var n = 2; ; n++)
            {
                var candidate = $"{stem} ({n}){extension}";
                if (!taken.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        async Task CopyAsync(FileGatewayEntry entry, string intoFolder, int depth)
        {
            if (--budget < 0 || depth > 32)
            {
                throw new InvalidOperationException(HtmlViews.Language(context) == "de" ? "Zu viele Dateien auf einmal." : "Too many files at once.");
            }

            var name = await FreeNameAsync(intoFolder, entry.Name);
            if (entry.IsDirectory)
            {
                await files.CreateDirectoryAsync(target.Server!, intoFolder, name, context.RequestAborted);
                var inside = (await files.ListAsync(source.Server!, entry.Path, context.RequestAborted)).Entries;
                foreach (var child in inside)
                {
                    await CopyAsync(child, Join(intoFolder, name), depth + 1);
                }

                return;
            }

            var download = await files.DownloadAsync(source.Server!, entry.Path, context.RequestAborted);
            await using (download.Content)
            {
                await files.UploadAsync(target.Server!, intoFolder, download.Content, name, context.RequestAborted);
            }

            copied++;
        }

        foreach (var selectedPath in paths)
        {
            try
            {
                var entry = (await ListedAsync(source.Server!, Parent(selectedPath))).FirstOrDefault(candidate =>
                    string.Equals(candidate.Path.TrimEnd('/'), selectedPath.TrimEnd('/'), StringComparison.Ordinal));
                entry ??= new FileGatewayEntry(FileNameFromVirtualPath(selectedPath), selectedPath, false, null, null);
                if (entry.IsDirectory && sameServer
                    && (targetFolder.TrimEnd('/') + "/").StartsWith(selectedPath.TrimEnd('/') + "/", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(HtmlViews.Language(context) == "de" ? "Ein Ordner kann nicht in sich selbst kopiert werden." : "A folder cannot be copied into itself.");
                }

                await CopyAsync(entry, targetFolder, 0);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // One file that fails must not hold up the others - but it is reported.
                failed.Add($"{FileNameFromVirtualPath(selectedPath)}: {ex.Message}");
            }
        }

        return Results.Ok(new { ok = failed.Count == 0, copied, failed });
    }

    private static async Task<IResult> MoveFilesAsync(

        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var request = await context.Request.ReadFromJsonAsync<FileBatchTransferRequest>(cancellationToken: context.RequestAborted);
        var paths = CleanPathList(request?.Paths);
        if (paths.Count == 0 || string.IsNullOrWhiteSpace(request?.DestinationPath))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        try
        {
            foreach (var selectedPath in paths)
            {
                var destinationPath = CombineVirtualPathForEndpoint(request.DestinationPath, FileNameFromVirtualPath(selectedPath));
                if (string.Equals(NormalizeVirtualPathForEndpoint(selectedPath), destinationPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (destinationPath.StartsWith(NormalizeVirtualPathForEndpoint(selectedPath) + "/", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Ein Ordner kann nicht in sich selbst verschoben werden.");
                }

                await CopyPathAsync(
                    access.Server!,
                    files,
                    selectedPath,
                    destinationPath,
                    context.RequestAborted);
                await files.DeleteAsync(access.Server!, selectedPath, context.RequestAborted);
            }

            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    // Renaming is a move inside the same folder. It goes the same way every move goes - copy, then
    // delete the original - so it works for every protocol behind the file manager without each of
    // them having to learn a new verb.
    private static async Task<IResult> RenameFileAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var request = await context.Request.ReadFromJsonAsync<FileRenameRequest>(cancellationToken: context.RequestAborted);
        var path = NormalizeVirtualPathForEndpoint(request?.Path);
        var name = (request?.Name ?? "").Trim();
        if (path == "/" || string.IsNullOrWhiteSpace(name))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        // A name is a name, not a path: a slash in it would move the entry somewhere else, and ".."
        // would move it out of the folder entirely.
        if (name.Contains('/') || name.Contains('\\') || name == "." || name == "..")
        {
            return Results.BadRequest(new
            {
                error = HtmlViews.Translate(context, "A name cannot contain a path."),
            });
        }

        var destinationPath = CombineVirtualPathForEndpoint(ParentVirtualPathForEndpoint(path), name);
        if (string.Equals(path, destinationPath, StringComparison.Ordinal))
        {
            return Results.Ok(new { ok = true });
        }

        try
        {
            await CopyPathAsync(access.Server!, files, path, destinationPath, context.RequestAborted);
            await files.DeleteAsync(access.Server!, path, context.RequestAborted);
            return Results.Ok(new { ok = true, name });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    // Downloading several entries at once: the archive is built on the gateway and streamed
    // straight to the browser. Nothing is left behind in the folder - that is the difference to
    // packing, which is a separate wish.
    private static async Task<IResult> DownloadSelectionAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var paths = CleanPathList(context.Request.Query["path"].ToArray());
        if (paths.Count == 0)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "No file selected.") });
        }

        var archiveName = NormalizeZipArchiveFileName(context.Request.Query["name"].ToString());
        var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
        try
        {
            await using (var tempWrite = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using (var archive = new ZipArchive(tempWrite, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var selectedPath in paths)
                    {
                        await AddPathToZipAsync(
                            access.Server!,
                            files,
                            archive,
                            selectedPath,
                            FileNameFromVirtualPath(selectedPath),
                            context.RequestAborted);
                    }
                }

                await tempWrite.FlushAsync(context.RequestAborted);
            }

            // DeleteOnClose: the archive lives exactly as long as the response that carries it.
            var stream = new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            return Results.File(stream, "application/zip", archiveName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException)
        {
            TryDeleteTempFile(tempPath);
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // A temp file that cannot be removed is the operating system's business, not the
            // caller's - the request itself already failed and said so.
        }
    }

    private static async Task<IResult> DeleteFilesAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        var request = await context.Request.ReadFromJsonAsync<FileBatchRequest>(cancellationToken: context.RequestAborted);
        var paths = CleanPathList(request?.Paths);
        if (paths.Count == 0)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "No file selected.") });
        }

        try
        {
            foreach (var selectedPath in paths)
            {
                await files.DeleteAsync(access.Server!, selectedPath, context.RequestAborted);
            }

            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> DeleteFileAsync(
        Guid id,
        string? path,
        HttpContext context,
        JsonDataStore store,
        IFileGatewayService files)
    {
        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var access = await RequireFileServerAsync(id, context, store);
        if (access.Result is not null)
        {
            return access.Result;
        }

        var readOnly = ReadOnlyGuard(context, access);
        if (readOnly is not null)
        {
            return readOnly;
        }

        try
        {
            await files.DeleteAsync(access.Server!, path, context.RequestAborted);
            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> UsersAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireAdminAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        return Results.Content(views.Users(context, user, await store.GetUsersAsync(context.RequestAborted)), "text/html");
    }

    private static async Task<IResult> NewUserAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireAdminAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        return Results.Content(views.UserCreate(context, user), "text/html");
    }

    private static async Task<IResult> CreateUserAsync(
        HttpContext context,
        JsonDataStore store,
        PasswordHasher hasher,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        var userName = PasswordHasher.NormalizeUserName(form["username"].ToString());
        var password = form["password"].ToString();
        var email = form["email"].ToString().Trim();
        if (!PasswordHasher.IsValidUserName(userName) || password.Length < 10)
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Invalid data"),
                HtmlViews.Translate(context, "Username or password is invalid.")), "text/html");
        }

        if (email.Length > 0 && !IsValidEmail(email))
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Invalid data"),
                HtmlViews.Translate(context, "Please enter a valid email address.")), "text/html");
        }

        // Read before writing: creating runs under the lock of the user list, and the
        // defaults live in a file of their own behind that same lock.
        var defaults = await store.GetDefaultsAsync(context.RequestAborted);
        var exists = false;
        var emailTaken = false;
        var createdId = Guid.NewGuid();
        await store.UpdateUsersAsync(users =>
        {
            exists = users.Any(user => string.Equals(user.UserName, userName, StringComparison.OrdinalIgnoreCase));
            emailTaken = email.Length > 0 && users.Any(user =>
                !string.IsNullOrWhiteSpace(user.Email)
                && string.Equals(user.Email.Trim(), email, StringComparison.OrdinalIgnoreCase));
            if (exists || emailTaken)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            users.Add(new MatgateUser
            {
                Id = createdId,
                UserName = userName,
                Email = email,
                DisplayName = Clean(form["displayName"].ToString(), userName),
                PasswordHash = hasher.Hash(password),
                GuacamolePassword = hasher.GenerateSecret(),
                IsAdmin = IsChecked(form, "isAdmin"),
                CanManageServers = IsChecked(form, "canManageServers") || IsChecked(form, "isAdmin"),
                CanCreateServers = IsChecked(form, "canCreateServers") || IsChecked(form, "isAdmin"),
                CanQuickConnect = IsChecked(form, "canQuickConnect") || IsChecked(form, "isAdmin"),
                CanSeeAllDesk = IsChecked(form, "canSeeAllDesk") || IsChecked(form, "isAdmin"),
                // Not implied by isAdmin: the areas are handed out by linking them into a session, so
                // an admin who wants them has to be given them like anyone else.
                FileShare = new FileSharePermissions
                {
                    Global = IsChecked(form, "fileShareGlobal"),
                    Connection = IsChecked(form, "fileShareConnection"),
                    Personal = IsChecked(form, "fileSharePersonal"),
                },
                PreferredLanguage = NormalizeLanguage(form["preferredLanguage"].ToString()),
                PreferredTheme = NormalizeTheme(form["preferredTheme"].ToString()),
                // The home page the way an administrator stored it as the default. With nothing stored, the
                // lists stay empty and the built-in order applies.
                HomeSections = [.. defaults.HomeSections],
                HiddenHomeSections = [.. defaults.HiddenHomeSections],
                RememberLoginByDefault = true,
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now
            });
        }, context.RequestAborted);

        if (exists)
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "User already exists"),
                HtmlViews.Translate(context, "This username is already taken.")), "text/html");
        }

        if (emailTaken)
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Invalid data"),
                HtmlViews.Translate(context, "This email address is already in use.")), "text/html");
        }

        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, HtmlViews.AdminUsersUrl(createdId)));
    }

    private static async Task<IResult> UserDetailAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var editedUser = await store.FindUserByIdAsync(id, context.RequestAborted);
        if (editedUser is null)
        {
            return Results.NotFound();
        }

        return Results.Content(
            views.UserDetail(
                context,
                currentUser,
                editedUser,
                (await store.GetServersAsync(context.RequestAborted)).Where(server => server.OwnerUserId is null).ToList(),
                await store.GetGroupsAsync(context.RequestAborted),
                await store.GetGrantsAsync(context.RequestAborted)),
            "text/html");
    }

    private static async Task<IResult> UpdateUserAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        var email = form["email"].ToString().Trim();
        if (email.Length > 0 && !IsValidEmail(email))
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Invalid data"),
                HtmlViews.Translate(context, "Please enter a valid email address.")), "text/html");
        }

        var removingLastAdmin = false;
        var emailTaken = false;
        MatgateUser? updatedSelfUser = null;
        await store.UpdateUsersAsync(users =>
        {
            var user = users.FirstOrDefault(candidate => candidate.Id == id);
            if (user is null)
            {
                return;
            }

            var nextIsAdmin = IsChecked(form, "isAdmin");
            removingLastAdmin = user.IsAdmin
                && !nextIsAdmin
                && users.Count(candidate => candidate.IsAdmin && candidate.IsEnabled) <= 1;

            emailTaken = email.Length > 0 && users.Any(candidate =>
                candidate.Id != id
                && !string.IsNullOrWhiteSpace(candidate.Email)
                && string.Equals(candidate.Email.Trim(), email, StringComparison.OrdinalIgnoreCase));

            if (removingLastAdmin || emailTaken)
            {
                return;
            }

            user.Email = email;
            user.DisplayName = Clean(form["displayName"].ToString(), user.UserName);
            user.IsEnabled = IsChecked(form, "isEnabled");
            user.IsAdmin = nextIsAdmin;
            user.CanManageServers = IsChecked(form, "canManageServers") || user.IsAdmin;
            user.CanCreateServers = IsChecked(form, "canCreateServers") || user.IsAdmin;
            user.CanQuickConnect = IsChecked(form, "canQuickConnect") || user.IsAdmin;
            user.CanSeeAllDesk = IsChecked(form, "canSeeAllDesk") || user.IsAdmin;
            user.FileShare ??= new FileSharePermissions();
            user.FileShare.Global = IsChecked(form, "fileShareGlobal");
            user.FileShare.Connection = IsChecked(form, "fileShareConnection");
            user.FileShare.Personal = IsChecked(form, "fileSharePersonal");
            user.PreferredLanguage = NormalizeLanguage(form["preferredLanguage"].ToString());
            user.PreferredTheme = NormalizeTheme(form["preferredTheme"].ToString());
            user.RememberLoginByDefault = true;
            user.UpdatedAt = DateTimeOffset.UtcNow;
            if (user.Id == currentUser.Id)
            {
                updatedSelfUser = user;
            }
        }, context.RequestAborted);

        if (removingLastAdmin)
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Not saved"),
                HtmlViews.Translate(context, "The last active administrator cannot be removed.")), "text/html");
        }

        if (emailTaken)
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Not saved"),
                HtmlViews.Translate(context, "This email address is already in use.")), "text/html");
        }

        if (updatedSelfUser is not null)
        {
            var csrf = context.User.FindFirstValue("csrf") ?? "";
            if (!string.IsNullOrWhiteSpace(csrf))
            {
                await ReissueCookieAsync(context, updatedSelfUser, csrf, updatedSelfUser.PreferredLanguage, updatedSelfUser.PreferredTheme, updatedSelfUser.RememberLoginByDefault);
            }

            AppendRememberLoginCookie(context, true);
            context.Response.Cookies.Append(
                HtmlViews.ThemeCookie,
                NormalizeTheme(updatedSelfUser.PreferredTheme),
                new CookieOptions
                {
                    Expires = DateTimeOffset.UtcNow.AddYears(1),
                    HttpOnly = false,
                    SameSite = SameSiteMode.Lax,
                    Secure = context.Request.IsHttps
                });
        }

        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, $"/admin/users/{id}"));
    }

    private static async Task<IResult> AccountAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var servers = (await store.GetServersAsync(context.RequestAborted))
            .Where(server => server.IsEnabled && CanAccessServer(user, server))
            .ToList();
        return Results.Content(views.Account(context, user, servers), "text/html");
    }

    private static async Task<IResult> AboutAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        return Results.Content(views.About(context, user), "text/html");
    }

    private static async Task<IResult> ToolsAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        // Diagnostics page is admin-only (its actions are an internal scanner / server-side fetcher).
        var user = await RequireAdminAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        return Results.Content(views.Tools(context, user), "text/html");
    }

    private static async Task ToolsPingAsync(
        HttpContext context,
        JsonDataStore store,
        NetworkToolsService tools)
    {
        var user = await RequireAdminAsync(context, store);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unauthorized", context.RequestAborted);
            return;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid request", context.RequestAborted);
            return;
        }

        await tools.PingAsync(
            context,
            form["host"].ToString(),
            ParseInt(form, "count", 4),
            ParseInt(form, "timeoutMs", 1000),
            ParseInt(form, "intervalMs", 1000),
            context.RequestAborted);
    }

    private static async Task ToolsLookupAsync(
        HttpContext context,
        JsonDataStore store,
        NetworkToolsService tools)
    {
        // Network diagnostics are a host/port scanner + server-side fetcher (SSRF surface); admin-only.
        var user = await RequireAdminAsync(context, store);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unauthorized", context.RequestAborted);
            return;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid request", context.RequestAborted);
            return;
        }

        await tools.LookupAsync(context, form["host"].ToString(), context.RequestAborted);
    }

    private static async Task ToolsPortCheckAsync(
        HttpContext context,
        JsonDataStore store,
        NetworkToolsService tools)
    {
        var user = await RequireAdminAsync(context, store);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unauthorized", context.RequestAborted);
            return;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid request", context.RequestAborted);
            return;
        }

        await tools.PortCheckAsync(
            context,
            form["host"].ToString(),
            form["ports"].ToString(),
            ParseInt(form, "timeoutMs", 1000),
            context.RequestAborted);
    }

    private static async Task ToolsDownloadAsync(
        HttpContext context,
        JsonDataStore store,
        NetworkToolsService tools)
    {
        var user = await RequireAdminAsync(context, store);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unauthorized", context.RequestAborted);
            return;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid request", context.RequestAborted);
            return;
        }

        await tools.DownloadAsync(context, form["url"].ToString(), context.RequestAborted);
    }

    private static async Task<IResult> UpdateAccountAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        // The settings section the form belongs to: after saving, the page opens there again and says it was
        // saved. Profile and appearance both post here.
        var returnTab = string.Equals(form["returnTab"].ToString().Trim(), "appearance", StringComparison.OrdinalIgnoreCase)
            ? "appearance"
            : "profile";
        // A choice that applies at once (the theme in the account menu) is posted by fetch with this header. It
        // wants no page back, only to know that it was saved: 204 means saved, anything else means not.
        var inline = string.Equals(context.Request.Headers["X-Matgate-Inline"].ToString().Trim(), "1", StringComparison.Ordinal);

        var accountEmail = form["email"].ToString().Trim();
        if (form.ContainsKey("email") && accountEmail.Length > 0 && !IsValidEmail(accountEmail))
        {
            // Back into the profile, where the field says what is wrong - not onto a page of its own.
            return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=profile&email=invalid"));
        }

        var accountEmailTaken = false;
        MatgateUser? updatedUser = null;
        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (current is null)
            {
                return;
            }

            accountEmailTaken = accountEmail.Length > 0 && users.Any(candidate =>
                candidate.Id != current.Id
                && !string.IsNullOrWhiteSpace(candidate.Email)
                && string.Equals(candidate.Email.Trim(), accountEmail, StringComparison.OrdinalIgnoreCase));
            if (accountEmailTaken)
            {
                return;
            }

            // Several forms post to this address - profile and appearance. Each sends only its own fields,
            // and writing all fields means saving one wipes the other's settings: that is exactly how the
            // theme jumped back. So only what was actually sent gets written.
            if (form.ContainsKey("email"))
            {
                current.Email = accountEmail;
            }

            if (form.ContainsKey("displayName"))
            {
                current.DisplayName = Clean(form["displayName"].ToString(), current.DisplayName);
            }

            if (form.ContainsKey("preferredLanguage"))
            {
                current.PreferredLanguage = NormalizeLanguage(form["preferredLanguage"].ToString());
            }

            if (form.ContainsKey("preferredTheme"))
            {
                current.PreferredTheme = NormalizeTheme(form["preferredTheme"].ToString());
            }

            if (form.ContainsKey("preferredThemeName"))
            {
                // An unknown key falls back to the built-in palette when it is resolved, so cleaning it is
                // enough here.
                var palette = (form["preferredThemeName"].ToString() ?? "").Trim().ToLowerInvariant();
                current.PreferredThemeName = string.IsNullOrWhiteSpace(palette) ? ThemeService.DefaultKey : palette;
            }

            // The checkbox is only sent when it is ticked - whether the form came from the appearance tab
            // at all is therefore given away by the colour field.
            if (form.ContainsKey("accentColor"))
            {
                // Three colours following the same pattern: the checkbox says whether the user's own applies,
                // the field next to it says which. Unticked means empty, and empty means: the theme's.
                string Own(string field, string checkbox)
                {
                    var value = (form[field].ToString() ?? "").Trim();
                    return IsChecked(form, checkbox) && ThemeService.IsColour(value) ? value.ToLowerInvariant() : "";
                }

                current.AccentColor = Own("accentColor", "accentOwn");
                current.AccentColor2 = Own("accentColor2", "accent2Own");
                current.BackgroundColor = Own("backgroundColor", "backgroundOwn");
            }
            current.RememberLoginByDefault = true;
            current.UpdatedAt = DateTimeOffset.UtcNow;
            updatedUser = current;
        }, context.RequestAborted);

        if (accountEmailTaken)
        {
            return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=profile&email=taken"));
        }

        if (updatedUser is not null)
        {
            var csrf = context.User.FindFirstValue("csrf") ?? "";
            if (!string.IsNullOrWhiteSpace(csrf))
            {
                await ReissueCookieAsync(context, updatedUser, csrf, updatedUser.PreferredLanguage, updatedUser.PreferredTheme, updatedUser.RememberLoginByDefault);
            }

            AppendRememberLoginCookie(context, true);
            context.Response.Cookies.Append(
                HtmlViews.ThemeCookie,
                NormalizeTheme(updatedUser.PreferredTheme),
                new CookieOptions
                {
                    Expires = DateTimeOffset.UtcNow.AddYears(1),
                    HttpOnly = false,
                    SameSite = SameSiteMode.Lax,
                    Secure = context.Request.IsHttps
                });

            if (inline)
            {
                return Results.NoContent();
            }
        }

        return Results.Redirect(EmbedAwareRedirect(context, $"/account?tab={returnTab}&saved={returnTab}"));
    }

    // Which sections the home page shows and in what order. Both arrive as one list from the
    // drag-and-drop list; it is filtered against the known keys so an old or hand-made value cannot
    // smuggle anything foreign in.
    private static async Task<IResult> UpdateHomeLayoutAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        static List<string> ListField(IFormCollection f, string name) => f[name].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(HomeLayout.IsKnown)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (current is null)
            {
                return;
            }

            // Each list is written only when it was sent: a form that does not carry it (an old page, a
            // user without quick connect) leaves it as it is instead of resetting it.
            if (form.ContainsKey("homeSections"))
            {
                current.HomeSections = ListField(form, "homeSections");
                current.HiddenHomeSections = ListField(form, "hiddenHomeSections");
            }

            // The buttons in the action bar: selected and in the order they were dragged into. Whatever does
            // not pass as an id here drops out - which connections someone may see is decided by the usual
            // check when they are displayed anyway.
            if (form.ContainsKey("actionBarServers"))
            {
                var hiddenIds = form["hiddenActionBarServers"].ToString()
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                current.ActionBarServerIds =
                [
                    .. form["actionBarServers"].ToString()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(entry => !hiddenIds.Contains(entry))
                        .Select(entry => Guid.TryParse(entry, out var id) ? id : Guid.Empty)
                        .Where(id => id != Guid.Empty)
                        .Distinct(),
                ];
            }

            // The quick-connect chips belong to the start page now; the session form may still send them
            // from a page that was open before the move.
            if (form.ContainsKey("quickProtocols"))
            {
                ApplyQuickProtocols(form, current.Session);
            }

            current.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        // An administrator can make their arrangement the default at the same time. Existing users are
        // left untouched by that - otherwise the default would silently overwrite what someone has set
        // up for themselves.
        if (user.IsAdmin && IsChecked(form, "asDefault"))
        {
            await store.UpdateDefaultsAsync(defaults =>
            {
                defaults.HomeSections = ListField(form, "homeSections");
                defaults.HiddenHomeSections = ListField(form, "hiddenHomeSections");
            }, context.RequestAborted);
        }

        return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=home&saved=home"));
    }

    // The quick-connect chips: their order and the ones left out. Only chips the start page knows are kept,
    // each once - a stale or hand-made value cannot bring anything else in.
    private static void ApplyQuickProtocols(IFormCollection form, SessionPreferences session)
    {
        session.QuickProtocolOrder = form["quickProtocols"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(SessionPreferences.IsKnownQuickProtocol)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        session.HiddenQuickProtocols = form["hiddenQuickProtocols"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(SessionPreferences.IsKnownQuickProtocol)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    // Setting up: create a new secret, but switch nothing on yet. Only the first valid code proves
    // that the app actually got it - whoever stops here would otherwise lock themselves out.
    private static async Task<IResult> TotpStartAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (current is null || current.TotpEnabled)
            {
                // A second factor that is switched on is not replaced by a new secret in passing - that is what
                // switching it off is for.
                return;
            }

            current.TotpSecret = TotpService.NewSecret();
            current.TotpLastStep = 0;
            current.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=security"));
    }

    private static async Task<IResult> TotpConfirmAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var code = form["code"].ToString();
        IReadOnlyList<string> codes = [];
        var ok = false;

        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (current is null || current.TotpEnabled || string.IsNullOrWhiteSpace(current.TotpSecret))
            {
                return;
            }

            if (!TotpService.Verify(current.TotpSecret, code, current.TotpLastStep, out var step))
            {
                return;
            }

            codes = TotpService.NewRecoveryCodes();
            current.TotpEnabled = true;
            current.TotpConfirmedAt = DateTimeOffset.UtcNow;
            current.TotpLastStep = step;
            current.TotpRecoveryHashes = [.. codes.Select(TotpService.HashRecoveryCode)];
            current.UpdatedAt = DateTimeOffset.UtcNow;
            ok = true;
        }, context.RequestAborted);

        if (!ok)
        {
            return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=security&totp=falsch"));
        }

        // The codes are shown exactly once - only their hashes are stored, nobody can display them a
        // second time. Hence no redirect, but the page itself.
        var fresh = await store.FindUserByIdAsync(user.Id, context.RequestAborted) ?? user;
        var servers = (await store.GetServersAsync(context.RequestAborted))
            .Where(server => server.IsEnabled && CanAccessServer(fresh, server))
            .ToList();
        return Results.Content(views.Account(context, fresh, servers, codes), "text/html");
    }

    private static async Task<IResult> TotpDisableAsync(
        HttpContext context,
        JsonDataStore store,
        PasswordHasher hasher,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        // Switching off is the way back to one factor - hence the password, otherwise an unattended
        // machine would be enough. A setup that was only STARTED is a different thing: nothing is
        // switched on there and nothing is protected, so a password would just be a hurdle in front of
        // cancelling. Without that distinction one got stuck on the confirmation page.
        if (user.TotpEnabled && !hasher.Verify(form["currentPassword"].ToString(), user.PasswordHash))
        {
            return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=security&totp=passwort"));
        }

        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (current is null)
            {
                return;
            }

            current.TotpEnabled = false;
            current.TotpSecret = "";
            current.TotpConfirmedAt = null;
            current.TotpLastStep = 0;
            current.TotpRecoveryHashes = [];
            current.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        // Switched off, the page says so. A setup that was only started and is cancelled was never on: that
        // needs no notice.
        return Results.Redirect(EmbedAwareRedirect(context, user.TotpEnabled
            ? "/account?tab=security&saved=totp-off"
            : "/account?tab=security"));
    }

    private static async Task<IResult> UpdateSessionPreferencesAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        // Unchecked HTML checkboxes are simply absent from the form post.
        static bool Checked(IFormCollection f, string name) =>
            f[name].ToString() is "on" or "true" or "1";

        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (current is null)
            {
                return;
            }

            current.Session.EdgePanning = Checked(form, "edgePanning");
            current.Session.DragPanning = Checked(form, "dragPanning");
            current.Session.StretchToWindow = Checked(form, "stretchToWindow");
            current.Session.SystemCombos = Checked(form, "systemCombos");
            current.Session.FunctionKeys = Checked(form, "functionKeys");
            current.Session.CtrlAltDelHotkey = Checked(form, "ctrlAltDelHotkey");
            current.Session.PasteAsKeystrokes = Checked(form, "pasteAsKeystrokes");
            current.Session.KeepSessionMinutes = SessionPreferences.NormalizeKeepSessionMinutes(
                int.TryParse(form["keepSessionMinutes"].ToString(), out var keepMinutes) ? keepMinutes : 0);
            current.Session.RestoreAll = Checked(form, "restoreAll");
            current.Session.StatusBar = Checked(form, "statusBar");
            if (form.ContainsKey("touchRightClick"))
            {
                current.Session.TouchRightClick = SessionPreferences.NormalizeTouchRightClick(form["touchRightClick"].ToString());
                // The switch sits in the same card: sent with it, or switched off.
                current.Session.HoldRing = Checked(form, "holdRing");
            }
            if (form.ContainsKey("longPressMs"))
            {
                current.Session.LongPressMs = SessionPreferences.NormalizeLongPressMs(
                    int.TryParse(form["longPressMs"].ToString(), out var holdMs) ? holdMs : 0);
            }
            if (SessionPreferences.KeptMinutes(current.Session) == 0)
            {
                // Switched off: the tabs are the browser's own again, and the server forgets its copy.
                context.RequestServices.GetRequiredService<ShellStateStore>().Forget(current.Id);
            }

            // The toolbar order arrives as one comma-separated field, written by the drag list. Only
            // keys the session UI actually knows are kept, so a stale or hand-crafted value cannot
            // push junk into the toolbar; duplicates are dropped and anything missing simply keeps
            // its built-in place. Only when the list was sent at all: a post without it keeps the order.
            if (form.ContainsKey("actionOrder"))
            {
                current.Session.ActionOrder = form["actionOrder"].ToString()
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(SessionPreferences.IsKnownAction)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                current.Session.HiddenActions = form["hiddenActions"].ToString()
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(SessionPreferences.IsKnownAction)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }

            // Quick-connect chips: they live on the start page's form now. A session page that was open before
            // that move still sends them, and is still heard.
            if (form.ContainsKey("quickProtocols"))
            {
                ApplyQuickProtocols(form, current.Session);
            }

            // The picture quality a new session starts with; empty: as last used on each device.
            if (form.ContainsKey("screenQuality"))
            {
                current.Session.ScreenQuality = SessionPreferences.NormalizeScreenQuality(form["screenQuality"].ToString());
            }

            current.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=session&saved=session"));
    }

    private static async Task<IResult> ChangeOwnPasswordAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        PasswordHasher hasher)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var current = form["currentPassword"].ToString();
        var next = form["newPassword"].ToString();
        var confirm = form["confirmPassword"].ToString();

        // What went wrong goes back to the security settings as a code; the page says it beside the field.
        string? error = null;
        if (!hasher.Verify(current, user.PasswordHash))
        {
            error = "current";
        }
        else if (next.Length < 8)
        {
            error = "short";
        }
        else if (!string.Equals(next, confirm, StringComparison.Ordinal))
        {
            error = "mismatch";
        }

        if (error is not null)
        {
            return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=security&pw=" + error));
        }

        await store.UpdateUsersAsync(users =>
        {
            var stored = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (stored is not null)
            {
                stored.PasswordHash = hasher.Hash(next);
                stored.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }, context.RequestAborted);

        return Results.Redirect(EmbedAwareRedirect(context, "/account?tab=security&saved=password"));
    }

    private static async Task<IResult> ToggleFavoriteServerAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var server = await store.FindServerByIdAsync(id, context.RequestAborted);
        if (server is null || !server.IsEnabled || !CanAccessServer(user, server))
        {
            return Results.Redirect(EmbedAwareRedirect(context, NormalizeReturnUrl(form["returnUrl"].ToString())));
        }

        await store.UpdateUsersAsync(users =>
        {
            var current = users.FirstOrDefault(candidate => candidate.Id == user.Id);
            if (current is null)
            {
                return;
            }

            current.FavoriteServerIds ??= [];
            if (current.FavoriteServerIds.Contains(id))
            {
                current.FavoriteServerIds.RemoveAll(favoriteId => favoriteId == id);
            }
            else
            {
                current.FavoriteServerIds.Add(id);
            }

            current.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        return Results.Redirect(EmbedAwareRedirect(context, NormalizeReturnUrl(form["returnUrl"].ToString())));
    }

    private static async Task<IResult> UpdateUserAccessAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        var target = await store.FindUserByIdAsync(id, context.RequestAborted);
        if (target is null || target.IsAdmin)
        {
            return Results.Redirect(EmbedAwareRedirect(context, $"/admin/users/{id}"));
        }

        var sharedServers = (await store.GetServersAsync(context.RequestAborted))
            .Where(server => server.OwnerUserId is null)
            .ToList();
        static AccessLevel Parse(string value) => Enum.TryParse<AccessLevel>(value, out var level) ? level : AccessLevel.None;

        // Per-file-connection restrictions for this user, whatever reaches them: read-only and/or a subfolder.
        var fileRules = new List<FileAccessRule>();
        foreach (var server in sharedServers.Where(server => ServerEndpoint.IsFileProtocol(server.Protocol)))
        {
            var key = server.Id.ToString("N");
            var readOnly = IsChecked(form, $"readonly_{key}");
            var subPath = Clean(form[$"subpath_{key}"].ToString(), "");
            if (readOnly || !string.IsNullOrWhiteSpace(subPath))
            {
                fileRules.Add(new FileAccessRule { ServerId = server.Id, ReadOnly = readOnly, SubPath = subPath });
            }
        }

        // What they get directly: on all connections, and connection by connection.
        await store.UpdateGrantsAsync(grants =>
        {
            void Set(AccessTargetKind kind, Guid targetId, AccessLevel level)
            {
                var existing = grants.FirstOrDefault(grant => grant.Targets(kind, targetId) && grant.PrincipalKind == AccessPrincipalKind.User && grant.PrincipalId == id);
                if (level == AccessLevel.None)
                {
                    if (existing is not null)
                    {
                        grants.Remove(existing);
                    }
                }
                else if (existing is null)
                {
                    grants.Add(new AccessGrant { TargetKind = kind, TargetId = targetId, PrincipalKind = AccessPrincipalKind.User, PrincipalId = id, Level = level });
                }
                else
                {
                    existing.Level = level;
                }
            }

            Set(AccessTargetKind.All, Guid.Empty, Parse(form["level_all"].ToString()));
            foreach (var server in sharedServers)
            {
                Set(AccessTargetKind.Server, server.Id, Parse(form["level_" + server.Id.ToString("N")].ToString()));
            }
        }, context.RequestAborted);

        var chosenGroups = form["groups"].Select(value => Guid.TryParse(value, out var parsed) ? parsed : Guid.Empty).ToHashSet();
        await store.UpdateGroupsAsync(groups =>
        {
            foreach (var group in groups)
            {
                var member = group.MemberIds.Contains(id);
                if (chosenGroups.Contains(group.Id) && !member)
                {
                    group.MemberIds.Add(id);
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                }
                else if (!chosenGroups.Contains(group.Id) && member)
                {
                    group.MemberIds.Remove(id);
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
        }, context.RequestAborted);

        await store.UpdateUsersAsync(users =>
        {
            var user = users.FirstOrDefault(candidate => candidate.Id == id);
            if (user is null || user.IsAdmin)
            {
                return;
            }

            user.FileAccessRules = fileRules;
            user.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, $"/admin/users/{id}"));
    }

    // Anyone who loses the phone AND the recovery codes would otherwise not get back in at all -
    // short of opening the user file. Hence this path: an administrator switches the second factor
    // off, the person sets it up again. That a factor is dropped in the process is the price; so it
    // says so visibly on the page and not in a menu.
    private static async Task<IResult> ResetUserTotpAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        await store.UpdateUsersAsync(users =>
        {
            var user = users.FirstOrDefault(candidate => candidate.Id == id);
            if (user is null)
            {
                return;
            }

            user.TotpEnabled = false;
            user.TotpSecret = "";
            user.TotpConfirmedAt = null;
            user.TotpLastStep = 0;
            user.TotpRecoveryHashes = [];
            user.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        return Results.Redirect(EmbedAwareRedirect(context, $"/admin/users/{id}"));
    }

    private static async Task<IResult> ResetUserPasswordAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        PasswordHasher hasher,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        var password = form["password"].ToString();
        if (password.Length < 10)
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Password too short"),
                HtmlViews.Translate(context, "The password must be at least 10 characters long.")), "text/html");
        }

        await store.UpdateUsersAsync(users =>
        {
            var user = users.FirstOrDefault(candidate => candidate.Id == id);
            if (user is null)
            {
                return;
            }

            user.PasswordHash = hasher.Hash(password);
            user.GuacamolePassword = hasher.GenerateSecret();
            user.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, $"/admin/users/{id}"));
    }

    private static async Task<IResult> DeleteUserAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        if (currentUser.Id == id)
        {
            return Results.Content(views.Message(
                context,
                currentUser,
                HtmlViews.Translate(context, "Not deleted"),
                HtmlViews.Translate(context, "You cannot delete your own user.")), "text/html");
        }

        await store.UpdateUsersAsync(users =>
        {
            users.RemoveAll(user => user.Id == id);
        }, context.RequestAborted);
        // What was given to them, and their place in groups, go with them.
        await store.UpdateGrantsAsync(grants => grants.RemoveAll(grant => grant.PrincipalKind == AccessPrincipalKind.User && grant.PrincipalId == id), context.RequestAborted);
        await store.UpdateGroupsAsync(groups => groups.ForEach(group => group.MemberIds.Remove(id)), context.RequestAborted);
        // The devices apps were allowed on for them sign out with them.
        context.RequestServices.GetService<AppDeviceStore>()?.RemoveUser(id);

        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, "/admin/users"));
    }

    private static async Task<IResult> AdminHomeAsync(
        HttpContext context,
        JsonDataStore store,
        HtmlViews views,
        WorkspaceService workspaceService,
        BrowserFarmSessionManager farmSessions,
        DeskSettingsStore deskSettings,
        IDeskAudit deskAudit,
        DeskService deskService)
    {
        var user = await RequireServerManagerAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        var servers = (await store.GetServersAsync(context.RequestAborted))
            .Where(server => CanEditServer(user, server))
            .OrderBy(server => server.OwnerUserId is null ? 0 : 1)
            .ThenBy(server => server.FolderName)
            .ThenBy(server => server.Name)
            .ToList();
        var users = await store.GetUsersAsync(context.RequestAborted);
        var workspaces = VisibleWorkspacesForUser(user, await workspaceService.GetWorkspacesAsync(context.RequestAborted));

        // The Browser farm tab is offered to every admin - also to set the farm up; its status is only asked
        // for when there is a farm.
        BrowserAdminData? browser = null;
        if (user.IsAdmin)
        {
            var connection = farmSessions.Connection;
            browser = new BrowserAdminData(
                farmSessions.IsConfigured ? await farmSessions.GetFarmStatusAsync(context.RequestAborted) : null,
                farmSessions.ActiveSessions,
                farmSessions.History,
                farmSessions.Settings,
                farmSessions.IsConfigured,
                connection.FromEnvironment,
                connection.BaseUrl,
                connection.VncHost,
                connection.HasToken);
        }

        var groups = user.IsAdmin ? await store.GetGroupsAsync(context.RequestAborted) : [];
        var folderObjects = (await store.GetFoldersAsync(context.RequestAborted)).Where(folder => folder.VisibleTo(user)).ToList();
        var grants = await store.GetGrantsAsync(context.RequestAborted);
        // The access of what is chosen in the tree (Administration -> Connections), where this user may decide it.
        var selection = context.Request.Query["sel"].ToString();
        var connectionsAccess = "";
        var returnUrl = HtmlViews.AdminConnectionsUrl(selection.Length == 0 ? "all" : selection);
        if (selection.StartsWith("server:", StringComparison.Ordinal))
        {
            connectionsAccess = await AccessEditorForAsync(context, user, nameof(AccessTargetKind.Server), selection["server:".Length..], "", store, views, returnUrl);
        }
        else if (selection.StartsWith("folder:", StringComparison.Ordinal))
        {
            connectionsAccess = await AccessEditorForAsync(context, user, nameof(AccessTargetKind.Folder), "", selection["folder:".Length..], store, views, returnUrl);
        }
        else if (selection is "" or "all")
        {
            connectionsAccess = await AccessEditorForAsync(context, user, nameof(AccessTargetKind.All), "", "", store, views, returnUrl);
        }

        return Results.Content(views.AdminHome(context, user, servers, users, workspaces, browser, groups, folderObjects, grants, connectionsAccess,
            user.IsAdmin ? new DeskAdminData(deskSettings.Current, deskAudit.Recent(100), deskService.ActiveSessions(), await deskService.AllDevicesAsync(MatgateDeskDirectory.PersonOf(user), context.RequestAborted) ?? []) : null), "text/html");
    }

    private static async Task<IResult> ServersAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireServerManagerAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        var servers = (await store.GetServersAsync(context.RequestAborted))
            .Where(server => CanEditServer(user, server))
            .OrderBy(server => server.OwnerUserId is null ? 0 : 1)
            .ThenBy(server => server.FolderName)
            .ThenBy(server => server.Name)
            .ToList();
        var users = await store.GetUsersAsync(context.RequestAborted);

        return Results.Content(
            views.Servers(context, user, servers, users),
            "text/html");
    }

    private static async Task<IResult> NewServerAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireServerManagerAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        // Optional ?protocol= preselects the protocol (used by the home "Quick connect" tiles).
        var preferredProtocol = Enum.TryParse<ServerProtocol>(context.Request.Query["protocol"].ToString(), ignoreCase: true, out var parsedProtocol)
            ? parsedProtocol
            : (ServerProtocol?)null;

        var folders = await VisibleFolderNamesAsync(user, (await store.GetServersAsync(context.RequestAborted)).Where(server => CanEditServer(user, server)), store, context.RequestAborted);
        context.Items[HtmlViews.CredentialChoicesKey] = (await store.GetCredentialsAsync(context.RequestAborted)).Where(credential => credential.UsableBy(user)).ToList();
        context.Items[HtmlViews.TunnelChoicesKey] = (await store.GetServersAsync(context.RequestAborted)).Where(candidate => candidate.Protocol is ServerProtocol.Agent or ServerProtocol.WireGuard && candidate.IsEnabled && CanAccessServer(user, candidate)).ToList();
        return Results.Content(views.ServerCreate(context, user, preferredProtocol, folders, ServerFormReturn(context.Request.Query["return"])), "text/html");
    }

    // Where the form of a connection was opened from - "home" (a tab of its own, which closes again) or
    // anything else (the administration's list).
    private static string ServerFormReturn(string? value) => value == "home" ? "home" : "";

    private static string ServerFormTarget(HttpContext context, string returnTo) =>
        EmbedAwareRedirect(context, returnTo == "home" ? "/admin/servers/done" : "/admin?tab=connections");

    // The page a connection opened from the home page ends on; inside the shell it closes its own tab.
    private static async Task<IResult> ServerFormDoneAsync(HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        return Results.Content(views.ServerFormDone(context, user), "text/html");
    }

    private static async Task<IResult> CreateServerAsync(
        HttpContext context,
        JsonDataStore store,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        var user = await RequireServerManagerAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var server = ReadServerForm(form, user, null);
        ApplyWireGuardForm(server, form);
        await KeepOwnCredentialsAsync(server, user, store, context.RequestAborted);
        var requiresWebsiteUrl = server.Protocol == ServerProtocol.Website;
        var hasRequiredTarget = requiresWebsiteUrl
            ? !string.IsNullOrWhiteSpace(server.WebsiteUrl)
            : !string.IsNullOrWhiteSpace(server.Host);

        if (string.IsNullOrWhiteSpace(server.Name) || !hasRequiredTarget)
        {
            return Results.Content(views.Message(
                context,
                user,
                HtmlViews.Translate(context, "Invalid data"),
                HtmlViews.Translate(context, requiresWebsiteUrl ? "Name and website URL are required." : "Name and host are required.")), "text/html");
        }

        await store.UpdateServersAsync(servers =>
        {
            // A folder has one icon: a connection that joins it takes the folder's.
            server.FolderIconKey = ServerFolders.IconFor(servers, server.Id, server.FolderName, "");
            servers.Add(server);
        }, context.RequestAborted);
        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(ServerFormTarget(context, ServerFormReturn(form["return"])));
    }

    private static async Task<IResult> ServerDetailAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        var server = await store.FindServerByIdAsync(id, context.RequestAborted);
        if (server is null)
        {
            return Results.NotFound();
        }

        if (!CanEditServer(user, server))
        {
            return Results.Redirect("/forbidden");
        }

        var folders = await VisibleFolderNamesAsync(user, (await store.GetServersAsync(context.RequestAborted)).Where(candidate => CanEditServer(user, candidate)), store, context.RequestAborted);
        context.Items[HtmlViews.CredentialChoicesKey] = (await store.GetCredentialsAsync(context.RequestAborted)).Where(credential => credential.UsableBy(user)).ToList();
        context.Items[HtmlViews.TunnelChoicesKey] = (await store.GetServersAsync(context.RequestAborted)).Where(candidate => candidate.Protocol is ServerProtocol.Agent or ServerProtocol.WireGuard && candidate.IsEnabled && CanAccessServer(user, candidate)).ToList();
        return Results.Content(
            views.ServerDetail(context, user, server, await store.GetUsersAsync(context.RequestAborted), folders, ServerFormReturn(context.Request.Query["return"])),
            "text/html");
    }

    private static async Task<IResult> UpdateServerAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        GuacamoleConfigWriter configWriter,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var currentServer = await store.FindServerByIdAsync(id, context.RequestAborted);
        if (currentServer is null)
        {
            return Results.NotFound();
        }

        if (!CanEditServer(user, currentServer))
        {
            return Results.Redirect("/forbidden");
        }

        var updated = ReadServerForm(form, user, currentServer);
        ApplyWireGuardForm(updated, form, currentServer);
        await KeepOwnCredentialsAsync(updated, user, store, context.RequestAborted);
        var hasRequiredTarget = updated.Protocol == ServerProtocol.Website
            ? !string.IsNullOrWhiteSpace(updated.WebsiteUrl)
            : !string.IsNullOrWhiteSpace(updated.Host);
        if (string.IsNullOrWhiteSpace(updated.Name) || !hasRequiredTarget)
        {
            return Results.Content(views.Message(
                context,
                user,
                HtmlViews.Translate(context, "Invalid data"),
                HtmlViews.Translate(context, updated.Protocol == ServerProtocol.Website ? "Name and website URL are required." : "Name and host are required.")), "text/html");
        }

        await store.UpdateServersAsync(servers =>
        {
            var storedServer = servers.FirstOrDefault(server => server.Id == id);
            if (storedServer is null)
            {
                return;
            }

            storedServer.Name = updated.Name;
            storedServer.Protocol = updated.Protocol;
            storedServer.IconKey = updated.IconKey;
            // A folder has one icon: staying keeps it, joining another folder takes that one's.
            storedServer.FolderIconKey = ServerFolders.IconFor(
                servers,
                id,
                updated.FolderName,
                string.Equals(storedServer.FolderName, updated.FolderName, StringComparison.OrdinalIgnoreCase) ? storedServer.FolderIconKey : "");
            storedServer.FolderName = updated.FolderName;
            storedServer.Host = updated.Host;
            storedServer.Port = updated.Port;
            storedServer.WebsiteUrl = updated.WebsiteUrl;
            storedServer.WebsiteRenderMode = updated.WebsiteRenderMode;
            storedServer.WebsiteFarmToolbar = updated.WebsiteFarmToolbar;
            storedServer.WebsitePathMode = updated.WebsitePathMode;
            storedServer.UserName = updated.UserName;
            storedServer.Domain = updated.Domain;
            storedServer.FileRootPath = updated.FileRootPath;
            storedServer.DatabaseName = updated.DatabaseName;
            storedServer.CredentialId = updated.CredentialId;
            storedServer.TunnelId = updated.TunnelId;
            storedServer.KeyboardLayout = updated.KeyboardLayout;
            storedServer.TerminalFontSize = updated.TerminalFontSize;
            storedServer.Engine = updated.Engine;
            storedServer.IgnoreCertificate = updated.IgnoreCertificate;
            storedServer.IsEnabled = updated.IsEnabled;
            storedServer.Notes = updated.Notes;
            // With stored credentials the connection keeps no login of its own: nothing old stays behind.
            storedServer.Password = updated.CredentialId is not null || IsChecked(form, "clearPassword")
                ? ""
                : string.IsNullOrWhiteSpace(updated.Password) ? storedServer.Password : updated.Password;
            // The key, like the password: never shown again, kept unless a new one comes or it is removed.
            storedServer.PrivateKey = updated.CredentialId is not null || IsChecked(form, "clearPrivateKey") || !UsesSshKey(updated.Protocol)
                ? ""
                : string.IsNullOrWhiteSpace(updated.PrivateKey) ? storedServer.PrivateKey : updated.PrivateKey;
            storedServer.OwnerUserId = updated.OwnerUserId;
            storedServer.UpdatedAt = DateTimeOffset.UtcNow;
        }, context.RequestAborted);

        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(ServerFormTarget(context, ServerFormReturn(form["return"])));
    }

    private static async Task<IResult> DeleteServerAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        GuacamoleConfigWriter configWriter,
        WebsiteProxyService websiteProxy,
        HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var existing = await store.FindServerByIdAsync(id, context.RequestAborted);
        if (existing is null)
        {
            return Results.NotFound();
        }

        // Deleting takes more than editing: "Manage" on it - or being a server manager, as before.
        if (!(AccessResolver.Level(user, existing) >= AccessLevel.Manage || (existing.OwnerUserId is null && existing.DeskRegisteredById is null && user.CanManageServers)))
        {
            return Results.Redirect("/forbidden");
        }

        await store.UpdateServersAsync(servers => servers.RemoveAll(server => server.Id == id), context.RequestAborted);
        await store.UpdateUsersAsync(users =>
        {
            foreach (var editedUser in users)
            {
                editedUser.FavoriteServerIds ??= [];
                editedUser.ServerAccess.Remove(id);
                editedUser.FavoriteServerIds.RemoveAll(favoriteId => favoriteId == id);
            }
        }, context.RequestAborted);
        await store.UpdateGrantsAsync(grants => grants.RemoveAll(grant => grant.Targets(AccessTargetKind.Server, id)), context.RequestAborted);

        websiteProxy.ForgetServer(id);
        context.RequestServices.GetRequiredService<WebsiteSiteService>().ForgetServer(id);
        await configWriter.SynchronizeAsync(context.RequestAborted);
        return Results.Redirect(ServerFormTarget(context, ServerFormReturn(form["return"])));
    }

    private static async Task<MatgateUser?> RequireUserAsync(HttpContext context, JsonDataStore store)
    {
        var user = await CurrentUserAsync(context, store);
        if (user is not null)
        {
            return user;
        }

        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return null;
    }

    private static async Task<MatgateUser?> RequireAdminAsync(HttpContext context, JsonDataStore store)
    {
        var user = await RequireUserAsync(context, store);
        return user?.IsAdmin == true ? user : null;
    }

    private static async Task<MatgateUser?> RequireServerManagerAsync(HttpContext context, JsonDataStore store)
    {
        var user = await RequireUserAsync(context, store);
        return user is { IsAdmin: true } || user is { CanManageServers: true } || user is { CanCreateServers: true } ? user : null;
    }

    // Resolves a connection id to either a persisted server or the caller's own ad-hoc (ephemeral)
    // quick-connect endpoint. Callers still apply the usual IsEnabled + CanAccessServer checks
    // (which pass for ephemeral endpoints since they are owned by the caller).
    // The connections this user may open, in one place - the file areas are derived from it, so both
    // the listing and the lookup see exactly the same set.
    private static async Task<IReadOnlyList<ServerEndpoint>> AccessibleServersAsync(
        MatgateUser user,
        JsonDataStore store,
        CancellationToken cancellationToken)
    {
        return (await store.GetServersAsync(cancellationToken))
            .Where(server => server.IsEnabled && CanAccessServer(user, server) && !ServerEndpoint.IsFileProtocol(server.Protocol))
            .ToList();
    }

    private static async Task<ServerEndpoint?> ResolveServerForUserAsync(Guid id, MatgateUser user, HttpContext context, JsonDataStore store)
    {
        var server = await store.FindServerByIdAsync(id, context.RequestAborted);
        if (server is not null)
        {
            // Into another network: opened against a port of the tunnel on this machine (see TunnelService).
            if (server.TunnelId is not null && context.RequestServices.GetService<TunnelService>() is { } tunnels)
            {
                try
                {
                    return await tunnels.RouteAsync(server, context.RequestAborted);
                }
                catch (InvalidOperationException exception)
                {
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Matgate.Tunnel").LogWarning("Tunnel of {Server}: {Message}", server.Name, exception.Message);
                }
            }

            return server;
        }

        // One of the gateway's own file areas? They are not stored anywhere - their ids are derived
        // from what they are - so they are resolved here, gated on what this user is allowed.
        var shares = context.RequestServices.GetService<FileShareService>();
        if (shares is not null)
        {
            var area = shares.ResolveArea(
                user,
                id,
                await AccessibleServersAsync(user, store, context.RequestAborted),
                await WorkspaceAreasAsync(context, user, context.RequestAborted));

            if (area is not null)
            {
                return area;
            }
        }

        // The Terminal of this user (a shell on this machine, Platform/TerminalHost.cs): its id stays the same, its address is the
        // installation's, and it needs the right to connect quickly.
        if (Matgate.Platform.TerminalHost.Current is { } terminal
            && id == Matgate.Platform.TerminalHost.IdFor(user.Id)
            && Matgate.Platform.TerminalHost.MayOpen(user))
        {
            return terminal.ServerFor(user, HtmlViews.Language(context) == "de");
        }

        return context.RequestServices.GetService<EphemeralServerStore>()?.TryResolve(id, user.Id);
    }

    // Ad-hoc "Quick connect": build an in-memory endpoint from the submitted host + credentials,
    // register it (never persisted), and return a descriptor the SPA opens like any connection.
    private static async Task<IResult> QuickConnectAsync(HttpContext context, JsonDataStore store, EphemeralServerStore ephemeral)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!(user.IsAdmin || user.CanQuickConnect))
        {
            return Results.Json(
                new { error = HtmlViews.Translate(context, "Quick connect is not enabled for your account.") },
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (!ValidateCsrfHeader(context))
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var protocol = Enum.TryParse<ServerProtocol>(form["protocol"].ToString(), ignoreCase: true, out var parsed)
            ? parsed
            : ServerProtocol.Rdp;
        if (protocol == ServerProtocol.LegacyBrowser)
        {
            protocol = ServerProtocol.Rdp;
        }

        // The file areas are not a target one can type in. They are a protocol whose directory comes
        // from this form - so accepting it here would let anyone who may quick-connect point the file
        // manager at any directory of the gateway itself. They are reached through the areas list,
        // where the directory follows from the permissions.
        if (protocol == ServerProtocol.Local)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Invalid request") });
        }

        var isWebsite = ServerEndpoint.IsWebsiteProtocol(protocol);
        var target = (form["host"].ToString() ?? "").Trim();
        // The browser is Matgate's own: the page is fetched by Matgate and shown in the tab - never the
        // browser farm's picture of one. Without an address it is a tab with an address bar to type into,
        // with host names for websites and without them.
        var blankBrowser = isWebsite && string.IsNullOrWhiteSpace(target);
        // What opens it, as chosen in the dialog: Guacamole instead of Matgate's own engine, or the browser
        // farm's picture of a website instead of Matgate's own browser. The farm needs an address to open.
        var engineChoice = (form["engine"].ToString() ?? "").Trim().ToLowerInvariant();
        var onFarm = isWebsite && engineChoice == "farm";
        if (onFarm && blankBrowser)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Please enter a target.") });
        }

        if (isWebsite && !blankBrowser)
        {
            // "10.0.0.5" or "nas": https where something answers there, http otherwise.
            target = await WebsiteProxyService.WithSchemeAsync(target, context.RequestAborted);
        }

        if (string.IsNullOrWhiteSpace(target) && !blankBrowser)
        {
            return Results.BadRequest(new { error = HtmlViews.Translate(context, "Please enter a target.") });
        }

        var defaultPort = protocol switch
        {
            ServerProtocol.Rdp => 3389,
            ServerProtocol.Vnc => 5900,
            ServerProtocol.Ssh => 22,
            ServerProtocol.Sftp => 22,
            ServerProtocol.Ftp => 21,
            ServerProtocol.Smb => 445,
            ServerProtocol.MsSql => 1433,
            ServerProtocol.MySql => 3306,
            ServerProtocol.Postgres => 5432,
            _ => 0
        };
        var port = int.TryParse(form["port"].ToString(), out var parsedPort) && parsedPort > 0 ? parsedPort : defaultPort;
        var isDatabase = ServerEndpoint.IsDatabaseProtocol(protocol);

        var server = new ServerEndpoint
        {
            Name = blankBrowser ? "Browser" : target,
            // Whoever may quick-connect may open any address - so a website opened this way is a browser:
            // its address bar takes any address, and its links are followed through Matgate.
            WebsiteBrowse = isWebsite && !onFarm,
            WebsiteRenderMode = onFarm ? WebsiteRenderMode.ChromiumVnc : WebsiteRenderMode.Native,
            Engine = ServerEndpoint.IsGuacamoleProtocol(protocol) ? ServerEndpoint.NormalizeEngine(engineChoice) : "",
            Protocol = protocol,
            Host = isWebsite ? "" : target,
            Port = port,
            UserName = (form["username"].ToString() ?? "").Trim(),
            Password = form["password"].ToString() ?? "",
            Domain = (form["domain"].ToString() ?? "").Trim(),
            FileRootPath = (form["fileRoot"].ToString() ?? "").Trim(),
            WebsiteUrl = isWebsite ? target : "",
            // A database: the one to open, or all of them when the field stays empty.
            DatabaseName = isDatabase ? (form["database"].ToString() ?? "").Trim() : "",
            Notes = HtmlViews.Translate(context, "Quick connect")
        };

        var stored = ephemeral.Register(user, server);
        var iconKey = ServerEndpoint.EffectiveIconKey(stored.Protocol, stored.IconKey);

        return Results.Json(new
        {
            server = new
            {
                id = stored.Id.ToString(),
                name = stored.Name,
                protocol = stored.Protocol.ToString().ToUpperInvariant(),
                iconKey,
                iconHtml = HtmlViews.IconMarkup(iconKey),
                engine = stored.EffectiveEngine(DisplayBridge.Available, GuacamoleLauncher.Available),
                renderMode = isWebsite ? stored.WebsiteRenderMode.ToString().ToLowerInvariant() : "native",
                target = isWebsite
                    ? stored.WebsiteUrl
                    : $"{stored.Host}:{stored.Port}"
            }
        });
    }

    private static async Task<FileServerAccess> RequireFileServerAsync(Guid id, HttpContext context, JsonDataStore store)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return new FileServerAccess(null, Results.Unauthorized());
        }

        var server = await ResolveServerForUserAsync(id, user, context, store);
        if (server is null || !server.IsEnabled || !CanAccessServer(user, server))
        {
            return new FileServerAccess(null, Results.NotFound(new { error = HtmlViews.Translate(context, "This server is not shared with you.") }));
        }

        if (!ServerEndpoint.IsFileProtocol(server.Protocol))
        {
            return new FileServerAccess(null, Results.BadRequest(new { error = HtmlViews.Translate(context, "This server is not a file connection.") }));
        }

        // Apply the caller's per-connection restriction (if any): confine to a subfolder by extending
        // the file root on a clone, and surface the read-only flag. Owners/admins are unrestricted.
        var rule = (user.IsAdmin || server.OwnerUserId == user.Id)
            ? null
            : user.FileAccessRules?.FirstOrDefault(r => r.ServerId == server.Id);
        var effectiveServer = server;
        if (rule is not null)
        {
            var sub = (rule.SubPath ?? "").Replace('\\', '/').Trim('/');
            if (sub.Length > 0)
            {
                var baseRoot = (server.FileRootPath ?? "").TrimEnd('/', '\\');
                effectiveServer = server.WithFileRootPath(baseRoot.Length == 0 ? sub : baseRoot + "/" + sub);
            }
        }

        // Two reasons to be allowed to read only, and both count: the rule for this user, and the place
        // itself - a workspace with uploads switched off is read-only for everyone, including its owner.
        // Brought together here so that all eleven write paths give the same answer instead of an
        // exception from somewhere deep down.
        var readOnlyPlace = (rule?.ReadOnly ?? false) || effectiveServer.IsReadOnly || IsReadOnlyFor(user, server);
        return new FileServerAccess(effectiveServer, null, readOnlyPlace);
    }

    // 403 for a write attempt on a connection the caller only has read-only access to.
    private static IResult? ReadOnlyGuard(HttpContext context, FileServerAccess access)
    {
        return access.ReadOnly
            ? Results.Json(new { error = HtmlViews.Translate(context, "This connection is read-only for you.") }, statusCode: StatusCodes.Status403Forbidden)
            : null;
    }

    private static async Task<FileServerAccess> RequireWebsiteServerAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return new FileServerAccess(null, Results.Unauthorized());
        }

        var server = await ResolveServerForUserAsync(id, user, context, store);
        if (server is null || !server.IsEnabled || !CanAccessServer(user, server))
        {
            return new FileServerAccess(null, Results.NotFound(new { error = HtmlViews.Translate(context, "This server is not shared with you.") }));
        }

        if (!ServerEndpoint.IsWebsiteProtocol(server.Protocol))
        {
            return new FileServerAccess(null, Results.BadRequest(new { error = HtmlViews.Translate(context, "This server is not a website connection.") }));
        }

        return new FileServerAccess(server, null);
    }

    private static async Task<WorkspaceAccess> RequireWorkspaceAdminAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        WorkspaceService workspaceService)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return new WorkspaceAccess(null, Results.Redirect("/login"));
        }

        var workspace = await workspaceService.FindWorkspaceByIdAsync(id, context.RequestAborted);
        if (workspace is null || !workspace.IsEnabled)
        {
            return new WorkspaceAccess(null, Results.NotFound());
        }

        if (!(user.IsAdmin || workspace.OwnerUserId == user.Id))
        {
            return new WorkspaceAccess(null, Results.Redirect("/forbidden"));
        }

        return new WorkspaceAccess(workspace, null);
    }

    private static async Task<WorkspacePublicAccess> RequireWorkspacePublicAsync(
        Guid id,
        HttpContext context,
        JsonDataStore store,
        WorkspaceService workspaceService)
    {
        var user = await CurrentUserAsync(context, store);
        var workspace = await workspaceService.FindWorkspaceByIdAsync(id, context.RequestAborted);
        if (workspace is null || !workspace.IsEnabled)
        {
            return new WorkspacePublicAccess(null, user, false, "", false, Results.NotFound());
        }

        var publicUrl = BuildWorkspacePublicUrl(context, workspace.Id);
        var isOwnerOrAdmin = user is { } currentUser && (currentUser.IsAdmin || workspace.OwnerUserId == currentUser.Id);
        var expired = !isOwnerOrAdmin && workspaceService.HasPublicAccessExpired(workspace);
        var hasAccessGrant = workspaceService.HasValidAccessGrant(context, workspace);
        var passwordRequired = !isOwnerOrAdmin && !expired && workspaceService.HasAccessPassword(workspace) && !hasAccessGrant;
        return new WorkspacePublicAccess(workspace, user, passwordRequired, publicUrl, expired, null);
    }

    private static async Task<MatgateUser?> CurrentUserAsync(HttpContext context, JsonDataStore store)
    {
        var idValue = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(idValue, out var id))
        {
            return null;
        }

        var user = await store.FindUserByIdAsync(id, context.RequestAborted);
        return user is { IsEnabled: true } ? user : null;
    }

    private static ClaimsPrincipal BuildPrincipal(MatgateUser user, string csrf, string preferredLanguage, string preferredTheme, bool persistent)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.UserName),
            new("csrf", csrf),
            new("lang", NormalizeLanguage(preferredLanguage)),
            new("theme", NormalizeTheme(preferredTheme)),
            new("persistent", persistent ? "1" : "0")
        };

        if (user.IsAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, "admin"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    // The cookie of the signed-in user issued anew (another language, theme, name ...): one way for every place that does it. What the
    // session is beside the user stays as it was - a session from a sign-in service keeps its claims (SsoSessions: who it is there, when
    // it began, whether it is capped), its end and its not sliding, and its ID token (the sign-out at MatIdentity). Without that, a
    // changed language would turn it into a password session that lives thirty days and that MatIdentity can no longer end.
    private static async Task ReissueCookieAsync(HttpContext context, MatgateUser user, string csrf, string language, string theme, bool persistent)
    {
        var principal = BuildPrincipal(user, csrf, language, theme, persistent);
        var properties = BuildAuthProperties(persistent);
        var carried = context.User.Claims.Where(claim => SsoSessions.Claims.Contains(claim.Type)).Select(claim => new Claim(claim.Type, claim.Value)).ToList();
        if (carried.Count > 0)
        {
            ((ClaimsIdentity)principal.Identity!).AddClaims(carried);
            var current = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (current.Properties is { } before)
            {
                if (before.AllowRefresh == false)
                {
                    properties.AllowRefresh = false;
                    properties.ExpiresUtc = before.ExpiresUtc;
                    properties.IsPersistent = before.IsPersistent;
                }

                var tokens = before.GetTokens().ToList();
                if (tokens.Count > 0)
                {
                    properties.StoreTokens(tokens);
                }
            }
        }

        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, properties);
    }

    private static AuthenticationProperties BuildAuthProperties(bool persistent)
    {
        return new AuthenticationProperties
        {
            AllowRefresh = true,
            IsPersistent = persistent,
            ExpiresUtc = persistent ? DateTimeOffset.UtcNow.AddDays(30) : null
        };
    }

    private static void AppendRememberLoginCookie(HttpContext context, bool remember)
    {
        context.Response.Cookies.Append(
            HtmlViews.RememberLoginCookie,
            remember ? "1" : "0",
            new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                HttpOnly = false,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps
            });
    }

    private static bool ShouldPersistAuthentication(HttpContext context)
    {
        var persistentClaim = context.User.FindFirstValue("persistent");
        if (persistentClaim == "1")
        {
            return true;
        }

        if (persistentClaim == "0")
        {
            return false;
        }

        if (context.Request.Cookies.TryGetValue(HtmlViews.RememberLoginCookie, out var rememberCookie))
        {
            return string.Equals(rememberCookie, "1", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    // May open it - at least to watch or read (AccessResolver says how far beyond that).
    private static bool CanAccessServer(MatgateUser user, ServerEndpoint server) =>
        AccessResolver.Level(user, server) >= AccessLevel.ReadOnly;

    // Opened for watching or reading only: no keys, no pointer, no writing.
    private static bool IsReadOnlyFor(MatgateUser user, ServerEndpoint server) =>
        AccessResolver.Level(user, server) == AccessLevel.ReadOnly;

    private static bool CanEditServer(MatgateUser user, ServerEndpoint server) =>
        AccessResolver.Level(user, server) >= AccessLevel.Edit;

    private static bool ValidateCsrf(HttpContext context, IFormCollection form)
    {
        return PasswordHasher.SecureEquals(
            context.User.FindFirstValue("csrf"),
            form["_csrf"].ToString());
    }

    private static bool ValidateCsrfHeader(HttpContext context)
    {
        return PasswordHasher.SecureEquals(
            context.User.FindFirstValue("csrf"),
            context.Request.Headers["X-Matgate-Csrf"].ToString());
    }

    private static string BuildWorkspacePublicUrl(HttpContext context, Guid id)
    {
        var pathBase = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "";
        return $"{context.Request.Scheme}://{context.Request.Host}{pathBase}/workspace/{id}";
    }

    private static string NormalizeWorkspacePath(string? value)
    {
        var cleaned = (value ?? "").Trim().Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return "/";
        }

        while (cleaned.Contains("//", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("//", "/", StringComparison.Ordinal);
        }

        if (!cleaned.StartsWith('/'))
        {
            cleaned = "/" + cleaned.TrimStart('/');
        }

        if (cleaned.Length > 1 && cleaned.EndsWith('/'))
        {
            cleaned = cleaned.TrimEnd('/');
        }

        return cleaned;
    }

    private static string ParentVirtualPath(string path)
    {
        var normalized = NormalizeWorkspacePath(path);
        if (normalized == "/")
        {
            return "/";
        }

        var trimmed = normalized.TrimEnd('/');
        var index = trimmed.LastIndexOf('/');
        return index <= 0 ? "/" : trimmed[..index];
    }

    private static IResult BadRequest(HttpContext context, MatgateUser? user, HtmlViews views)
    {
        return Results.Content(views.Message(
            context,
            user,
            HtmlViews.Translate(context, "Invalid request"),
            HtmlViews.Translate(context, "The form has expired.")), "text/html");
    }

    // Stored credentials only the user may use: their own or shared ones - an id from the form is not taken on
    // trust. With them chosen, the connection keeps no login of its own.
    // A WireGuard tunnel: its configuration (pasted as wg-quick has it) is kept where a password is, encrypted;
    // the peer's address goes into host and port, for the list. Left empty on a change, the stored one stays.
    private static void ApplyWireGuardForm(ServerEndpoint server, IFormCollection form, ServerEndpoint? existing = null)
    {
        if (server.Protocol != ServerProtocol.WireGuard)
        {
            return;
        }

        var config = form["wgConfig"].ToString().Trim();
        server.Password = config;
        server.UserName = "";
        server.CredentialId = null;
        server.TunnelId = null;
        var (host, port) = TunnelService.Endpoint(config.Length > 0 ? config : existing?.Password ?? "");
        server.Host = host.Length > 0 ? host : existing?.Host ?? "";
        server.Port = port;
    }

    private static async Task KeepOwnCredentialsAsync(ServerEndpoint server, MatgateUser user, JsonDataStore store, CancellationToken cancellationToken)
    {
        // The same for the tunnel: only through an agent the user may use.
        if (server.TunnelId is not null)
        {
            var agent = (await store.GetServersAsync(cancellationToken)).FirstOrDefault(candidate => candidate.Id == server.TunnelId);
            if (agent is null || agent.Protocol is not (ServerProtocol.Agent or ServerProtocol.WireGuard) || !CanAccessServer(user, agent))
            {
                server.TunnelId = null;
            }
        }

        if (server.CredentialId is null)
        {
            return;
        }

        var credential = (await store.GetCredentialsAsync(cancellationToken)).FirstOrDefault(candidate => candidate.Id == server.CredentialId);
        if (credential is null || !credential.UsableBy(user))
        {
            server.CredentialId = null;
            return;
        }

        server.UserName = "";
        server.Password = "";
        server.Domain = "";
        server.PrivateKey = "";
    }

    private static ServerEndpoint ReadServerForm(IFormCollection form, MatgateUser currentUser, ServerEndpoint? existing)
    {
        var protocol = Enum.TryParse<ServerProtocol>(form["protocol"].ToString(), ignoreCase: true, out var parsed)
            ? parsed
            : existing?.Protocol ?? ServerProtocol.Rdp;
        if (protocol == ServerProtocol.LegacyBrowser)
        {
            protocol = ServerProtocol.Rdp;
        }

        // Local is Matgate's own file areas, and their directory is this form's file root. Saving a
        // connection with it would hand its creator the gateway's filesystem, so it is not a protocol
        // a form may choose - the areas are built from the permissions, never entered.
        if (protocol == ServerProtocol.Local)
        {
            protocol = existing?.Protocol ?? ServerProtocol.Rdp;
        }

        var canManageGlobal = currentUser.IsAdmin || currentUser.CanManageServers;
        var canCreatePrivate = currentUser.IsAdmin || currentUser.CanCreateServers;
        var requestedPrivate = string.Equals(form["scope"].ToString(), "private", StringComparison.OrdinalIgnoreCase);
        var isPrivate = existing?.OwnerUserId is not null ? true : requestedPrivate;

        if (canManageGlobal && canCreatePrivate)
        {
            isPrivate = requestedPrivate;
        }
        else if (canManageGlobal && !canCreatePrivate)
        {
            isPrivate = false;
        }
        else if (!canManageGlobal && canCreatePrivate)
        {
            isPrivate = true;
        }
        else if (!canManageGlobal && !canCreatePrivate)
        {
            isPrivate = existing?.OwnerUserId is not null;
        }

        // A shared connection edited by someone who was given "Edit" on it (not a server manager) stays shared -
        // saving it must not make it theirs.
        if (existing is { OwnerUserId: null } && !canManageGlobal)
        {
            isPrivate = false;
        }

        var defaultPort = protocol switch
        {
            ServerProtocol.Ssh => 22,
            ServerProtocol.Vnc => 5900,
            ServerProtocol.Sftp => 22,
            ServerProtocol.Ftp => 21,
            ServerProtocol.Smb => 445,
            ServerProtocol.WebDav => 443,
            ServerProtocol.Agent => 7488,
            ServerProtocol.MsSql => 1433,
            ServerProtocol.MySql => 3306,
            ServerProtocol.Postgres => 5432,
            _ => 3389
        };
        var port = protocol == ServerProtocol.Website
            ? existing?.Port ?? 0
            : int.TryParse(form["port"].ToString(), out var parsedPort) && parsedPort is >= 1 and <= 65535
                ? parsedPort
                : existing?.Port ?? defaultPort;
        var terminalFontSize = int.TryParse(form["terminalFontSize"].ToString(), out var parsedTerminalFontSize)
            ? parsedTerminalFontSize
            : existing?.TerminalFontSize ?? ServerEndpoint.DefaultTerminalFontSize;
        var now = DateTimeOffset.UtcNow;
        var websiteUrl = protocol == ServerProtocol.Website
            ? ServerEndpoint.CleanWebsiteUrl(form["websiteUrl"].ToString(), existing?.WebsiteUrl ?? existing?.Host ?? "")
            : existing?.WebsiteUrl ?? "";
        var websiteRenderMode = protocol == ServerProtocol.Website
            ? (form["websiteRenderMode"].ToString().ToLowerInvariant() switch
            {
                "chromiumvnc" => WebsiteRenderMode.ChromiumVnc,
                "firefoxvnc" => WebsiteRenderMode.FirefoxVnc,
                _ => WebsiteRenderMode.Native,
            })
            : WebsiteRenderMode.Native;

        return new ServerEndpoint
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            Name = Clean(form["name"].ToString(), existing?.Name ?? ""),
            Protocol = protocol,
            IconKey = ServerEndpoint.NormalizeIconKey(form["iconKey"].ToString()),
            FolderName = Clean(form["folderName"].ToString(), ""),
            FolderIconKey = string.IsNullOrWhiteSpace(Clean(form["folderName"].ToString(), ""))
                ? ""
                : ServerEndpoint.NormalizeIconKey(form["folderIconKey"].ToString()),
            Host = Clean(form["host"].ToString(), existing?.Host ?? ""),
            Port = port,
            WebsiteUrl = websiteUrl,
            WebsiteRenderMode = websiteRenderMode,
            WebsiteFarmToolbar = protocol == ServerProtocol.Website && IsChecked(form, "websiteFarmToolbar"),
            WebsitePathMode = protocol == ServerProtocol.Website && IsChecked(form, "websitePathMode"),
            UserName = Clean(form["targetUserName"].ToString(), ""),
            Password = form["targetPassword"].ToString(),
            Domain = Clean(form["domain"].ToString(), ""),
            PrivateKey = UsesSshKey(protocol) ? CleanPrivateKey(form["privateKey"].ToString()) : "",
            FileRootPath = Clean(form["fileRootPath"].ToString(), ""),
            DatabaseName = ServerEndpoint.IsDatabaseProtocol(protocol) ? Clean(form["databaseName"].ToString(), "") : "",
            CredentialId = Guid.TryParse(form["credentialId"].ToString(), out var credentialId) ? credentialId : null,
            TunnelId = ServerEndpoint.CanTunnel(protocol) && Guid.TryParse(form["tunnelId"].ToString(), out var tunnelId) ? tunnelId : null,
            KeyboardLayout = CleanKeyboardLayout(
                form["keyboardLayout"].ToString(),
                existing?.KeyboardLayout ?? ServerEndpoint.DefaultKeyboardLayout),
            TerminalFontSize = ServerEndpoint.NormalizeTerminalFontSize(terminalFontSize),
            Engine = form.ContainsKey("engine") ? ServerEndpoint.NormalizeEngine(form["engine"].ToString()) : existing?.Engine ?? "",
            // A database has its own box for it: the website's stays where it is in the form.
            IgnoreCertificate = ServerEndpoint.IsDatabaseProtocol(protocol) ? IsChecked(form, "dbTrustCertificate") : IsChecked(form, "ignoreCertificate"),
            IsEnabled = IsChecked(form, "isEnabled"),
            Notes = Clean(form["notes"].ToString(), ""),
            OwnerUserId = isPrivate ? (existing?.OwnerUserId ?? currentUser.Id) : null,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now
        };
    }

    // Which connections sign in with an SSH key: SSH and SFTP.
    internal static bool UsesSshKey(ServerProtocol protocol) => protocol is ServerProtocol.Ssh or ServerProtocol.Sftp;

    // A pasted private key: only what looks like one, and no more than any key is long.
    internal static string CleanPrivateKey(string value)
    {
        var key = (value ?? "").Replace("\r\n", "\n").Trim();
        return key.Length is > 0 and <= 32 * 1024 && SshLogin.LooksLikeKey(key) ? key : "";
    }

    private sealed record WorkspaceAccess(WorkspaceDefinition? Workspace, IResult? Result);

    private sealed record WorkspacePublicAccess(
        WorkspaceDefinition? Workspace,
        MatgateUser? User,
        bool PasswordRequired,
        string PublicUrl,
        bool Expired,
        IResult? Result);

    private static bool IsChecked(IFormCollection form, string key)
    {
        return form.ContainsKey(key);
    }

    private static string Clean(string? value, string fallback)
    {
        var cleaned = (value ?? "").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static int ParseInt(IFormCollection form, string key, int fallback)
    {
        return int.TryParse(form[key].ToString(), out var value) ? value : fallback;
    }

    private static string NormalizeLanguage(string? language)
    {
        return string.Equals((language ?? "").Trim(), "de", StringComparison.OrdinalIgnoreCase) ? "de" : "en";
    }

    private static string NormalizeTheme(string? theme)
    {
        var normalized = (theme ?? "").Trim().ToLowerInvariant();
        return normalized is "light" or "dark" or "system" ? normalized : "system";
    }

    private static string NormalizeReturnUrl(string? value)
    {
        var cleaned = (value ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleaned)
            || !cleaned.StartsWith("/", StringComparison.Ordinal)
            || cleaned.StartsWith("//", StringComparison.Ordinal))
        {
            return "/";
        }

        return cleaned;
    }

    private static string EmbedAwareRedirect(HttpContext context, string url)
    {
        if (!IsTruthyQuery(context.Request.Query["embed"]) || string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("//", StringComparison.Ordinal))
        {
            return url;
        }

        if (url.Contains("embed=", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        var hashIndex = url.IndexOf('#');
        var path = hashIndex >= 0 ? url[..hashIndex] : url;
        var fragment = hashIndex >= 0 ? url[hashIndex..] : "";
        return $"{path}{(path.Contains('?') ? '&' : '?')}embed=1{fragment}";
    }

    private static string CleanKeyboardLayout(string? value, string fallback)
    {
        var cleaned = Clean(value, string.IsNullOrWhiteSpace(fallback)
            ? ServerEndpoint.DefaultKeyboardLayout
            : fallback).ToLowerInvariant();

        return cleaned.Length <= 64 && cleaned.All(IsKeyboardLayoutCharacter)
            ? cleaned
            : ServerEndpoint.DefaultKeyboardLayout;
    }

    private static bool IsKeyboardLayoutCharacter(char value)
    {
        return value is >= 'a' and <= 'z'
            || value is >= '0' and <= '9'
            || value == '-';
    }

    private static async Task AddPathToZipAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        ZipArchive archive,
        string sourcePath,
        string zipPath,
        CancellationToken cancellationToken)
    {
        if (await TryListFilesAsync(server, files, sourcePath, cancellationToken) is { } directory)
        {
            var directoryEntryName = NormalizeZipEntryPath(zipPath, isDirectory: true);
            if (!string.IsNullOrWhiteSpace(directoryEntryName))
            {
                archive.CreateEntry(directoryEntryName, CompressionLevel.NoCompression);
            }

            foreach (var entry in directory.Entries)
            {
                await AddPathToZipAsync(
                    server,
                    files,
                    archive,
                    entry.Path,
                    CombineZipEntryPath(zipPath, entry.Name),
                    cancellationToken);
            }

            return;
        }

        var fileInfo = await files.GetFileInfoAsync(server, sourcePath, cancellationToken);
        var zipEntry = archive.CreateEntry(NormalizeZipEntryPath(zipPath, isDirectory: false), CompressionLevel.Fastest);
        await using var zipStream = zipEntry.Open();
        await files.CopyRangeAsync(server, sourcePath, zipStream, 0, fileInfo.Length, cancellationToken);
    }

    private static async Task CopyPathAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        sourcePath = NormalizeVirtualPathForEndpoint(sourcePath);
        destinationPath = NormalizeVirtualPathForEndpoint(destinationPath);
        if (sourcePath == "/" || destinationPath == "/")
        {
            throw new InvalidOperationException("Der Root-Pfad kann nicht fuer diese Aktion verwendet werden.");
        }

        if (await TryListFilesAsync(server, files, sourcePath, cancellationToken) is { } directory)
        {
            await EnsureDirectoryPathAsync(server, files, destinationPath, cancellationToken);
            foreach (var entry in directory.Entries)
            {
                await CopyPathAsync(
                    server,
                    files,
                    entry.Path,
                    CombineVirtualPathForEndpoint(destinationPath, entry.Name),
                    cancellationToken);
            }

            return;
        }

        var fileInfo = await files.GetFileInfoAsync(server, sourcePath, cancellationToken);
        var destinationDirectory = ParentVirtualPathForEndpoint(destinationPath);
        await EnsureDirectoryPathAsync(server, files, destinationDirectory, cancellationToken);

        var tempPath = Path.GetTempFileName();
        try
        {
            await using (var tempWrite = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await files.CopyRangeAsync(server, sourcePath, tempWrite, 0, fileInfo.Length, cancellationToken);
            }

            await using var tempRead = new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await files.UploadAsync(
                server,
                destinationDirectory,
                tempRead,
                FileNameFromVirtualPath(destinationPath),
                cancellationToken);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Temporary cleanup is best effort.
            }
        }
    }

    private static async Task ExtractArchiveUploadAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string? destinationPath,
        Stream archiveStream,
        CancellationToken cancellationToken)
    {
        await ExtractArchiveToRemoteAsync(server, files, destinationPath, archiveStream, cancellationToken);
    }

    private static async Task ExtractArchiveFromServerAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string sourcePath,
        string? destinationPath,
        CancellationToken cancellationToken)
    {
        var fileInfo = await files.GetFileInfoAsync(server, sourcePath, cancellationToken);
        var tempPath = Path.GetTempFileName();
        try
        {
            await using (var tempWrite = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await files.CopyRangeAsync(server, sourcePath, tempWrite, 0, fileInfo.Length, cancellationToken);
            }

            await using var archiveStream = new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await ExtractArchiveToRemoteAsync(server, files, destinationPath, archiveStream, cancellationToken);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Temporary cleanup is best effort.
            }
        }
    }

    private static async Task ExtractArchiveToRemoteAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string? destinationPath,
        Stream archiveStream,
        CancellationToken cancellationToken)
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"matgate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        var extractionDirectory = tempDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? tempDirectory
            : tempDirectory + Path.DirectorySeparatorChar;

        try
        {
            if (archiveStream.CanSeek)
            {
                archiveStream.Position = 0;
            }

            await using (var reader = await ReaderFactory.OpenAsyncReader(
                archiveStream,
                ReaderOptions.ForExternalStream,
                cancellationToken))
            {
                await reader.WriteAllToDirectoryAsync(
                    extractionDirectory,
                    new ExtractionOptions
                    {
                        ExtractFullPath = true,
                        Overwrite = true
                    },
                    cancellationToken);
            }

            await UploadDirectoryTreeAsync(server, files, tempDirectory, destinationPath, cancellationToken);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch
            {
                // Temporary cleanup is best effort.
            }
        }
    }

    private static async Task UploadDirectoryTreeAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string sourceRoot,
        string? destinationPath,
        CancellationToken cancellationToken)
    {
        var normalizedRoot = Path.GetFullPath(sourceRoot);
        var rootDestination = NormalizeVirtualPathForEndpoint(destinationPath);

        foreach (var directoryPath in Directory.EnumerateDirectories(normalizedRoot, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativeDirectory = Path.GetRelativePath(normalizedRoot, directoryPath);
            var remoteDirectory = CombineVirtualPathSegments(rootDestination, SafeZipEntryParts(relativeDirectory));
            await EnsureDirectoryPathAsync(server, files, remoteDirectory, cancellationToken);
        }

        foreach (var filePath in Directory.EnumerateFiles(normalizedRoot, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativeFile = Path.GetRelativePath(normalizedRoot, filePath);
            var parts = SafeZipEntryParts(relativeFile);
            if (parts.Count == 0)
            {
                continue;
            }

            var remoteDirectory = parts.Count == 1
                ? rootDestination
                : CombineVirtualPathSegments(rootDestination, parts.Take(parts.Count - 1).ToList());
            await EnsureDirectoryPathAsync(server, files, remoteDirectory, cancellationToken);

            await using var input = File.OpenRead(filePath);
            await files.UploadAsync(server, remoteDirectory, input, parts[^1], cancellationToken);
        }
    }

    private static async Task<FileGatewayListResult?> TryListFilesAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            return await files.ListAsync(server, path, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static async Task EnsureDirectoryPathAsync(
        ServerEndpoint server,
        IFileGatewayService files,
        string? path,
        CancellationToken cancellationToken)
    {
        var parts = NormalizeVirtualPathForEndpoint(path)
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var currentPath = "/";
        foreach (var part in parts)
        {
            try
            {
                await files.CreateDirectoryAsync(server, currentPath, part, cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                // Existing directories are fine; later file operations will surface real failures.
            }

            currentPath = CombineVirtualPathForEndpoint(currentPath, part);
        }
    }

    private static IReadOnlyList<string> CleanPathList(IEnumerable<string?>? paths)
    {
        return paths?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizeVirtualPathForEndpoint)
            .Where(path => path != "/")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList() ?? [];
    }

    private static bool IsTruthy(string? value)
    {
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "1", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeVirtualPathForEndpoint(string? path)
    {
        var value = (path ?? "/").Replace('\\', '/');
        var parts = new List<string>();
        foreach (var rawPart in value.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawPart == ".")
            {
                continue;
            }

            if (rawPart == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(rawPart);
        }

        return parts.Count == 0 ? "/" : "/" + string.Join('/', parts);
    }

    private static string ParentVirtualPathForEndpoint(string path)
    {
        path = NormalizeVirtualPathForEndpoint(path);
        if (path == "/")
        {
            return "/";
        }

        var index = path.LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }

    private static string CombineVirtualPathForEndpoint(string? basePath, string name)
    {
        var normalizedBase = NormalizeVirtualPathForEndpoint(basePath);
        var cleanName = CleanLeafNameForEndpoint(name);
        return normalizedBase == "/" ? "/" + cleanName : normalizedBase + "/" + cleanName;
    }

    private static string CombineVirtualPathSegments(string? basePath, IReadOnlyList<string> parts)
    {
        var path = NormalizeVirtualPathForEndpoint(basePath);
        foreach (var part in parts)
        {
            path = CombineVirtualPathForEndpoint(path, part);
        }

        return path;
    }

    private static string CleanLeafNameForEndpoint(string? name)
    {
        var cleaned = (name ?? "").Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            throw new InvalidOperationException("Ungueltiger Datei- oder Ordnername.");
        }

        return cleaned;
    }

    private static string FileNameFromVirtualPath(string path)
    {
        return NormalizeVirtualPathForEndpoint(path)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault() ?? "matgate-file";
    }

    private static string NormalizeZipArchiveFileName(string? archiveName)
    {
        var cleaned = CleanLeafNameForEndpoint(archiveName);
        return cleaned.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? cleaned
            : cleaned + ".zip";
    }

    private static IReadOnlyList<string> SafeZipEntryParts(string fullName)
    {
        return fullName
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => part is not "." and not "..")
            .Select(CleanLeafNameForEndpoint)
            .ToList();
    }

    private static string CombineZipEntryPath(string basePath, string name)
    {
        var cleanName = CleanZipEntryName(name);
        return string.IsNullOrWhiteSpace(basePath)
            ? cleanName
            : $"{basePath.TrimEnd('/')}/{cleanName}";
    }

    private static string NormalizeZipEntryPath(string path, bool isDirectory)
    {
        var parts = SafeZipEntryParts(path);
        var normalized = string.Join('/', parts.Select(CleanZipEntryName));
        return isDirectory && !string.IsNullOrWhiteSpace(normalized) ? normalized + "/" : normalized;
    }

    private static string CleanZipEntryName(string name)
    {
        return string.Join("_", CleanLeafNameForEndpoint(name).Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
    }

    private static ByteRange ResolveByteRange(string? rangeHeader, long fileLength)
    {
        if (fileLength < 0)
        {
            return ByteRange.NotSatisfiable;
        }

        if (string.IsNullOrWhiteSpace(rangeHeader) || !rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return fileLength == 0
                ? new ByteRange(0, -1, false, true)
                : new ByteRange(0, fileLength - 1, false, true);
        }

        if (fileLength == 0)
        {
            return ByteRange.NotSatisfiable;
        }

        var requestedRange = rangeHeader["bytes=".Length..].Split(',', 2)[0].Trim();
        var separator = requestedRange.IndexOf('-', StringComparison.Ordinal);
        if (separator < 0)
        {
            return ByteRange.NotSatisfiable;
        }

        var startText = requestedRange[..separator].Trim();
        var endText = requestedRange[(separator + 1)..].Trim();
        long start;
        long end;

        if (string.IsNullOrWhiteSpace(startText))
        {
            if (!long.TryParse(endText, out var suffixLength) || suffixLength <= 0)
            {
                return ByteRange.NotSatisfiable;
            }

            start = Math.Max(0, fileLength - suffixLength);
            end = fileLength - 1;
        }
        else
        {
            if (!long.TryParse(startText, out start) || start < 0)
            {
                return ByteRange.NotSatisfiable;
            }

            if (string.IsNullOrWhiteSpace(endText))
            {
                end = fileLength - 1;
            }
            else if (!long.TryParse(endText, out end) || end < start)
            {
                return ByteRange.NotSatisfiable;
            }
            else
            {
                end = Math.Min(end, fileLength - 1);
            }
        }

        return start >= fileLength
            ? ByteRange.NotSatisfiable
            : new ByteRange(start, end, true, true);
    }

    private static string InlineContentDisposition(string fileName)
    {
        return ContentDisposition("inline", fileName);
    }

    private static bool NeedsViewerSandbox(string contentType)
    {
        return contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/xml", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTruthyQuery(StringValues value)
    {
        return value.Count > 0 && value.Any(entry =>
            string.Equals(entry, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry, "yes", StringComparison.OrdinalIgnoreCase));
    }

    private static string AttachmentContentDisposition(string fileName)
    {
        return ContentDisposition("attachment", fileName);
    }

    private static string ContentDisposition(string disposition, string fileName)
    {
        var safeAsciiName = new string(fileName.Select(character =>
            character is '"' or '\\' or '\r' or '\n'
                ? '_'
                : character <= 0x7f ? character : '_').ToArray());

        return $"{disposition}; filename=\"{safeAsciiName}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    private readonly record struct ByteRange(long Start, long End, bool IsPartial, bool IsSatisfiable)
    {
        public static ByteRange NotSatisfiable => new(0, -1, false, false);

        public long Length => IsSatisfiable ? Math.Max(0, End - Start + 1) : 0;
    }

    private sealed record FileServerAccess(ServerEndpoint? Server, IResult? Result, bool ReadOnly = false);

    private sealed record FileBatchRequest(IReadOnlyList<string>? Paths);

    private sealed record FileZipCreateRequest(string? DestinationPath, string? ArchiveName, IReadOnlyList<string>? Paths);

    private sealed record FileBatchTransferRequest(IReadOnlyList<string>? Paths, string? DestinationPath);

    private sealed record FileCopyToRequest(IReadOnlyList<string>? Paths, Guid? TargetServerId, string? TargetPath);

    private sealed record FileArchiveExtractRequest(string? Path, string? DestinationPath);

    private sealed record FileCreateRequest(string? Path, string Name);

    private sealed record FileDirectoryRequest(string? Path, string Name);

    private sealed record FileRenameRequest(string? Path, string? Name);
}
